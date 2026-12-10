using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using QuartzBox.Hosting;
using Xunit;

namespace QuartzBox.Tests;

public sealed class HostingIntegrationTests
{
    private sealed class NoopJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    [Fact]
    public void AddQuartzBox_RegistersOptionsAndQuartzHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
        services.AddQuartz(q => q.AddJob<NoopJob>(job => job.WithIdentity("noop")));
        services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
        services.AddQuartzBox(options => options.PathBase = "/ops");

        using var provider = services.BuildServiceProvider();

        Assert.Equal("/ops", provider.GetRequiredService<QuartzBoxOptions>().PathBase);
        Assert.NotNull(provider.GetRequiredService<ISchedulerFactory>());
        // 宿主与 QuartzBox 各调用一次，托管服务仍然只有一个。
        Assert.Single(provider.GetServices<IHostedService>(), service => service is QuartzHostedService);
    }

    [Fact]
    public void AddQuartzBox_WithoutHostSetup_RegistersSchedulerAndHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        services.AddQuartzBox();

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<ISchedulerFactory>());
        Assert.Single(provider.GetServices<IHostedService>(), service => service is QuartzHostedService);
    }

    [Fact]
    public void AddQuartzBox_RunsConfigureQuartz()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
        var configured = false;

        services.AddQuartzBox(options => options.ConfigureQuartz = quartz =>
        {
            configured = true;
            quartz.SetProperty("quartz.scheduler.instanceName", "from-quartzbox");
        });

        using var provider = services.BuildServiceProvider();

        Assert.True(configured);
    }

    [Fact]
    public async Task SchedulerListener_IsAttachedAndRecordsLifecycleEvents()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
        services.AddQuartzBox(options => options.RegisterHostedService = false);

        using var provider = services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        Assert.Contains(
            scheduler.ListenerManager.GetSchedulerListeners(),
            listener => listener is QuartzBoxSchedulerListener);

        await scheduler.Start();
        await scheduler.Shutdown(waitForJobsToComplete: false);

        var events = provider.GetRequiredService<IQuartzBoxEventLog>().Recent();
        Assert.Contains(events, item => item.Kind == QuartzBoxEventKind.SchedulerStarted);
        Assert.Contains(events, item => item.Kind == QuartzBoxEventKind.SchedulerShutdown);
    }

    [Fact]
    public async Task SchedulerListener_RecordsJobAndTriggerChanges()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();
        services.AddQuartzBox(options => options.RegisterHostedService = false);

        using var provider = services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var job = JobBuilder.Create<NoopJob>().WithIdentity("nightly", "reports").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("nightly-at-2", "reports")
            .ForJob(job)
            .WithCronSchedule("0 0 2 * * ?")
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        var events = provider.GetRequiredService<IQuartzBoxEventLog>().Recent();
        Assert.Contains(events, item => item.Kind == QuartzBoxEventKind.JobAdded && item.Subject == "job:reports/nightly");
        Assert.Contains(events, item => item.Kind == QuartzBoxEventKind.JobScheduled && item.Subject == "trigger:reports/nightly-at-2");
    }

    [Fact]
    public void AddQuartzBox_IsIdempotent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Quartz 的 LibLog 会静态缓存 ILog；测试中反复建/释放容器时，别让它抓到会被释放的工厂。
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        services.AddQuartzBox();
        var listenCountAfterFirst = services.Count(descriptor => descriptor.ServiceType == typeof(QuartzBoxSchedulerListener));
        services.AddQuartzBox();

        Assert.Equal(1, listenCountAfterFirst);
        Assert.Equal(1, services.Count(descriptor => descriptor.ServiceType == typeof(QuartzBoxSchedulerListener)));
    }

    [Fact]
    public void EventLog_KeepsNewestFirstAndHonoursCapacity()
    {
        var log = new QuartzBoxEventLog(capacity: 2);
        var start = DateTimeOffset.UnixEpoch;

        log.Append(new QuartzBoxEvent(start, QuartzBoxEventKind.JobAdded, "job:a/1"));
        log.Append(new QuartzBoxEvent(start.AddMinutes(1), QuartzBoxEventKind.JobDeleted, "job:a/2"));
        log.Append(new QuartzBoxEvent(start.AddMinutes(2), QuartzBoxEventKind.JobPaused, "job:a/3"));

        var recent = log.Recent();
        Assert.Equal(2, recent.Count);
        Assert.Equal("job:a/3", recent[0].Subject);
        Assert.Equal("job:a/2", recent[1].Subject);
        Assert.Empty(log.Recent(0));
    }

    [Theory]
    [InlineData("/quartz", "/quartz")]
    [InlineData("/quartz/", "/quartz")]
    [InlineData("/", "/")]
    public void PathBase_IsNormalized(string input, string expected)
    {
        Assert.Equal(expected, new QuartzBoxOptions { PathBase = input }.PathBase);
    }

    [Fact]
    public void PathBase_RejectsRelativePath()
    {
        Assert.Throws<ArgumentException>(() => new QuartzBoxOptions { PathBase = "quartz" });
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
}
