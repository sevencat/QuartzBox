using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Xunit;

namespace QuartzBox.Tests;

public sealed class ExecutionHistoryTests
{
    private sealed class SucceedingJob : IJob
    {
        public static int Executions;

        public Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref Executions);
            context.Result = "ok";
            return Task.CompletedTask;
        }
    }

    private sealed class FailingJob : IJob
    {
        public Task Execute(IJobExecutionContext context) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    /// <summary>
    /// 测试宿主：真的启动 IHostedService（否则执行历史的写队列不会被消费）。
    /// </summary>
    private sealed class TestHost : IAsyncDisposable
    {
        private readonly IHostedService[] hosted;

        private TestHost(ServiceProvider provider, IScheduler scheduler, IHostedService[] hosted)
        {
            Provider = provider;
            Scheduler = scheduler;
            this.hosted = hosted;
        }

        public ServiceProvider Provider { get; }

        public IScheduler Scheduler { get; }

        public static async Task<TestHost> StartAsync(
            Action<QuartzBoxOptions>? configure = null,
            Action<IServiceCollection>? services = null)
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            // Quartz 的 LibLog 静态缓存 ILog；测试里反复建容器，别让它抓到会被释放的工厂。
            collection.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            collection.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
            services?.Invoke(collection);
            collection.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.HistoryFlushInterval = TimeSpan.FromMilliseconds(30);
                configure?.Invoke(options);
            });

            var provider = collection.BuildServiceProvider();
            var hosted = provider.GetServices<IHostedService>().ToArray();
            foreach (var service in hosted)
            {
                await service.StartAsync(CancellationToken.None);
            }

            var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();
            await scheduler.Start();

            return new TestHost(provider, scheduler, hosted);
        }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.Shutdown(waitForJobsToComplete: false);

            // 关停串行执行：先停 Quartz 之外的托管服务，其中写队列会把剩余记录落库。
            foreach (var service in hosted)
            {
                await service.StopAsync(CancellationToken.None);
            }

            Provider.Dispose();
        }
    }

    private static async Task ScheduleOnceAsync(IScheduler scheduler, Type jobType, string name)
    {
        var job = JobBuilder.Create(jobType)
            .WithIdentity(name, "history")
            .Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", "history")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    private static async Task<JobExecutionRecord?> WaitForFinishedAsync(IJobExecutionStore store, string jobName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            var page = await store.QueryAsync(new JobExecutionQuery { JobName = jobName, PageSize = 10 });
            var finished = page.Items.FirstOrDefault(item => item.IsFinished);
            if (finished is not null)
            {
                return finished;
            }

            await Task.Delay(50);
        }

        return null;
    }

    [Fact]
    public async Task SucceededExecution_IsCapturedOnceAsUpsert()
    {
        await using var host = await TestHost.StartAsync();
        await ScheduleOnceAsync(host.Scheduler, typeof(SucceedingJob), "success");

        var store = host.Provider.GetRequiredService<IJobExecutionStore>();
        var record = await WaitForFinishedAsync(store, "success");

        Assert.NotNull(record);
        Assert.Equal(JobExecutionStatus.Succeeded, record.Status);
        Assert.Equal("ok", record.Result);
        Assert.Equal("history", record.JobGroup);
        Assert.Equal("success-trigger", record.TriggerName);
        Assert.NotNull(record.FinishedAtUtc);
        Assert.NotNull(record.Duration);
        Assert.Null(record.ExceptionType);

        // Running 与终态用同一个 Id，落库后只有一行。
        var all = await store.QueryAsync(new JobExecutionQuery { JobName = "success", PageSize = 50 });
        Assert.Equal(1, all.TotalCount);
    }

    [Fact]
    public async Task FailedExecution_CapturesException()
    {
        await using var host = await TestHost.StartAsync();
        await ScheduleOnceAsync(host.Scheduler, typeof(FailingJob), "failing");

        var record = await WaitForFinishedAsync(host.Provider.GetRequiredService<IJobExecutionStore>(), "failing");

        Assert.NotNull(record);
        Assert.Equal(JobExecutionStatus.Failed, record.Status);
        Assert.Equal(typeof(InvalidOperationException).FullName, record.ExceptionType);
        Assert.Equal("boom", record.ExceptionMessage);
        Assert.False(string.IsNullOrEmpty(record.ExceptionStackTrace));
    }

    [Fact]
    public async Task MisfiredTrigger_IsCaptured()
    {
        // misfire 的触发时机由 Quartz 的 misfire 策略决定（不同指令下可能直接补跑），
        // 这里直接调用监听器的回调，验证“回调 → 脱敏记录 → 队列 → 存储”这条链路本身。
        await using var host = await TestHost.StartAsync();

        var job = JobBuilder.Create<SucceedingJob>().WithIdentity("misfire-job", "history").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("misfire-trigger", "history")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(-2))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInHours(1).WithRepeatCount(5))
            .Build();

        await host.Scheduler.ScheduleJob(job, trigger);

        var stored = await host.Scheduler.GetTrigger(trigger.Key);
        Assert.NotNull(stored);

        var listener = host.Provider.GetRequiredService<QuartzBoxExecutionListener>();
        await listener.TriggerMisfired(stored);

        var store = host.Provider.GetRequiredService<IJobExecutionStore>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JobExecutionRecord? misfire = null;

        while (DateTime.UtcNow < deadline && misfire is null)
        {
            var page = await store.QueryAsync(new JobExecutionQuery { JobName = "misfire-job", PageSize = 20 });
            misfire = page.Items.FirstOrDefault(item => item.Status == JobExecutionStatus.Misfired);

            if (misfire is null)
            {
                await Task.Delay(50);
            }
        }

        Assert.NotNull(misfire);
        Assert.Equal("misfire-trigger", misfire.TriggerName);
        Assert.StartsWith("misfire:", misfire.Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CustomStore_ReplacesInMemoryOne()
    {
        var custom = new CountingStore();

        await using var host = await TestHost.StartAsync(
            services: collection => collection.AddSingleton<IJobExecutionStore>(custom));

        await ScheduleOnceAsync(host.Scheduler, typeof(SucceedingJob), "custom");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (deadline > DateTime.UtcNow && !custom.Saved.Any(item => item.Status == JobExecutionStatus.Succeeded))
        {
            await Task.Delay(50);
        }

        Assert.True(custom.Saved.Count >= 2, $"expected a running and a finished record, got {custom.Saved.Count}");
        Assert.Contains(custom.Saved, item => item.Status == JobExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task BrokenStore_DoesNotBreakJobs()
    {
        await using var host = await TestHost.StartAsync(
            services: collection => collection.AddSingleton<IJobExecutionStore, ThrowingStore>());

        SucceedingJob.Executions = 0;
        await ScheduleOnceAsync(host.Scheduler, typeof(SucceedingJob), "broken-store");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (SucceedingJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(SucceedingJob.Executions > 0, "the job must run even when the history store throws");
        Assert.True(host.Provider.GetRequiredService<QuartzBoxHistoryMetrics>().Failed > 0);
    }

    [Fact]
    public async Task HistoryDisabled_DoesNotRegisterStoreOrListener()
    {
        await using var host = await TestHost.StartAsync(options => options.EnableExecutionHistory = false);

        Assert.Null(host.Provider.GetService<IJobExecutionStore>());
        Assert.Null(host.Provider.GetService<QuartzBoxExecutionListener>());
        Assert.DoesNotContain(host.Scheduler.ListenerManager.GetJobListeners(), listener => listener.Name == "QuartzBox");
    }

    [Fact]
    public async Task InMemoryStore_TrimsToCapacityAndReportsStats()
    {
        var store = new InMemoryJobExecutionStore(capacity: 3);
        var start = DateTimeOffset.UnixEpoch;

        for (var i = 0; i < 5; i++)
        {
            await store.SaveAsync(new JobExecutionRecord
            {
                Id = $"e{i}",
                JobName = "trim",
                JobGroup = "g",
                StartedAtUtc = start.AddMinutes(i),
                FinishedAtUtc = start.AddMinutes(i).AddSeconds(1),
                Duration = TimeSpan.FromSeconds(1),
                Status = i % 2 == 0 ? JobExecutionStatus.Succeeded : JobExecutionStatus.Failed,
            });
        }

        var page = await store.QueryAsync(new JobExecutionQuery { JobName = "trim", PageSize = 10 });
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(3, page.Items.Count);

        var stats = await store.GetStatisticsAsync(new JobExecutionQuery { JobName = "trim" });
        Assert.Equal(3, stats.Total);
        Assert.Equal(2, stats.Succeeded);
        Assert.Equal(1, stats.Failed);
        Assert.NotNull(stats.AverageDuration);
    }

    [Fact]
    public async Task InMemoryStore_FiltersAndPages()
    {
        var store = new InMemoryJobExecutionStore(capacity: 100);
        var start = DateTimeOffset.UnixEpoch;

        for (var i = 0; i < 12; i++)
        {
            await store.SaveAsync(new JobExecutionRecord
            {
                Id = $"f{i}",
                JobName = i % 2 == 0 ? "even" : "odd",
                JobGroup = "grp",
                JobType = "Sample.Type",
                StartedAtUtc = start.AddMinutes(i),
                Status = i == 0 ? JobExecutionStatus.Failed : JobExecutionStatus.Succeeded,
            });
        }

        var firstPage = await store.QueryAsync(new JobExecutionQuery { PageSize = 5 });
        Assert.Equal(12, firstPage.TotalCount);
        Assert.Equal(5, firstPage.Items.Count);
        Assert.Equal(3, firstPage.TotalPages);

        var evenOnly = await store.QueryAsync(new JobExecutionQuery { JobName = "even", PageSize = 50 });
        Assert.Equal(6, evenOnly.TotalCount);

        var failedOnly = await store.QueryAsync(new JobExecutionQuery { OnlyFailed = true, PageSize = 50 });
        Assert.Single(failedOnly.Items);

        var byStatus = await store.QueryAsync(new JobExecutionQuery
        {
            Statuses = [JobExecutionStatus.Succeeded],
            PageSize = 50,
        });
        Assert.Equal(11, byStatus.TotalCount);

        var byText = await store.QueryAsync(new JobExecutionQuery { Text = "sample", PageSize = 50 });
        Assert.Equal(12, byText.TotalCount);

        var capped = await store.QueryAsync(new JobExecutionQuery { PageSize = 10_000 });
        Assert.Equal(JobExecutionQuery.MaxPageSize, capped.PageSize);
    }

    [Fact]
    public async Task InMemoryStore_TrimsByRetention()
    {
        var store = new InMemoryJobExecutionStore(capacity: 100, retention: TimeSpan.FromHours(1));

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "old",
            JobName = "retention",
            JobGroup = "g",
            StartedAtUtc = DateTimeOffset.UtcNow.AddDays(-2),
            Status = JobExecutionStatus.Succeeded,
        });

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "new",
            JobName = "retention",
            JobGroup = "g",
            StartedAtUtc = DateTimeOffset.UtcNow,
            Status = JobExecutionStatus.Succeeded,
        });

        var page = await store.QueryAsync(new JobExecutionQuery { JobName = "retention", PageSize = 10 });
        Assert.Equal(1, page.TotalCount);
        Assert.Equal("new", page.Items[0].Id);
    }

    [Fact]
    public void JobDataMapSnapshot_MasksSensitiveKeysAndTruncates()
    {
        var map = new JobDataMap
        {
            ["apiToken"] = "super-secret",
            ["userPassword"] = "hunter2",
            ["endpoint"] = "https://example.test/api",
            ["long"] = new string('x', 2000),
        };

        var snapshot = JobExecutionCapture.Snapshot(map);

        Assert.Equal("***", snapshot["apiToken"]);
        Assert.Equal("***", snapshot["userPassword"]);
        Assert.Equal("https://example.test/api", snapshot["endpoint"]);
        Assert.Contains("truncated", snapshot["long"], StringComparison.Ordinal);
        Assert.True(snapshot["long"].Length < 600);
    }

    private sealed class CountingStore : IJobExecutionStore
    {
        private readonly List<JobExecutionRecord> saved = [];

        public IReadOnlyList<JobExecutionRecord> Saved
        {
            get
            {
                lock (saved)
                {
                    return saved.ToArray();
                }
            }
        }

        public ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default)
        {
            lock (saved)
            {
                saved.Add(record);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<JobExecutionRecord?>(null);

        public ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
            JobExecutionQuery query,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new PagedResult<JobExecutionRecord>(Array.Empty<JobExecutionRecord>(), 0, 1, 10));
    }

    private sealed class ThrowingStore : IJobExecutionStore
    {
        public ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("store is down");

        public ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("store is down");

        public ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
            JobExecutionQuery query,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("store is down");
    }
}
