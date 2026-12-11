using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;

using Xunit;

namespace QuartzBox.Tests;

/// <summary>
/// 任务日志采集：IJobLogger 入库、ILogger 旁路按全局策略、以及日志端点。
/// </summary>
public sealed class JobLogTests
{
    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    /// <summary>用 IJobLogger 记录三条，其中一条标记 Transient。</summary>
    private sealed class ExplicitLogJob : IJob
    {
        private readonly IJobLogger log;

        public ExplicitLogJob(IJobLogger log) => this.log = log;

        public async Task Execute(IJobExecutionContext context)
        {
            await log.InfoAsync(context, "step one");
            await log.WarnAsync(context, "slow path");
            await log.InfoAsync(context, "progress 50%", JobLogPersist.Transient);
        }
    }

    /// <summary>只用 ILogger，验证旁路。</summary>
    private sealed class ImplicitLogJob : IJob
    {
        private readonly ILogger<ImplicitLogJob> logger;

        public ImplicitLogJob(ILogger<ImplicitLogJob> logger) => this.logger = logger;

        public Task Execute(IJobExecutionContext context)
        {
            logger.LogInformation("hello from ILogger");
            return Task.CompletedTask;
        }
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

    private sealed class LogServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private LogServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<LogServer> StartAsync(
            Action<QuartzBoxOptions>? configure = null,
            bool addLogging = false)
        {
            var builder = WebApplication.CreateSlimBuilder();

            if (!addLogging)
            {
                builder.Logging.ClearProviders();
                builder.Logging.AddProvider(NullLoggerProvider.Instance);
            }

            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.LogFlushInterval = TimeSpan.FromMilliseconds(30);
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-log-" + Guid.NewGuid().ToString("N"));
                configure?.Invoke(options);
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            // RegisterHostedService=false：手动启动调度器，任务才会真的跑。
            var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
            await scheduler.Start();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new LogServer(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async Task<IScheduler> GetSchedulerAsync() =>
            await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static async Task ScheduleOnceAsync(IScheduler scheduler, Type jobType, string name)
    {
        var job = JobBuilder.Create(jobType).WithIdentity(name, "logs").Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", "logs")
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

    private static async Task<IReadOnlyList<JobLogEntry>> WaitForLogsAsync(
        IJobLogStore store,
        string fireInstanceId,
        int expected,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));

        while (DateTime.UtcNow < deadline)
        {
            var entries = await store.ReadAsync(fireInstanceId, limit: 100);

            if (entries.Count >= expected)
            {
                return entries;
            }

            await Task.Delay(50);
        }

        return await store.ReadAsync(fireInstanceId, limit: 100);
    }

    [Fact]
    public async Task ExplicitJobLogger_IsStoredWithLevelsAndCategories()
    {
        await using var server = await LogServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(ExplicitLogJob), "explicit");

        var record = await WaitForFinishedAsync(server.Services.GetRequiredService<IJobExecutionStore>(), "explicit");
        Assert.NotNull(record);

        var logs = await WaitForLogsAsync(server.Services.GetRequiredService<IJobLogStore>(), record.Id, 2);

        // Transient 那条不入库，所以是 2 条而不是 3 条。
        Assert.Equal(2, logs.Count);
        Assert.Equal(LogLevel.Information, logs[0].Level);
        Assert.Equal("step one", logs[0].Message);
        Assert.Equal(LogLevel.Warning, logs[1].Level);
        Assert.Equal("slow path", logs[1].Message);
        Assert.DoesNotContain(logs, entry => entry.Message.Contains("progress", StringComparison.Ordinal));

        // 归属信息完整，界面才能按执行记录聚起来。
        Assert.All(logs, entry => Assert.Equal(record.Id, entry.FireInstanceId));
        Assert.All(logs, entry => Assert.Equal("explicit", entry.JobName));
        Assert.All(logs, entry => Assert.Equal("logs", entry.JobGroup));
    }

    [Fact]
    public async Task ILoggerSidecar_IsIgnoredByDefault()
    {
        await using var server = await LogServer.StartAsync(
            configure: options => options.LogPersistence = JobLogPersistence.None);

        var scheduler = await server.GetSchedulerAsync();
        await ScheduleOnceAsync(scheduler, typeof(ImplicitLogJob), "implicit-none");

        var record = await WaitForFinishedAsync(
            server.Services.GetRequiredService<IJobExecutionStore>(),
            "implicit-none");

        Assert.NotNull(record);

        // 默认不落库：给足时间也不会出现。
        await Task.Delay(500);

        var logs = await server.Services.GetRequiredService<IJobLogStore>()
            .ReadAsync(record.Id, limit: 100);

        Assert.Empty(logs);
    }

    [Fact]
    public async Task ILoggerSidecar_IsCapturedWhenGloballyEnabled()
    {
        await using var server = await LogServer.StartAsync(
            configure: options => options.LogPersistence = JobLogPersistence.All,
            addLogging: true);   // 需要真实的日志管道，旁路才有输入

        var scheduler = await server.GetSchedulerAsync();
        await ScheduleOnceAsync(scheduler, typeof(ImplicitLogJob), "implicit-all");

        var record = await WaitForFinishedAsync(
            server.Services.GetRequiredService<IJobExecutionStore>(),
            "implicit-all");

        Assert.NotNull(record);

        var logs = await WaitForLogsAsync(
            server.Services.GetRequiredService<IJobLogStore>(),
            record.Id,
            expected: 1);

        var entry = Assert.Single(logs);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("hello from ILogger", entry.Message, StringComparison.Ordinal);

        // 类别名来自 ILogger，界面据此区分是框架还是业务打的。
        Assert.Contains("ImplicitLogJob", entry.Category, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_AreAttachedToTheRightFiring_NotLeaked()
    {
        await using var server = await LogServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(ExplicitLogJob), "first");
        await ScheduleOnceAsync(scheduler, typeof(ExplicitLogJob), "second");

        var store = server.Services.GetRequiredService<IJobExecutionStore>();
        var logStore = server.Services.GetRequiredService<IJobLogStore>();

        var first = await WaitForFinishedAsync(store, "first");
        var second = await WaitForFinishedAsync(store, "second");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.Id, second.Id);

        var firstLogs = await WaitForLogsAsync(logStore, first.Id, 2);
        var secondLogs = await WaitForLogsAsync(logStore, second.Id, 2);

        // 两次执行各自 2 条，互不串号。
        Assert.Equal(2, firstLogs.Count);
        Assert.Equal(2, secondLogs.Count);
        Assert.All(firstLogs, entry => Assert.Equal("first", entry.JobName));
        Assert.All(secondLogs, entry => Assert.Equal("second", entry.JobName));
    }

    [Fact]
    public async Task LogsEndpoint_ReturnsEntriesAndTruncationFlag()
    {
        await using var server = await LogServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(ExplicitLogJob), "via-api");

        var record = await WaitForFinishedAsync(
            server.Services.GetRequiredService<IJobExecutionStore>(),
            "via-api");

        Assert.NotNull(record);

        await WaitForLogsAsync(server.Services.GetRequiredService<IJobLogStore>(), record.Id, 2);

        using var response = await server.Client.GetAsync($"/quartz/api/executions/{record.Id}/logs");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, body);

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, root.GetProperty("count").GetInt32());

        var levels = root.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("level").GetString())
            .ToArray();

        Assert.Contains("Information", levels);
        Assert.Contains("Warning", levels);

        // limit=1 时应当标记还有更多。
        using var limited = await server.Client.GetAsync($"/quartz/api/executions/{record.Id}/logs?limit=1");
        using var limitedJson = JsonDocument.Parse(await limited.Content.ReadAsStringAsync());

        Assert.Equal(1, limitedJson.RootElement.GetProperty("count").GetInt32());
        Assert.True(limitedJson.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ExecutionDetail_ReportsHasLogs()
    {
        await using var server = await LogServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(ExplicitLogJob), "detail-flag");

        var record = await WaitForFinishedAsync(
            server.Services.GetRequiredService<IJobExecutionStore>(),
            "detail-flag");

        Assert.NotNull(record);
        await WaitForLogsAsync(server.Services.GetRequiredService<IJobLogStore>(), record.Id, 2);

        using var response = await server.Client.GetAsync($"/quartz/api/executions/{record.Id}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.True(json.RootElement.GetProperty("hasLogs").GetBoolean());
    }

    [Fact]
    public async Task InMemoryStore_TrimsPerFiringAndKeepsNewest()
    {
        var store = new InMemoryJobLogStore(perFiringCapacity: 3, firingCapacity: 10);
        var start = DateTimeOffset.UnixEpoch;

        for (var i = 0; i < 5; i++)
        {
            await store.AppendAsync(new JobLogEntry(start.AddSeconds(i), "f1", "job", "g", LogLevel.Information, "c", $"m{i}"));
        }

        var entries = await store.ReadAsync("f1", limit: 100);

        // 只保留最近 3 条，且从旧到新。
        Assert.Equal(3, entries.Count);
        Assert.Equal("m2", entries[0].Message);
        Assert.Equal("m4", entries[2].Message);
        Assert.Equal(2, store.Dropped);
    }

    [Fact]
    public async Task InMemoryStore_EvictsOldestFiringWhenOverCapacity()
    {
        var store = new InMemoryJobLogStore(perFiringCapacity: 10, firingCapacity: 2);
        var now = DateTimeOffset.UtcNow;

        foreach (var id in new[] { "a", "b", "c" })
        {
            await store.AppendAsync(new JobLogEntry(now, id, "job", "g", LogLevel.Information, "c", "m"));
        }

        Assert.Equal(2, store.FiringCount);
        Assert.Empty(await store.ReadAsync("a", limit: 10));
        Assert.Single(await store.ReadAsync("c", limit: 10));
    }

    [Fact]
    public async Task InMemoryStore_RejectsEntriesWithoutFiring()
    {
        var store = new InMemoryJobLogStore();

        await store.AppendAsync(new JobLogEntry(DateTimeOffset.UtcNow, null, "job", "g", LogLevel.Information, "c", "m"));

        Assert.Equal(0, store.FiringCount);
        Assert.Equal(1, store.Dropped);
    }

    [Fact]
    public void ShouldStore_AppliesGlobalAndPerEntryRules()
    {
        // Store 永远覆盖全局。
        Assert.True(JobLogRecorder.ShouldStore(JobLogPersist.Store, storeByDefault: false));
        Assert.True(JobLogRecorder.ShouldStore(JobLogPersist.Store, storeByDefault: true));

        // Transient 永远不入库。
        Assert.False(JobLogRecorder.ShouldStore(JobLogPersist.Transient, storeByDefault: true));
        Assert.False(JobLogRecorder.ShouldStore(JobLogPersist.Transient, storeByDefault: false));

        // Default 跟随来源。
        Assert.True(JobLogRecorder.ShouldStore(JobLogPersist.Default, storeByDefault: true));
        Assert.False(JobLogRecorder.ShouldStore(JobLogPersist.Default, storeByDefault: false));
    }

    [Fact]
    public async Task LongMessages_AreTruncated()
    {
        var store = new InMemoryJobLogStore(perFiringCapacity: 10, firingCapacity: 10);
        var message = new string('x', JobLogCapture.MaxMessageLength + 500);

        await store.AppendAsync(new JobLogEntry(
            DateTimeOffset.UtcNow,
            "f",
            "job",
            "g",
            LogLevel.Information,
            "c",
            JobLogCapture.Truncate(message)));

        var entry = Assert.Single(await store.ReadAsync("f", limit: 10));

        Assert.Contains("truncated", entry.Message, StringComparison.Ordinal);
        Assert.True(entry.Message.Length < message.Length);
    }

    /// <summary>
    /// 模拟「业务程序集自己定义的日志接口」：它不引用 Quartz、也不引用 QuartzBox，
    /// 因此签名里不可能出现 IJobExecutionContext。
    /// </summary>
    private interface IImportLog
    {
        void Info(string message);

        void Warn(string message);
    }

    /// <summary>
    /// 宿主侧的适配器：只依赖 <see cref="IJobLogger"/> 的无 context 重载，不持有执行上下文，
    /// 可以注册成单例注入到业务代码里。
    /// </summary>
    private sealed class ImportLogAdapter : IImportLog
    {
        private readonly IJobLogger logger;

        public ImportLogAdapter(IJobLogger logger) => this.logger = logger;

        // IJobLogger 的实现是同步入队的（返回已完成的 Task），所以这里丢弃 Task 是安全的。
        public void Info(string message) => _ = logger.InfoAsync(message);

        public void Warn(string message) => _ = logger.WarnAsync(message);
    }

    /// <summary>模拟业务处理器：它只认识 <see cref="IImportLog"/>，完全不知道 Quartz 存在。</summary>
    private sealed class ImportHandler
    {
        public void Run(IImportLog log)
        {
            log.Info("业务层开始处理");
            log.Warn("业务层遇到需要关注的情况");
        }
    }

    /// <summary>任务体：在自己的 Execute 里把适配器交给业务处理器。</summary>
    private sealed class BusinessDelegatingJob : IJob
    {
        private readonly IJobLogger jobLog;

        public BusinessDelegatingJob(IJobLogger jobLog) => this.jobLog = jobLog;

        public Task Execute(IJobExecutionContext context)
        {
            // 宿主侧唯一需要知道 QuartzBox 的地方：把 IJobLogger 适配成业务接口。
            // 业务层拿到的只是一个普通接口，签名里没有任何 Quartz 类型。
            new ImportHandler().Run(new ImportLogAdapter(jobLog));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task BusinessLayerCanLogThroughItsOwnInterface_WithoutQuartzContext()
    {
        await using var server = await LogServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(BusinessDelegatingJob), "business-iface");

        var record = await WaitForFinishedAsync(
            server.Services.GetRequiredService<IJobExecutionStore>(),
            "business-iface");

        Assert.NotNull(record);

        var logs = await WaitForLogsAsync(server.Services.GetRequiredService<IJobLogStore>(), record.Id, 2);

        // 业务层用零依赖的接口写了两条，都归到了这次执行上。
        Assert.Equal(2, logs.Count);
        Assert.Equal("业务层开始处理", logs[0].Message);
        Assert.Equal(LogLevel.Information, logs[0].Level);
        Assert.Equal("业务层遇到需要关注的情况", logs[1].Message);
        Assert.Equal(LogLevel.Warning, logs[1].Level);

        // 归属完整：任务名与分组都来自 AsyncLocal，而不是业务层传进来的参数。
        Assert.All(logs, entry => Assert.Equal(record.Id, entry.FireInstanceId));
        Assert.All(logs, entry => Assert.Equal("business-iface", entry.JobName));
        Assert.All(logs, entry => Assert.Equal("logs", entry.JobGroup));
        Assert.All(logs, entry => Assert.Equal("Job", entry.Category));
    }

    [Fact]
    public async Task ContextFreeOverloads_AreSilentlyIgnoredOutsideAJob()
    {
        await using var server = await LogServer.StartAsync();
        var jobLog = server.Services.GetRequiredService<IJobLogger>();

        // 内存存储没有按任务名查询的入口，直接看它的内部计数最准。
        var store = Assert.IsType<InMemoryJobLogStore>(server.Services.GetRequiredService<IJobLogStore>());

        // 不在任务执行期间：没有 firing 可归属。必须不抛异常，也不该凭空造出一条日志。
        await jobLog.InfoAsync("来自 HTTP 请求的日志");
        await jobLog.WarnAsync("同样没有归属");
        await jobLog.ErrorAsync("带异常的", new InvalidOperationException("boom"));

        await Task.Delay(200);

        Assert.Equal(0, store.FiringCount);
        Assert.Equal(0, store.Appended);
    }
}
