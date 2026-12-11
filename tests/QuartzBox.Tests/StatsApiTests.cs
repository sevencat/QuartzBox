using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace QuartzBox.Tests;

public sealed class StatsApiTests
{
    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    /// <summary>不支持统计的存储：只实现核心契约。</summary>
    private sealed class PlainStore : IJobExecutionStore
    {
        public ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<JobExecutionRecord?>(null);

        public ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
            JobExecutionQuery query,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new PagedResult<JobExecutionRecord>(Array.Empty<JobExecutionRecord>(), 0, 1, 10));
    }

    private sealed class StatsServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private StatsServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<StatsServer> StartAsync(
            Action<QuartzBoxOptions>? configure = null,
            Action<IServiceCollection>? services = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-stats-" + Guid.NewGuid().ToString("N"));
                configure?.Invoke(options);
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();
            services?.Invoke(builder.Services);

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new StatsServer(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public IServiceProvider Services => app.Services;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static JobExecutionRecord CreateRecord(
        string jobName,
        string group,
        JobExecutionStatus status,
        DateTimeOffset startedAt,
        double durationMs = 100)
    {
        return new JobExecutionRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            JobName = jobName,
            JobGroup = group,
            Status = status,
            StartedAtUtc = startedAt,
            FinishedAtUtc = startedAt.AddMilliseconds(durationMs),
            Duration = TimeSpan.FromMilliseconds(durationMs),
        };
    }

    private static async Task SeedAsync(StatsServer server, params JobExecutionRecord[] records)
    {
        var store = server.Services.GetRequiredService<IJobExecutionStore>();

        foreach (var record in records)
        {
            await store.SaveAsync(record);
        }
    }

    [Fact]
    public async Task Stats_WithoutStatisticsStore_ReportsUnsupported()
    {
        await using var server = await StatsServer.StartAsync(
            services: collection => collection.AddSingleton<IJobExecutionStore, PlainStore>());

        using var response = await server.Client.GetAsync("/quartz/api/stats");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(json.RootElement.GetProperty("supported").GetBoolean());
    }

    [Fact]
    public async Task Stats_ReportsCountsSuccessRateAndDurations()
    {
        await using var server = await StatsServer.StartAsync();
        var now = DateTimeOffset.UtcNow;

        await SeedAsync(
            server,
            CreateRecord("nightly", "reports", JobExecutionStatus.Succeeded, now.AddMinutes(-30), 200),
            CreateRecord("nightly", "reports", JobExecutionStatus.Succeeded, now.AddMinutes(-20), 400),
            CreateRecord("nightly", "reports", JobExecutionStatus.Failed, now.AddMinutes(-10), 600),
            // 范围外：不应计入 24h 统计。
            CreateRecord("nightly", "reports", JobExecutionStatus.Succeeded, now.AddDays(-10), 100));

        using var response = await server.Client.GetAsync("/quartz/api/stats?range=24h&name=nightly&group=reports");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.True(root.GetProperty("supported").GetBoolean());
        Assert.Equal(3, root.GetProperty("total").GetInt32());
        Assert.Equal(2, root.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        Assert.Equal(0.6667, Math.Round(root.GetProperty("successRate").GetDouble(), 4));
        Assert.True(root.GetProperty("averageDurationMs").GetDouble() > 0);
        Assert.True(root.GetProperty("p95DurationMs").GetDouble() > 0);
        Assert.Equal(1, root.GetProperty("consecutiveFailures").GetInt32());
    }

    [Fact]
    public async Task Stats_ThirtyDayRangeIncludesOlderRecords()
    {
        await using var server = await StatsServer.StartAsync();
        var now = DateTimeOffset.UtcNow;

        await SeedAsync(
            server,
            // 注意：内存存储默认按 HistoryRetention（7 天）裁剪，所以用 5 天前的记录；
            // 更早的记录会在 SaveAsync 时就被裁掉，那是保留策略的预期行为。
            CreateRecord("monthly", "reports", JobExecutionStatus.Succeeded, now.AddDays(-5)),
            CreateRecord("monthly", "reports", JobExecutionStatus.Succeeded, now.AddHours(-2)));

        using var oneDay = await server.Client.GetAsync("/quartz/api/stats?range=24h&name=monthly&group=reports");
        using var oneDayJson = JsonDocument.Parse(await oneDay.Content.ReadAsStringAsync());

        using var month = await server.Client.GetAsync("/quartz/api/stats?range=30d&name=monthly&group=reports");
        using var monthJson = JsonDocument.Parse(await month.Content.ReadAsStringAsync());

        Assert.Equal(1, oneDayJson.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(2, monthJson.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Stats_EmptyWindow_ReportsNullSuccessRate()
    {
        await using var server = await StatsServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/stats?name=ghost&group=none");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(0, json.RootElement.GetProperty("total").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("successRate", out _));
    }

    [Theory]
    [InlineData("?range=1y")]
    [InlineData("?fromUtc=not-a-date")]
    [InlineData("?toUtc=not-a-date")]
    public async Task Stats_InvalidRange_Returns400(string query)
    {
        await using var server = await StatsServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/stats" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Stats_ToBeforeFrom_Returns400()
    {
        await using var server = await StatsServer.StartAsync();

        using var response = await server.Client.GetAsync(
            "/quartz/api/stats?fromUtc=2026-06-10T00:00:00Z&toUtc=2026-06-01T00:00:00Z");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StatsForJobs_ReturnsAggregatePerRequestedJob()
    {
        await using var server = await StatsServer.StartAsync();
        var now = DateTimeOffset.UtcNow;

        await SeedAsync(
            server,
            CreateRecord("one", "reports", JobExecutionStatus.Succeeded, now.AddMinutes(-5)),
            CreateRecord("one", "reports", JobExecutionStatus.Failed, now.AddMinutes(-4)),
            CreateRecord("two", "maintenance", JobExecutionStatus.Succeeded, now.AddMinutes(-3)));

        using var response = await server.Client.GetAsync(
            "/quartz/api/stats/jobs?range=24h&jobs=reports.one,maintenance.two");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.True(root.GetProperty("supported").GetBoolean());

        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);

        var one = items.Single(item => item.GetProperty("job").GetString() == "reports.one");
        Assert.Equal(2, one.GetProperty("total").GetInt32());
        Assert.Equal(1, one.GetProperty("failed").GetInt32());

        var two = items.Single(item => item.GetProperty("job").GetString() == "maintenance.two");
        Assert.Equal(1, two.GetProperty("total").GetInt32());
        Assert.Equal(1.0, two.GetProperty("successRate").GetDouble());
    }

    [Fact]
    public async Task StatsForJobs_WithoutJobsParameter_Returns400()
    {
        await using var server = await StatsServer.StartAsync();

        using var response = await server.Client.GetAsync("/quartz/api/stats/jobs");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StatsForJobs_UnsupportedStore_ReportsUnsupported()
    {
        await using var server = await StatsServer.StartAsync(
            services: collection => collection.AddSingleton<IJobExecutionStore, PlainStore>());

        using var response = await server.Client.GetAsync("/quartz/api/stats/jobs?jobs=reports.one");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.False(json.RootElement.GetProperty("supported").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("items").GetArrayLength());
    }
}
