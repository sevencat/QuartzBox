using System.Net;
using System.Text;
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

public sealed class CalendarMutationApiTests
{
    private const string CsrfHeader = QuartzBoxApiConventions.RequestHeader;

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

    private sealed class CalendarServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private CalendarServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<CalendarServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-cal-" + Guid.NewGuid().ToString("N"));
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new CalendarServer(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private static HttpRequestMessage Post(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(CsrfHeader, "1");
        return request;
    }

    private static HttpRequestMessage Delete(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.Add(CsrfHeader, "1");
        return request;
    }

    [Fact]
    public async Task CreateHolidayCalendar_AndReadBackDetails()
    {
        await using var server = await CalendarServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "holidays",
            kind = "holiday",
            description = "公司假期",
            dates = new[] { "2026-12-25", "2026-12-31" },
        }));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var calendar = await (await server.GetSchedulerAsync()).GetCalendar("holidays");
        Assert.NotNull(calendar);
        Assert.IsType<Quartz.Impl.Calendar.HolidayCalendar>(calendar);

        using var detail = await server.Client.GetAsync("/quartz/api/calendars/detail?name=holidays");
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.Equal("holiday", root.GetProperty("kind").GetString());
        Assert.Equal("公司假期", root.GetProperty("description").GetString());

        var dates = root.GetProperty("dates").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(new string?[] { "2026-12-25", "2026-12-31" }, dates);
    }

    [Fact]
    public async Task CreateWeeklyCalendar_ExcludesWeekends()
    {
        await using var server = await CalendarServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "weekends",
            kind = "weekly",
            weekdays = new[] { "Saturday", "Sunday" },
        }));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var detail = await server.Client.GetAsync("/quartz/api/calendars/detail?name=weekends");
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());

        var days = json.RootElement.GetProperty("weekdays").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("Saturday", days);
        Assert.Contains("Sunday", days);
    }

    [Fact]
    public async Task CreateMonthlyCalendar_ExcludesFirstAndFifteenth()
    {
        await using var server = await CalendarServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "paydays",
            kind = "monthly",
            days = new[] { 1, 15 },
        }));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var detail = await server.Client.GetAsync("/quartz/api/calendars/detail?name=paydays");
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());

        var days = json.RootElement.GetProperty("days").EnumerateArray().Select(item => item.GetInt32()).ToArray();
        Assert.Equal([1, 15], days);
    }

    [Fact]
    public async Task CreateCronCalendar_StoresExpression()
    {
        await using var server = await CalendarServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "business-hours",
            kind = "cron",
            cron = "0 0 9-17 ? * MON-FRI",
        }));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var detail = await server.Client.GetAsync("/quartz/api/calendars/detail?name=business-hours");
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());

        Assert.Equal("0 0 9-17 ? * MON-FRI", json.RootElement.GetProperty("cron").GetString());
    }

    [Fact]
    public async Task CreateCronCalendar_InvalidExpression_Returns400()
    {
        await using var server = await CalendarServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "bad",
            kind = "cron",
            cron = "not-a-cron",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_UnknownKind_Returns400()
    {
        await using var server = await CalendarServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "x",
            kind = "lunar",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_ExistingWithoutReplace_Returns409()
    {
        await using var server = await CalendarServer.StartAsync();

        var payload = new { name = "dup", kind = "holiday", dates = new[] { "2026-01-01" } };

        using var first = await server.Client.SendAsync(Post("/quartz/api/calendars", payload));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var second = await server.Client.SendAsync(Post("/quartz/api/calendars", payload));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Create_WithReplace_OverwritesAndUpdatesTriggers()
    {
        await using var server = await CalendarServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        using var first = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "shift",
            kind = "holiday",
            dates = new[] { "2026-05-01" },
        }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var job = JobBuilder.Create<NoopJob>().WithIdentity("cal-job", "reports").Build();
        await scheduler.ScheduleJob(job, TriggerBuilder.Create()
            .WithIdentity("cal-trigger", "reports")
            .ForJob(job)
            .ModifiedByCalendar("shift")
            .WithCronSchedule("0 0 3 * * ?")
            .Build());

        using var replaced = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "shift",
            kind = "holiday",
            dates = new[] { "2026-05-02", "2026-05-03" },
            replace = true,
        }));

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);

        using var json = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync());
        Assert.Equal(1, json.RootElement.GetProperty("affectedTriggerCount").GetInt32());
        Assert.False(json.RootElement.GetProperty("created").GetBoolean());

        using var detail = await server.Client.GetAsync("/quartz/api/calendars/detail?name=shift");
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());

        var dates = detailJson.RootElement.GetProperty("dates").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(new string?[] { "2026-05-02", "2026-05-03" }, dates);
    }

    [Fact]
    public async Task Delete_RefusesWhenStillReferenced()
    {
        await using var server = await CalendarServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "in-use",
            kind = "holiday",
            dates = new[] { "2026-06-01" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var job = JobBuilder.Create<NoopJob>().WithIdentity("inuse-job", "reports").Build();
        await scheduler.ScheduleJob(job, TriggerBuilder.Create()
            .WithIdentity("inuse-trigger", "reports")
            .ForJob(job)
            .ModifiedByCalendar("in-use")
            .WithCronSchedule("0 0 4 * * ?")
            .Build());

        // Quartz 不允许删除仍被触发器引用的日历（RemoveCalendar 抛 JobPersistenceException），
        // 端点应返回 409 并说明还被几个触发器占用，而不是 500。
        using var response = await server.Client.SendAsync(Delete("/quartz/api/calendars?name=in-use"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("1 trigger", body, StringComparison.Ordinal);
        Assert.NotNull(await scheduler.GetCalendar("in-use"));
    }

    [Fact]
    public async Task Delete_UnbindsWhenTriggersNoLongerUseIt()
    {
        await using var server = await CalendarServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "gone",
            kind = "holiday",
            dates = new[] { "2026-06-01" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var job = JobBuilder.Create<NoopJob>().WithIdentity("gone-job", "reports").Build();
        await scheduler.ScheduleJob(job, TriggerBuilder.Create()
            .WithIdentity("gone-trigger", "reports")
            .ForJob(job)
            .ModifiedByCalendar("gone")
            .WithCronSchedule("0 0 4 * * ?")
            .Build());

        // 先解绑：
        var trigger = await scheduler.GetTrigger(new TriggerKey("gone-trigger", "reports"));
        Assert.NotNull(trigger);

        await scheduler.RescheduleJob(
            trigger.Key,
            trigger.GetTriggerBuilder().ModifiedByCalendar(null).Build());

        using var deleted = await server.Client.SendAsync(Delete("/quartz/api/calendars?name=gone"));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var json = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("deleted").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("affectedTriggerCount").GetInt32());

        Assert.Null(await scheduler.GetCalendar("gone"));
    }

    [Fact]
    public async Task Delete_Missing_Returns404()
    {
        await using var server = await CalendarServer.StartAsync();

        using var response = await server.Client.SendAsync(Delete("/quartz/api/calendars?name=none"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_WithoutName_Returns400()
    {
        await using var server = await CalendarServer.StartAsync();

        using var response = await server.Client.SendAsync(Delete("/quartz/api/calendars"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upsert_IsAudited()
    {
        await using var server = await CalendarServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/calendars", new
        {
            name = "audited",
            kind = "holiday",
            dates = new[] { "2026-07-01" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var actions = await server.Client.GetAsync("/quartz/api/actions?count=10");
        using var json = JsonDocument.Parse(await actions.Content.ReadAsStringAsync());

        Assert.Contains(
            json.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("action").GetString() == "calendar.upsert"
                    && item.GetProperty("target").GetString() == "calendar:audited");
    }

    [Fact]
    public async Task Upsert_RequiresCsrfHeader()
    {
        await using var server = await CalendarServer.StartAsync();

        using var response = await server.Client.PostAsync(
            "/quartz/api/calendars",
            new StringContent(
                JsonSerializer.Serialize(new { name = "x", kind = "holiday", dates = new[] { "2026-08-01" } }),
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
