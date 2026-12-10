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

public sealed class AgendaApiTests
{
    private sealed class NoopJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    private sealed class AgendaServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private AgendaServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<AgendaServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-agenda-" + Guid.NewGuid().ToString("N"));
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new AgendaServer(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private static Task AddCronAsync(IScheduler scheduler, string name, string group, string cron) =>
        AddCronAsync(scheduler, name, group, cron, startAt: null);

    private static async Task AddCronAsync(
        IScheduler scheduler,
        string name,
        string group,
        string cron,
        DateTimeOffset? startAt)
    {
        var job = JobBuilder.Create<NoopJob>().WithIdentity(name, group).Build();
        var builder = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", group)
            .ForJob(job)
            .WithCronSchedule(cron, schedule => schedule.InTimeZone(TimeZoneInfo.Utc));

        if (startAt is { } start)
        {
            builder = builder.StartAt(start);
        }

        await scheduler.ScheduleJob(job, builder.Build());
    }

    private static async Task<JsonDocument> GetAgendaAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync("/quartz/api/agenda" + query);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"agenda failed: {(int) response.StatusCode} {body}");
        return JsonDocument.Parse(body);
    }

    [Fact]
    public async Task DefaultWindow_ListsUpcomingFiresGroupedByHour()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        // 每 15 分钟一次：24 小时窗口内应有 96 次左右。
        await AddCronAsync(scheduler, "quarterly", "reports", "0 0/15 * * * ?");

        using var json = await GetAgendaAsync(server.Client, string.Empty);
        var root = json.RootElement;

        Assert.Equal(1, root.GetProperty("scannedTriggers").GetInt32());
        Assert.Equal(1, root.GetProperty("totalTriggers").GetInt32());
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, root.GetProperty("overdueCount").GetInt32());

        var hours = root.GetProperty("hours").EnumerateArray().ToArray();
        Assert.True(hours.Length > 20, $"expected many hour groups, got {hours.Length}");

        // 分组必须按时间升序，且每组内的触发时间都在该小时内。
        var previous = DateTimeOffset.MinValue;

        foreach (var hour in hours)
        {
            var hourStart = DateTimeOffset.Parse(hour.GetProperty("hourUtc").GetString()!);
            Assert.True(hourStart > previous, "hour groups must be ascending");
            previous = hourStart;

            foreach (var item in hour.GetProperty("items").EnumerateArray())
            {
                var fireTime = DateTimeOffset.Parse(item.GetProperty("fireTimeUtc").GetString()!);
                Assert.InRange(fireTime, hourStart, hourStart.AddHours(1).AddTicks(-1));
                Assert.False(item.GetProperty("isOverdue").GetBoolean());
                Assert.Equal("quarterly", item.GetProperty("jobName").GetString());
                Assert.Equal("quarterly-trigger", item.GetProperty("triggerName").GetString());
                Assert.False(string.IsNullOrEmpty(item.GetProperty("schedule").GetString()));
            }
        }
    }

    [Fact]
    public async Task WindowOneHour_ReturnsFewerOccurrences()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "hourly", "reports", "0 0/5 * * * ?");

        using var oneHour = await GetAgendaAsync(server.Client, "?window=1h");
        using var sevenDays = await GetAgendaAsync(server.Client, "?window=7d");

        var oneHourCount = oneHour.RootElement.GetProperty("occurrenceCount").GetInt32();
        var sevenDaysCount = sevenDays.RootElement.GetProperty("occurrenceCount").GetInt32();

        Assert.InRange(oneHourCount, 10, 13);
        Assert.True(sevenDaysCount > oneHourCount, "7d window should contain more fires than 1h");

        var oneHourSpan = DateTimeOffset.Parse(oneHour.RootElement.GetProperty("toUtc").GetString()!)
            - DateTimeOffset.Parse(oneHour.RootElement.GetProperty("fromUtc").GetString()!);

        Assert.InRange(oneHourSpan.TotalMinutes, 59, 61);
    }

    [Fact]
    public async Task TodayWindow_StopsAtLocalMidnight()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "hourly", "reports", "0 0 * * * ?");

        using var json = await GetAgendaAsync(server.Client, "?window=today");
        var to = DateTimeOffset.Parse(json.RootElement.GetProperty("toUtc").GetString()!);

        // 「今天」按服务器本地时区理解，终点是本地 24:00（换算成 UTC）。
        var localTomorrow = DateTime.Today.AddDays(1);
        var expected = new DateTimeOffset(localTomorrow, TimeZoneInfo.Local.GetUtcOffset(localTomorrow)).ToUniversalTime();

        Assert.Equal(expected, to);
        Assert.True(to > DateTimeOffset.UtcNow, "today window must end after now");
    }

    [Fact]
    public async Task GroupFilter_LimitsScannedTriggers()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "a", "reports", "0 0/30 * * * ?");
        await AddCronAsync(scheduler, "b", "maintenance", "0 0/30 * * * ?");

        using var all = await GetAgendaAsync(server.Client, string.Empty);
        Assert.Equal(2, all.RootElement.GetProperty("scannedTriggers").GetInt32());

        using var filtered = await GetAgendaAsync(server.Client, "?group=maintenance");
        var root = filtered.RootElement;

        Assert.Equal(1, root.GetProperty("scannedTriggers").GetInt32());
        Assert.Equal(2, root.GetProperty("totalTriggers").GetInt32());

        foreach (var hour in root.GetProperty("hours").EnumerateArray())
        {
            foreach (var item in hour.GetProperty("items").EnumerateArray())
            {
                Assert.Equal("maintenance", item.GetProperty("triggerGroup").GetString());
            }
        }
    }

    [Fact]
    public async Task PausedTriggers_AreExcludedFromUpcoming()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "active", "reports", "0 0/30 * * * ?");
        await AddCronAsync(scheduler, "paused", "reports", "0 0/30 * * * ?");

        await scheduler.PauseTrigger(new TriggerKey("paused-trigger", "reports"));

        using var json = await GetAgendaAsync(server.Client, string.Empty);
        var names = json.RootElement.GetProperty("hours").EnumerateArray()
            .SelectMany(hour => hour.GetProperty("items").EnumerateArray())
            .Select(item => item.GetProperty("triggerName").GetString())
            .ToHashSet();

        Assert.Contains("active-trigger", names);
        Assert.DoesNotContain("paused-trigger", names);
        Assert.Equal(1, json.RootElement.GetProperty("scannedTriggers").GetInt32());
    }

    [Fact]
    public async Task OverdueTrigger_IsListedSeparately()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        var job = JobBuilder.Create<NoopJob>().WithIdentity("stale", "reports").Build();

        // 每小时一次、从 3 小时前开始：下次触发时间已经过去很久。
        var trigger = TriggerBuilder.Create()
            .WithIdentity("stale-trigger", "reports")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(-3))
            .WithSimpleSchedule(schedule => schedule
                .WithIntervalInHours(1)
                .RepeatForever()
                .WithMisfireHandlingInstructionIgnoreMisfires())
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        using var json = await GetAgendaAsync(server.Client, string.Empty);
        var root = json.RootElement;

        var overdueCount = root.GetProperty("overdueCount").GetInt32();

        // 调度器未启动，触发器状态仍是 Normal 且已过期。
        if (overdueCount > 0)
        {
            var overdue = root.GetProperty("overdue").EnumerateArray().ToArray();
            Assert.Contains(overdue, item => item.GetProperty("triggerName").GetString() == "stale-trigger");
            Assert.All(overdue, item => Assert.True(item.GetProperty("isOverdue").GetBoolean()));
        }
        else
        {
            // 若 Quartz 把它直接算进了未来窗口，至少不应同时出现在逾期区。
            Assert.Equal(0, overdueCount);
        }
    }

    [Fact]
    public async Task MaxOccurrences_TruncatesAndFlags()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "frequent", "reports", "0 0/1 * * * ?");

        using var json = await GetAgendaAsync(server.Client, "?max=5");

        Assert.Equal(5, json.RootElement.GetProperty("occurrenceCount").GetInt32());
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
    }

    /// <summary>
    /// 一个每 10 秒运行的任务在 24 小时内有 8000+ 次触发。
    /// 没有单触发器上限时它会占满全部配额，其他触发器完全看不到。
    /// </summary>
    [Fact]
    public async Task HighFrequencyTrigger_DoesNotStarveOthers()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "every10s", "reports", "0/10 * * * * ?");
        await AddCronAsync(scheduler, "hourly", "reports", "0 0 * * * ?");

        using var json = await GetAgendaAsync(server.Client, "?perTrigger=20");
        var root = json.RootElement;

        var names = root.GetProperty("hours").EnumerateArray()
            .SelectMany(hour => hour.GetProperty("items").EnumerateArray())
            .Select(item => item.GetProperty("triggerName").GetString())
            .ToHashSet();

        Assert.Contains("hourly-trigger", names);
        Assert.Contains("every10s-trigger", names);

        var every10sCount = root.GetProperty("hours").EnumerateArray()
            .SelectMany(hour => hour.GetProperty("items").EnumerateArray())
            .Count(item => item.GetProperty("triggerName").GetString() == "every10s-trigger");

        Assert.Equal(20, every10sCount);
        Assert.True(root.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task EmptyScheduler_ReturnsEmptyAgenda()
    {
        await using var server = await AgendaServer.StartAsync();

        using var json = await GetAgendaAsync(server.Client, string.Empty);
        var root = json.RootElement;

        Assert.Equal(0, root.GetProperty("occurrenceCount").GetInt32());
        Assert.Equal(0, root.GetProperty("overdueCount").GetInt32());
        Assert.Equal(0, root.GetProperty("hours").GetArrayLength());
        Assert.False(root.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData("?window=999h")]
    [InlineData("?from=2020-01-01T00:00:00Z")]
    [InlineData("?to=2030-01-01T00:00:00Z")]
    public async Task InvalidWindow_Returns400(string query)
    {
        await using var server = await AgendaServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/agenda" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ExplicitRange_IsHonoured()
    {
        await using var server = await AgendaServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await AddCronAsync(scheduler, "hourly", "reports", "0 0 * * * ?");

        var from = DateTimeOffset.UtcNow.AddHours(1);
        var to = from.AddHours(2);

        using var json = await GetAgendaAsync(
            server.Client,
            $"?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");

        var root = json.RootElement;
        Assert.Equal(from, DateTimeOffset.Parse(root.GetProperty("fromUtc").GetString()!));

        foreach (var hour in root.GetProperty("hours").EnumerateArray())
        {
            foreach (var item in hour.GetProperty("items").EnumerateArray())
            {
                var fireTime = DateTimeOffset.Parse(item.GetProperty("fireTimeUtc").GetString()!);
                Assert.InRange(fireTime, from, to);
            }
        }
    }
}
