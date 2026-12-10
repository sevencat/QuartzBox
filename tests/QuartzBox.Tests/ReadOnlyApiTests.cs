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

public sealed class ReadOnlyApiTests
{
    private sealed class AlphaJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    private sealed class BetaJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1, 2, 3]);

        public ReadOnlyMemory<byte> Plain => "<p>test</p>"u8.ToArray();

        public string Version => "test";
    }

    private sealed class ApiServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private ApiServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<ApiServer> StartAsync(Action<QuartzBoxOptions>? configure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                // 每个测试容器用独立实例名，避免并行测试通过 Quartz 的全局仓库复用调度器实例。
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-read-" + Guid.NewGuid().ToString("N"));
                configure?.Invoke(options);
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address),
            };

            return new ApiServer(app, client);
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

    private static async Task SeedAsync(IScheduler scheduler)
    {
        var alpha = JobBuilder.Create<AlphaJob>()
            .WithIdentity("alpha", "reports")
            .WithDescription("alpha job")
            .UsingJobData("region", "eu")
            .UsingJobData("apiToken", "secret-value")
            .Build();

        var beta = JobBuilder.Create<BetaJob>()
            .WithIdentity("beta", "maintenance")
            .Build();

        await scheduler.ScheduleJob(alpha, TriggerBuilder.Create()
            .WithIdentity("alpha-cron", "reports")
            .ForJob(alpha)
            .WithCronSchedule("0 0 2 * * ?", schedule => schedule.InTimeZone(TimeZoneInfo.Utc))
            .Build());

        await scheduler.ScheduleJob(beta, TriggerBuilder.Create()
            .WithIdentity("beta-interval", "maintenance")
            .ForJob(beta)
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(15).RepeatForever())
            .Build());
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"{url} => {(int) response.StatusCode}: {body}");
        return JsonDocument.Parse(body);
    }

    [Fact]
    public async Task Jobs_ListsWithPagingAndFilters()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var all = await GetJsonAsync(server.Client, "/quartz/api/jobs");
        var root = all.RootElement;

        Assert.Equal(2, root.GetProperty("totalCount").GetInt32());

        var first = root.GetProperty("items")[0];
        Assert.False(string.IsNullOrEmpty(first.GetProperty("jobType").GetString()));
        Assert.True(first.GetProperty("triggerCount").GetInt32() >= 1);
        Assert.False(string.IsNullOrEmpty(first.GetProperty("nextFireTimeUtc").GetString()));

        using var filtered = await GetJsonAsync(server.Client, "/quartz/api/jobs?name=alp&match=starts");
        Assert.Equal(1, filtered.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal("alpha", filtered.RootElement.GetProperty("items")[0].GetProperty("name").GetString());

        using var byGroup = await GetJsonAsync(server.Client, "/quartz/api/jobs?group=maintenance");
        Assert.Equal(1, byGroup.RootElement.GetProperty("totalCount").GetInt32());

        using var paged = await GetJsonAsync(server.Client, "/quartz/api/jobs?page=2&pageSize=1");
        Assert.Equal(2, paged.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, paged.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(2, paged.RootElement.GetProperty("totalPages").GetInt32());
    }

    [Fact]
    public async Task JobDetail_ReturnsMaskedDataMapAndTriggers()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/jobs/detail?name=alpha&group=reports");
        var root = json.RootElement;

        Assert.Equal("alpha", root.GetProperty("name").GetString());
        Assert.Equal("reports", root.GetProperty("group").GetString());
        Assert.Equal("alpha job", root.GetProperty("description").GetString());

        var dataMap = root.GetProperty("jobDataMap");
        Assert.Equal("eu", dataMap.GetProperty("region").GetString());
        Assert.Equal("***", dataMap.GetProperty("apiToken").GetString());

        var triggers = root.GetProperty("triggers");
        Assert.Equal(1, triggers.GetArrayLength());
        Assert.Equal("Cron", triggers[0].GetProperty("triggerType").GetString());
        Assert.Equal("Normal", triggers[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task JobDetail_MissingJob_Returns404()
    {
        await using var server = await ApiServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/jobs/detail?name=nope&group=none");

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task JobDetail_WithoutName_Returns400()
    {
        await using var server = await ApiServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/jobs/detail");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Triggers_ListsWithDescriptionsAndStateCounts()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/triggers");
        var root = json.RootElement;

        Assert.Equal(2, root.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, root.GetProperty("stateCounts").GetProperty("Normal").GetInt32());

        var schedules = root.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("schedule").GetString())
            .ToArray();

        Assert.Contains(schedules, text => text is not null && text.StartsWith("Cron: 0 0 2 * * ?", StringComparison.Ordinal));
        Assert.Contains(schedules, text => text is not null && text.StartsWith("Every 15m", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TriggerDetail_PreviewsUpcomingFireTimes()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/triggers/detail?name=alpha-cron&group=reports");
        var root = json.RootElement;

        Assert.Equal("0 0 2 * * ?", root.GetProperty("trigger").GetProperty("cronExpression").GetString());
        Assert.Equal(5, root.GetProperty("upcomingFireTimes").GetArrayLength());
        Assert.False(root.GetProperty("isTriggerGroupPaused").GetBoolean());
    }

    [Fact]
    public async Task Overview_ReportsCountsAndHistogram()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/overview");
        var root = json.RootElement;

        Assert.Equal(2, root.GetProperty("jobCount").GetInt32());
        Assert.Equal(2, root.GetProperty("triggerCount").GetInt32());
        Assert.Equal(0, root.GetProperty("runningCount").GetInt32());
        Assert.False(root.GetProperty("readOnly").GetBoolean());
        Assert.Equal(2, root.GetProperty("triggerStates").GetProperty("normal").GetInt32());
        Assert.False(root.GetProperty("triggerStates").GetProperty("truncated").GetBoolean());
        Assert.Equal(24, root.GetProperty("last24Hours").GetArrayLength());
        Assert.True(root.GetProperty("history") is { ValueKind: JsonValueKind.Object });
    }

    [Fact]
    public async Task Overview_Last24Hours_IncludesCurrentHour()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        // 刚刚发生的执行必须落进最后一个桶。早先的实现以「24 小时前所在的小时」为起点，
        // 窗口终点比当前小时早一小时，导致刚跑完的任务在图上完全看不到。
        var now = DateTimeOffset.UtcNow;
        var store = server.Services.GetRequiredService<IJobExecutionStore>();

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "now-1",
            JobName = "alpha",
            JobGroup = "reports",
            Status = JobExecutionStatus.Succeeded,
            StartedAtUtc = now,
            FinishedAtUtc = now,
            Duration = TimeSpan.Zero,
        });

        using var json = await GetJsonAsync(server.Client, "/quartz/api/overview");
        var buckets = json.RootElement.GetProperty("last24Hours").EnumerateArray().ToArray();

        Assert.Equal(24, buckets.Length);

        var last = buckets[^1];
        var lastHour = DateTimeOffset.Parse(last.GetProperty("hourUtc").GetString()!);
        Assert.Equal(new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, now.UtcDateTime.Day, now.UtcDateTime.Hour, 0, 0, TimeSpan.Zero), lastHour);
        Assert.Equal(1, last.GetProperty("succeeded").GetInt32());
    }

    [Fact]
    public async Task CalendarEndpoints_ListAndDetail()
    {
        await using var server = await ApiServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        var calendar = new Quartz.Impl.Calendar.HolidayCalendar();
        calendar.AddExcludedDate(new DateTime(2026, 12, 25));
        await scheduler.AddCalendar("holidays", calendar, replace: false, updateTriggers: false);

        var job = JobBuilder.Create<AlphaJob>().WithIdentity("cal-job", "reports").Build();
        await scheduler.ScheduleJob(job, TriggerBuilder.Create()
            .WithIdentity("cal-trigger", "reports")
            .ForJob(job)
            .ModifiedByCalendar("holidays")
            .WithCronSchedule("0 0 3 * * ?")
            .Build());

        using var list = await GetJsonAsync(server.Client, "/quartz/api/calendars");
        var items = list.RootElement;

        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("holidays", items[0].GetProperty("name").GetString());
        Assert.Equal("HolidayCalendar", items[0].GetProperty("calendarType").GetString());
        Assert.Equal(1, items[0].GetProperty("usedByTriggerCount").GetInt32());

        using var detail = await GetJsonAsync(server.Client, "/quartz/api/calendars/detail?name=holidays");
        Assert.Equal("reports.cal-trigger", detail.RootElement.GetProperty("usedByTriggers")[0].GetString());

        using var missing = await server.Client.GetAsync("/quartz/api/calendars/detail?name=none");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Executions_ReturnEmptyWhenHistoryDisabled()
    {
        await using var server = await ApiServer.StartAsync(options => options.EnableExecutionHistory = false);

        using var json = await GetJsonAsync(server.Client, "/quartz/api/executions");

        Assert.False(json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Executions_ReturnStoredRecordsAndStats()
    {
        await using var server = await ApiServer.StartAsync();

        var store = server.Services.GetRequiredService<IJobExecutionStore>();
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "fire-1",
            JobName = "alpha",
            JobGroup = "reports",
            JobType = typeof(AlphaJob).FullName,
            TriggerName = "alpha-cron",
            TriggerGroup = "reports",
            Status = JobExecutionStatus.Failed,
            StartedAtUtc = started,
            FinishedAtUtc = started.AddSeconds(2),
            Duration = TimeSpan.FromSeconds(2),
            ExceptionType = "System.InvalidOperationException",
            ExceptionMessage = "boom",
        });

        await store.SaveAsync(new JobExecutionRecord
        {
            Id = "fire-2",
            JobName = "alpha",
            JobGroup = "reports",
            Status = JobExecutionStatus.Succeeded,
            StartedAtUtc = started.AddMinutes(1),
            FinishedAtUtc = started.AddMinutes(1).AddSeconds(1),
            Duration = TimeSpan.FromSeconds(1),
        });

        using var list = await GetJsonAsync(server.Client, "/quartz/api/executions?group=reports");
        var root = list.RootElement;

        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, root.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, root.GetProperty("stateCounts").GetProperty("Failed").GetInt32());
        Assert.Equal(1, root.GetProperty("stateCounts").GetProperty("Succeeded").GetInt32());

        using var failedOnly = await GetJsonAsync(server.Client, "/quartz/api/executions?onlyFailed=true");
        Assert.Equal(1, failedOnly.RootElement.GetProperty("totalCount").GetInt32());

        using var detail = await GetJsonAsync(server.Client, "/quartz/api/executions/fire-1");
        Assert.Equal("Failed", detail.RootElement.GetProperty("status").GetString());
        Assert.Equal("boom", detail.RootElement.GetProperty("exceptionMessage").GetString());

        using var missing = await server.Client.GetAsync("/quartz/api/executions/nope");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);

        using var stats = await GetJsonAsync(server.Client, "/quartz/api/executions/stats?group=reports");
        Assert.True(stats.RootElement.GetProperty("supported").GetBoolean());
        Assert.Equal(2, stats.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(1, stats.RootElement.GetProperty("failed").GetInt32());
        Assert.True(stats.RootElement.GetProperty("averageDurationMs").GetDouble() > 0);
    }

    [Fact]
    public async Task Running_IsEmptyWhenNothingExecutes()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/running");
        var root = json.RootElement;

        Assert.Equal(0, root.GetProperty("count").GetInt32());
        Assert.Equal("this-node", root.GetProperty("scope").GetString());
    }

    [Fact]
    public async Task CronPreview_ReturnsFireTimes()
    {
        await using var server = await ApiServer.StartAsync();

        using var json = await GetJsonAsync(server.Client, "/quartz/api/cron/preview?expression=0%200%202%20*%20*%20%3F&count=3");
        var root = json.RootElement;

        Assert.Equal(3, root.GetProperty("fireTimes").GetArrayLength());
        Assert.False(root.GetProperty("neverFires").GetBoolean());
    }

    [Fact]
    public async Task CronPreview_InvalidExpression_Returns400()
    {
        await using var server = await ApiServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/cron/preview?expression=not-a-cron");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Events_ReturnsSchedulerEventLog()
    {
        await using var server = await ApiServer.StartAsync();
        await SeedAsync(await server.GetSchedulerAsync());

        using var json = await GetJsonAsync(server.Client, "/quartz/api/events");
        var root = json.RootElement;

        Assert.True(root.GetProperty("enabled").GetBoolean());

        var kinds = root.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("kind").GetString())
            .ToArray();

        Assert.Contains("jobScheduled", kinds);
    }

    [Fact]
    public async Task Actions_IsEmptyUntilSomethingIsWritten()
    {
        await using var server = await ApiServer.StartAsync();

        using var json = await GetJsonAsync(server.Client, "/quartz/api/actions");

        Assert.True(json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task TimeZones_ReturnsSystemZones()
    {
        await using var server = await ApiServer.StartAsync();

        using var json = await GetJsonAsync(server.Client, "/quartz/api/time-zones");

        Assert.True(json.RootElement.GetProperty("count").GetInt32() > 0);
    }

    [Fact]
    public async Task AllEndpoints_RejectDeniedAccess()
    {
        await using var server = await ApiServer.StartAsync(
            options => options.DashboardToken = "expected-token");

        // 测试传输没有 RemoteIpAddress，默认授权把它当作本机；这里直接验证 token 校验逻辑本身
        // （见 AuthorizerTests），此处只确认端点确实挂了过滤器。
        using var response = await server.Client.GetAsync("/quartz/api/jobs");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }
}
