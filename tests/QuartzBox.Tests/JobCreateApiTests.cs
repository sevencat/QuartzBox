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

public sealed class JobCreateApiTests
{
    private const string CsrfHeader = QuartzBoxApiConventions.RequestHeader;

    private sealed class CounterJob : IJob
    {
        public static int Executions;

        public Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref Executions);
            return Task.CompletedTask;
        }
    }

    [QuartzBoxJob(Name = "汇总报告", Group = "reports")]
    [QuartzBoxJobParameter("region", QuartzBoxParameterType.String, Required = true)]
    [QuartzBoxJobParameter("days", QuartzBoxParameterType.Int, DefaultValue = "1")]
    [QuartzBoxJobParameter("dryRun", QuartzBoxParameterType.Bool)]
    private sealed class ReportJob : IJob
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

    private sealed class CreateServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private CreateServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<CreateServer> StartAsync(Action<QuartzBoxOptions>? configure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-create-" + Guid.NewGuid().ToString("N"));
                options.JobCatalog.Register<ReportJob>();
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

            return new CreateServer(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private static HttpRequestMessage Put(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(CsrfHeader, "1");
        return request;
    }

    private static string ReportType => typeof(ReportJob).FullName!;

    [Fact]
    public async Task Create_WithCronSchedule_AddsJobAndTrigger()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "nightly",
            data = new { region = "eu", days = "3", dryRun = "true" },
            schedule = new { kind = "cron", cron = "0 0 2 * * ?" },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var scheduler = await server.GetSchedulerAsync();
        var detail = await scheduler.GetJobDetail(new JobKey("nightly", "reports"));

        Assert.NotNull(detail);
        Assert.Equal("eu", detail.JobDataMap.GetString("region"));
        Assert.Equal(3, detail.JobDataMap.GetInt("days"));
        Assert.True(detail.JobDataMap.GetBoolean("dryRun"));
        Assert.False(detail.Durable);

        var triggers = await scheduler.GetTriggersOfJob(detail.Key);
        var trigger = Assert.Single(triggers);
        Assert.Equal("nightly-trigger", trigger.Key.Name);
        Assert.Equal("0 0 2 * * ?", Assert.IsAssignableFrom<ICronTrigger>(trigger).CronExpressionString);
    }

    [Fact]
    public async Task Create_WithoutSchedule_IsDurable()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "manual-only",
            data = new { region = "us" },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var detail = await (await server.GetSchedulerAsync()).GetJobDetail(new JobKey("manual-only", "reports"));

        Assert.NotNull(detail);
        Assert.True(detail.Durable);
        Assert.Empty(await (await server.GetSchedulerAsync()).GetTriggersOfJob(detail.Key));
    }

    [Fact]
    public async Task Create_AppliesDefaultParameterValues()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "defaults",
            data = new { region = "eu" },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var detail = await (await server.GetSchedulerAsync()).GetJobDetail(new JobKey("defaults", "reports"));
        Assert.NotNull(detail);

        // days 有默认值 "1"，未提供时按默认值写入；dryRun 未提供且无默认值则不写入。
        Assert.Equal(1, detail.JobDataMap.GetInt("days"));
        Assert.False(detail.JobDataMap.ContainsKey("dryRun"));
    }

    [Fact]
    public async Task Create_UnknownType_Returns400()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = "Not.Registered.Job",
            name = "x",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_MissingRequiredParameter_Returns400()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "missing",
        }));

        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("region", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_InvalidCron_Returns400()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "bad-cron",
            data = new { region = "eu" },
            schedule = new { kind = "cron", cron = "nope" },
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_DuplicateKey_Returns409()
    {
        await using var server = await CreateServer.StartAsync();

        var payload = new
        {
            jobType = ReportType,
            name = "dup",
            data = new { region = "eu" },
        };

        using var first = await server.Client.SendAsync(Post("/quartz/api/jobs", payload));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var second = await server.Client.SendAsync(Post("/quartz/api/jobs", payload));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Replace_UpdatesDataAndKeepsTriggers()
    {
        await using var server = await CreateServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "replace-me",
            data = new { region = "eu", days = "1" },
            schedule = new { kind = "cron", cron = "0 0 2 * * ?" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var replaced = await server.Client.SendAsync(Put("/quartz/api/jobs", new
        {
            name = "replace-me",
            group = "reports",
            data = new { region = "us", days = "5" },
        }));

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);

        var scheduler = await server.GetSchedulerAsync();
        var detail = await scheduler.GetJobDetail(new JobKey("replace-me", "reports"));

        Assert.NotNull(detail);
        Assert.Equal("us", detail.JobDataMap.GetString("region"));
        Assert.Equal(5, detail.JobDataMap.GetInt("days"));

        // 触发器保持不变。
        var trigger = Assert.Single(await scheduler.GetTriggersOfJob(detail.Key));
        Assert.Equal("0 0 2 * * ?", Assert.IsAssignableFrom<ICronTrigger>(trigger).CronExpressionString);
    }

    [Fact]
    public async Task Replace_MissingJob_Returns404()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.SendAsync(Put("/quartz/api/jobs", new
        {
            name = "ghost",
            group = "reports",
            data = new { region = "eu" },
        }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Replace_InvalidData_Returns400()
    {
        await using var server = await CreateServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "validate",
            data = new { region = "eu" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var replaced = await server.Client.SendAsync(Put("/quartz/api/jobs", new
        {
            name = "validate",
            group = "reports",
            data = new { region = "eu", days = "not-a-number" },
        }));

        Assert.Equal(HttpStatusCode.BadRequest, replaced.StatusCode);
    }

    [Fact]
    public async Task Create_IsAudited()
    {
        await using var server = await CreateServer.StartAsync();

        using var created = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = ReportType,
            name = "audited",
            data = new { region = "eu" },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var actions = await server.Client.GetAsync("/quartz/api/actions?count=10");
        using var json = JsonDocument.Parse(await actions.Content.ReadAsStringAsync());

        Assert.Contains(
            json.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("action").GetString() == "job.create"
                    && item.GetProperty("target").GetString() == "job:reports.audited"
                    && item.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Create_RequiresCsrfHeader()
    {
        await using var server = await CreateServer.StartAsync();

        using var response = await server.Client.PostAsync(
            "/quartz/api/jobs",
            new StringContent(
                JsonSerializer.Serialize(new { jobType = ReportType, name = "no-csrf", data = new { region = "eu" } }),
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Create_CreatedJobActuallyRuns()
    {
        await using var server = await CreateServer.StartAsync(options =>
        {
            options.JobCatalog.Register<SimpleJob>();
        });

        CounterJob.Executions = 0;

        using var response = await server.Client.SendAsync(Post("/quartz/api/jobs", new
        {
            jobType = typeof(SimpleJob).FullName,
            name = "runs",
            group = "smoke",
            schedule = new { kind = "once", runAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O") },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (CounterJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(CounterJob.Executions > 0, "the job created through the API should have fired");
    }

    /// <summary>无参任务，用于验证「创建出来的任务真的会被执行」。</summary>
    private sealed class SimpleJob : IJob
    {
        public Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref CounterJob.Executions);
            return Task.CompletedTask;
        }
    }
}
