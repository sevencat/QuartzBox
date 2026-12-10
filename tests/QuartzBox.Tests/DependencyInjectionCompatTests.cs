using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Matchers;
using Xunit;

namespace QuartzBox.Tests;

/// <summary>
/// 验证内置 DI 源码替换后，Quartz 的关键配置路径仍然可用（只依赖公开 API）。
/// </summary>
public sealed class DependencyInjectionCompatTests
{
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

    private static ServiceProvider Build(Action<QuartzBoxOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会把 ILog 缓存在静态字段里；测试中反复建/释放容器时，
        // 上一个容器释放掉的 LoggerFactory 会被缓存着。用一个永不释放的工厂避免串味。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
        services.AddQuartzBox(options =>
        {
            options.RegisterHostedService = false;
            configure(options);
        });

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ScheduleJob_WithoutIdentity_SharesGeneratedKeyWithTrigger()
    {
        using var provider = Build(options => options.ConfigureQuartz = quartz =>
            quartz.ScheduleJob<CountingJob>(trigger => trigger
                .WithSimpleSchedule(schedule => schedule.WithIntervalInHours(1).WithRepeatCount(0))));

        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var jobKeys = await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup());
        Assert.Single(jobKeys);

        var triggers = await scheduler.GetTriggersOfJob(jobKeys.Single());
        var trigger = Assert.Single(triggers);

        // 原实现保证：任务没有显式 identity 时，任务 key 与触发器 key 一致。
        Assert.Equal(jobKeys.Single().Name, trigger.Key.Name);
        Assert.Equal(jobKeys.Single().Group, trigger.Key.Group);
    }

    [Fact]
    public async Task AddJobAndTrigger_WithExplicitIdentity_KeepsKeys()
    {
        using var provider = Build(options => options.ConfigureQuartz = quartz =>
        {
            quartz.AddJob<CountingJob>(job => job.WithIdentity("explicit", "custom"));
            quartz.AddTrigger(trigger => trigger
                .ForJob("explicit", "custom")
                .WithIdentity("explicit-trigger", "custom")
                .StartNow()
                .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0)));
        });

        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        Assert.NotNull(await scheduler.GetJobDetail(new JobKey("explicit", "custom")));
        Assert.NotNull(await scheduler.GetTrigger(new TriggerKey("explicit-trigger", "custom")));
    }

    [Fact]
    public async Task Scheduler_ActuallyExecutesConfiguredJob()
    {
        CountingJob.Executions = 0;

        using var provider = Build(options => options.ConfigureQuartz = quartz =>
            quartz.ScheduleJob<CountingJob>(trigger => trigger
                .StartNow()
                .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(1).WithRepeatCount(0))));

        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        await scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (Volatile.Read(ref CountingJob.Executions) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);
        Assert.True(Volatile.Read(ref CountingJob.Executions) > 0, "the configured job should have fired");
    }

    [Fact]
    public void ExecutionLimits_AreWrittenAsSchedulerProperties()
    {
        using var provider = Build(options => options.ConfigureQuartz = quartz =>
            quartz.UseExecutionLimits(limits => limits.ForDefaultGroup(2).ForGroup("batch", 1)));

        var quartzOptions = provider.GetRequiredService<IOptions<QuartzOptions>>().Value;

        Assert.Equal("2", quartzOptions["quartz.executionLimit._"]);
        Assert.Equal("1", quartzOptions["quartz.executionLimit.batch"]);
    }

    [Fact]
    public void PersistentStoreSerializer_IsSystemTextJson()
    {
        using var provider = Build(options => options.ConfigureQuartz = quartz =>
            quartz.UsePersistentStore(store =>
            {
                store.UseProperties = true;
                store.UseSystemTextJsonSerializer();
            }));

        var quartzOptions = provider.GetRequiredService<IOptions<QuartzOptions>>().Value;

        // 配置阶段就能验证：持久化存储会使用内置的 System.Text.Json 序列化器。
        // 真正连库留给示例工程，避免测试引入额外的 ADO 提供程序依赖。
        Assert.StartsWith(
            "Quartz.Simpl.SystemTextJsonObjectSerializer",
            quartzOptions["quartz.serializer.type"],
            StringComparison.Ordinal);
        Assert.StartsWith(
            "Quartz.Impl.AdoJobStore.JobStoreTX",
            quartzOptions["quartz.jobStore.type"],
            StringComparison.Ordinal);
    }

    [Fact]
    public void NamedScheduler_IsRegisteredAsProperty()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQuartzBox(options =>
        {
            options.RegisterHostedService = false;
            options.ConfigureQuartz = quartz => quartz.SetProperty("quartz.scheduler.instanceName", "primary");
        });

        using var provider = services.BuildServiceProvider();
        var quartzOptions = provider.GetRequiredService<IOptions<QuartzOptions>>().Value;

        Assert.Equal("primary", quartzOptions["quartz.scheduler.instanceName"]);
    }
}
