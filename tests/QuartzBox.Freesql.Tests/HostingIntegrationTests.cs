using FreeSql;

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

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// 端到端测试：用 AddQuartzBoxFreeSql 起一个真实宿主，跑真任务，确认历史真的落了库、
/// Dashboard 端点也能读到。这条覆盖「装了包就等于能用」这个承诺。
/// </summary>
public sealed class HostingIntegrationTests : IDisposable
{
    private readonly TemporaryDatabase database = new();

    public void Dispose() => database.Dispose();

    private sealed class CountingJob : IJob
    {
        public static int Executions;

        public Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref Executions);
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

    [Fact]
    public void AddQuartzBoxFreeSql_RegistersFreeSqlStoreAndQuartzBox()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        services.AddQuartzBoxFreeSql(database.Fsql, options => options.RegisterHostedService = false);

        using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<IJobExecutionStore>();
        Assert.IsType<FreeSqlJobExecutionStore>(store);

        // 同一个实例也应能当统计与保留接口用。
        Assert.IsAssignableFrom<IJobExecutionStatisticsStore>(store);
        Assert.IsAssignableFrom<IJobExecutionRetentionStore>(store);

        // Quartz 本体也注册好了。
        Assert.NotNull(provider.GetRequiredService<ISchedulerFactory>());
        Assert.NotNull(provider.GetRequiredService<QuartzBoxOptions>());
    }

    [Fact]
    public void AddQuartzBoxFreeSqlHistory_DoesNotOverrideExistingStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        // 先放一个自定义存储，FreeSql 的 TryAdd 不应覆盖它。
        var custom = new InMemoryJobExecutionStore();
        services.AddSingleton<IJobExecutionStore>(custom);

        services.AddQuartzBoxFreeSqlHistory(database.Fsql);

        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<IJobExecutionStore>());
    }

    [Fact]
    public async Task RealJobExecution_IsPersistedToDatabase()
    {
        CountingJob.Executions = 0;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(NullLoggerProvider.Instance);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddQuartz(q =>
        {
            q.AddJob<CountingJob>(job => job.WithIdentity("persisted", "sample"));
            q.AddTrigger(trigger => trigger
                .ForJob("persisted", "sample")
                .WithIdentity("persisted-now", "sample")
                .StartNow()
                .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0)));
        });

        builder.Services.AddQuartzBoxFreeSql(database.Fsql, options =>
        {
            options.RegisterHostedService = false;
            options.HistoryFlushInterval = TimeSpan.FromMilliseconds(50);
            options.ConfigureQuartz = quartz =>
                quartz.SetProperty("quartz.scheduler.instanceName", "qb-freesql-" + Guid.NewGuid().ToString("N"));
        });

        await using var app = builder.Build();
        app.MapQuartzBox();

        // WebApplication.StartAsync 会启动全部 IHostedService（含 Quartz 与历史写队列），
        // 不需要也没法再手动启动一遍。
        await app.StartAsync();

        var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
        await scheduler.Start();

        // 等任务真的跑完。
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (CountingJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(CountingJob.Executions > 0, "the job should have fired");

        // 等历史落库（写队列是后台异步的）。
        var store = app.Services.GetRequiredService<IJobExecutionStore>();
        JobExecutionRecord? finished = null;
        deadline = DateTime.UtcNow.AddSeconds(15);

        while (finished is null && DateTime.UtcNow < deadline)
        {
            var page = await store.QueryAsync(new JobExecutionQuery { JobName = "persisted", JobGroup = "sample" });
            finished = page.Items.FirstOrDefault(item => item.IsFinished);

            if (finished is null)
            {
                await Task.Delay(50);
            }
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);

        Assert.NotNull(finished);
        Assert.Equal(JobExecutionStatus.Succeeded, finished.Status);

        // Dashboard 端点读到的也是同一份数据。
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .First();

        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await client.GetAsync("/quartz/api/executions?name=persisted&group=sample");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Contains("persisted", body, StringComparison.Ordinal);
        Assert.Contains("\"enabled\":true", body, StringComparison.Ordinal);
    }
}
