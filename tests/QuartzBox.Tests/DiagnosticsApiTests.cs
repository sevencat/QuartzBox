using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;

using Xunit;

namespace QuartzBox.Tests;

public sealed class DiagnosticsApiTests
{
    private sealed class NoopJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    [DisallowConcurrentExecution]
    private sealed class ExclusiveJob : IJob
    {
        public static readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Execute(IJobExecutionContext context)
        {
            // 阻塞到测试放行，用于稳定地制造「正在执行」。
            await Gate.Task.WaitAsync(TimeSpan.FromSeconds(20), context.CancellationToken);
        }
    }

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    private sealed class DiagnosticsServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private DiagnosticsServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<DiagnosticsServer> StartAsync(Action<QuartzBoxOptions>? configure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-diag-" + Guid.NewGuid().ToString("N"));
                configure?.Invoke(options);
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
            await scheduler.Start();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new DiagnosticsServer(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private static async Task SeedAsync(IScheduler scheduler, string name, string group = "reports", string cron = "0 0 2 * * ?")
    {
        var job = JobBuilder.Create<NoopJob>().WithIdentity(name, group).Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", group)
            .ForJob(job)
            .WithCronSchedule(cron)
            .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    private static async Task<JsonDocument> DiagnoseAsync(HttpClient client, string name, string group = "reports")
    {
        using var response = await client.GetAsync(
            $"/quartz/api/diagnostics/trigger?name={Uri.EscapeDataString(name)}&group={Uri.EscapeDataString(group)}");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"diagnostics failed: {(int) response.StatusCode} {body}");

        return JsonDocument.Parse(body);
    }

    private static JsonElement.ArrayEnumerator Checks(JsonDocument document) =>
        document.RootElement.GetProperty("checks").EnumerateArray();

    private static JsonElement FindCheck(JsonDocument document, string code) =>
        Checks(document).First(check => check.GetProperty("code").GetString() == code);

    [Fact]
    public async Task HealthyTrigger_ReportsFiring()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync(), "healthy");

        using var json = await DiagnoseAsync(server.Client, "healthy");
        var root = json.RootElement;

        Assert.Equal("firing", root.GetProperty("verdict").GetString());
        Assert.Equal("Normal", root.GetProperty("state").GetString());
        Assert.Equal("healthy-trigger", root.GetProperty("name").GetString());
        Assert.Equal("reports", root.GetProperty("jobGroup").GetString());

        // 十项检查全部覆盖到，且没有任何 block。
        Assert.Equal(10, root.GetProperty("checks").GetArrayLength());
        Assert.DoesNotContain(Checks(json), check => check.GetProperty("level").GetString() == "block");
        Assert.Equal("ok", FindCheck(json, "scheduler").GetProperty("level").GetString());
        Assert.Equal("ok", FindCheck(json, "trigger-state").GetProperty("level").GetString());
    }

    [Fact]
    public async Task PausedTrigger_IsBlockedWithResumeFix()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "paused");
        await scheduler.PauseTrigger(new TriggerKey("paused-trigger", "reports"));

        using var json = await DiagnoseAsync(server.Client, "paused");

        Assert.Equal("blocked", json.RootElement.GetProperty("verdict").GetString());

        var check = FindCheck(json, "trigger-state");
        Assert.Equal("block", check.GetProperty("level").GetString());
        Assert.Equal("resume-trigger", check.GetProperty("fix").GetString());
    }

    [Fact]
    public async Task PausedGroup_IsBlocked()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "grouped");
        await scheduler.PauseTriggers(Quartz.Impl.Matchers.GroupMatcher<TriggerKey>.GroupEquals("reports"));

        using var json = await DiagnoseAsync(server.Client, "grouped");

        Assert.Equal("blocked", json.RootElement.GetProperty("verdict").GetString());
        Assert.Equal("block", FindCheck(json, "trigger-group-paused").GetProperty("level").GetString());
        Assert.Equal("resume-trigger-group", FindCheck(json, "trigger-group-paused").GetProperty("fix").GetString());
    }

    [Fact]
    public async Task StandbyScheduler_IsBlocked()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "standby");
        await scheduler.Standby();

        using var json = await DiagnoseAsync(server.Client, "standby");

        Assert.Equal("blocked", json.RootElement.GetProperty("verdict").GetString());

        var check = FindCheck(json, "scheduler");
        Assert.Equal("block", check.GetProperty("level").GetString());
        Assert.Equal("start-scheduler", check.GetProperty("fix").GetString());
    }

    [Fact]
    public async Task ExclusiveJobRunning_IsWarned()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        var job = JobBuilder.Create<ExclusiveJob>().WithIdentity("exclusive", "reports").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("exclusive-trigger", "reports")
            .ForJob(job)
            .WithCronSchedule("0 0 2 * * ?")
            .Build();
        await scheduler.ScheduleJob(job, trigger);

        // 手动触发一次并让它卡在作业体里。
        await scheduler.TriggerJob(new JobKey("exclusive", "reports"));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await scheduler.GetCurrentlyExecutingJobs()).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        try
        {
            // TriggerJob 会额外生成一个临时触发器，所以要按触发器名定位。
            using var json = await DiagnoseAsync(server.Client, "exclusive-trigger");

            Assert.Equal("attention", json.RootElement.GetProperty("verdict").GetString());

            var check = FindCheck(json, "concurrency");
            Assert.Equal("warn", check.GetProperty("level").GetString());
            Assert.Contains("禁止并发", check.GetProperty("title").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            ExclusiveJob.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task CompletedOneShotTrigger_IsRemovedByQuartz_AndDiagnosticsSaysSo()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        var job = JobBuilder.Create<NoopJob>().WithIdentity("once", "reports").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("once-trigger", "reports")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(-5))
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        // 等它跑完：RAMJobStore 在触发器完成后会把它（以及非 durable 的任务）移除。
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await scheduler.CheckExists(trigger.Key) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Assert.False(await scheduler.CheckExists(trigger.Key), "one-shot trigger should be gone after it fired");

        // 诊断应给出「已不在调度器里，可能已完成」的解释，而不是干瘪的 404。
        using var response = await server.Client.GetAsync("/quartz/api/diagnostics/trigger?name=once-trigger&group=reports");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("completed", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LastFailure_IsReported()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "failing");

        var store = server.Services.GetRequiredService<IJobExecutionStore>();
        var now = DateTimeOffset.UtcNow;

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "fail-1",
            JobName = "failing",
            JobGroup = "reports",
            Status = JobExecutionStatus.Failed,
            StartedAtUtc = now.AddMinutes(-1),
            FinishedAtUtc = now,
            Duration = TimeSpan.FromMinutes(1),
            ExceptionType = "System.InvalidOperationException",
            ExceptionMessage = "kaboom",
        });

        using var json = await DiagnoseAsync(server.Client, "failing");

        var check = FindCheck(json, "last-run");
        Assert.Equal("warn", check.GetProperty("level").GetString());
        Assert.Contains("kaboom", check.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutionGroupLimit_IsReadFromConfiguration()
    {
        await using var server = await DiagnosticsServer.StartAsync(options => options.ConfigureQuartz = quartz =>
        {
            quartz.SetProperty("quartz.scheduler.instanceName", "qb-diag-" + Guid.NewGuid().ToString("N"));
            quartz.UseExecutionLimits(limits => limits.ForGroup("batch", 0));
        });

        var scheduler = await server.GetSchedulerAsync();

        var job = JobBuilder.Create<NoopJob>().WithIdentity("limited", "reports").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("limited-trigger", "reports")
            .ForJob(job)
            .WithCronSchedule("0 0 2 * * ?")
            .WithExecutionGroup("batch")
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        using var json = await DiagnoseAsync(server.Client, "limited");

        var check = FindCheck(json, "execution-limit");
        Assert.Equal("block", check.GetProperty("level").GetString());
        Assert.Contains("batch", check.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal("blocked", json.RootElement.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task CalendarExclusion_IsInformationOnly()
    {
        await using var server = await DiagnosticsServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        var calendar = new Quartz.Impl.Calendar.HolidayCalendar();

        // HolidayCalendar 按「日历时区里的本地日期」比较，不能直接塞 UTC 日期，
        // 否则跨时区时会把隔天当成今天（例如 UTC+8 的凌晨）。
        var localToday = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, calendar.TimeZone).Date;
        calendar.AddExcludedDate(localToday);
        await scheduler.AddCalendar("today-off", calendar, replace: true, updateTriggers: false);

        var job = JobBuilder.Create<NoopJob>().WithIdentity("cal", "reports").Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("cal-trigger", "reports")
            .ForJob(job)
            .ModifiedByCalendar("today-off")
            .WithCronSchedule("0 0 2 * * ?")
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        using var json = await DiagnoseAsync(server.Client, "cal");

        var check = FindCheck(json, "calendar");
        Assert.Equal("info", check.GetProperty("level").GetString());
        Assert.Contains("today-off", check.GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownTrigger_Returns404()
    {
        await using var server = await DiagnosticsServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/diagnostics/trigger?name=ghost&group=none");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MissingName_Returns400()
    {
        await using var server = await DiagnosticsServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/diagnostics/trigger");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HistoryDisabled_ReportsUnknownLastRun()
    {
        await using var server = await DiagnosticsServer.StartAsync(options => options.EnableExecutionHistory = false);
        await SeedAsync(await server.GetSchedulerAsync(), "no-history");

        using var json = await DiagnoseAsync(server.Client, "no-history");

        var check = FindCheck(json, "last-run");
        Assert.Equal("unknown", check.GetProperty("level").GetString());
    }
}
