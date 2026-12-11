using FreeSql;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;
using Quartz.Impl;
using QuartzBox.Freesql.Schema;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// 最关键的验证：CodeFirst 建出来的 <c>QRTZ_*</c> 表能否被 Quartz 的 AdoJobStore 真正使用。
/// </summary>
/// <remarks>
/// 列名/类型是否兼容，只有让 Quartz 自己去读写一次才能确认——
/// 建表成功但列名或类型不对，运行时才会报错。
/// </remarks>
public sealed class AdoJobStoreCompatibilityTests : IDisposable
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
    public async Task AdoJobStore_WorksOnCodeFirstTables()
    {
        // 用 CodeFirst 建好 Quartz 的表（不执行任何官方 SQL 脚本）。
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        // 关键：Quartz 的 AdoJobStore 直连同一个 SQLite 文件。
        services.AddQuartz(quartz => quartz.UsePersistentStore(store =>
        {
            store.UseProperties = true;
            store.UseSystemTextJsonSerializer();
            store.UseSQLite(database.ConnectionString);
        }));

        services.AddQuartzBoxFreeSql(
            database.Fsql,
            ensureQuartzSchema: false,   // 上面已 Ensure 过，不会再建
            options =>
            {
                options.RegisterHostedService = false;
                options.HistoryFlushInterval = TimeSpan.FromMilliseconds(50);
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-ado-" + Guid.NewGuid().ToString("N"));
            });

        using var provider = services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        // 持久化存储确实生效了。
        Assert.True((await scheduler.GetMetaData()).JobStoreSupportsPersistence);

        CountingJob.Executions = 0;

        var job = JobBuilder.Create<CountingJob>()
            .WithIdentity("codefirst-job", "compat")
            .UsingJobData("payload", "hello")
            .Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity("codefirst-trigger", "compat")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        // 写库：AdoJobStore 会把 job / trigger / cron|simple 子表都写进去。
        await scheduler.ScheduleJob(job, trigger);

        // 读库：确认 Quartz 能把自己写的数据读回来（列名与类型都正确才行）。
        var roundTrip = await scheduler.GetJobDetail(new JobKey("codefirst-job", "compat"));
        Assert.NotNull(roundTrip);
        Assert.Equal("hello", roundTrip.JobDataMap.GetString("payload"));

        // 通过 FreeSql 直查底层表，确认数据真的落在 CodeFirst 建的表里。
        var rows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_JOB_DETAILS WHERE JOB_NAME = 'codefirst-job';");

        Assert.Equal(1, rows[0]);

        // 跑一次：调度线程从这些表里取触发器并执行。
        await scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (CountingJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);

        Assert.True(CountingJob.Executions > 0, "AdoJobStore should have fired the trigger stored in CodeFirst tables");
    }

    [Fact]
    public async Task AdoJobStore_StoresSimpleTriggerChildRow()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        services.AddQuartz(quartz => quartz.UsePersistentStore(store =>
        {
            store.UseProperties = true;
            store.UseSystemTextJsonSerializer();
            store.UseSQLite(database.ConnectionString);
        }));

        services.AddQuartzBoxFreeSql(database.Fsql, ensureQuartzSchema: false, options =>
        {
            options.RegisterHostedService = false;
            options.ConfigureQuartz = quartz =>
                quartz.SetProperty("quartz.scheduler.instanceName", "qb-ado2-" + Guid.NewGuid().ToString("N"));
        });

        using var provider = services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var job = JobBuilder.Create<CountingJob>().WithIdentity("child-job", "compat").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("child-trigger", "compat")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddDays(1))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(5).RepeatForever())
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        // SimpleTrigger 的附加属性应当写进 QRTZ_SIMPLE_TRIGGERS（复合主键是否映射对，靠这条确认）。
        var rows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_SIMPLE_TRIGGERS WHERE TRIGGER_NAME = 'child-trigger';");

        Assert.Equal(1, rows[0]);
    }
}
