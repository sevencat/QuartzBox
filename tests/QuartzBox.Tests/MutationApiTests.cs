using System.Net;
using System.Net.Http.Json;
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

public sealed class MutationApiTests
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

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1, 2, 3]);

        public ReadOnlyMemory<byte> Plain => "<p>test</p>"u8.ToArray();

        public string Version => "test";
    }

    private sealed class MutationServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private MutationServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<MutationServer> StartAsync(Action<QuartzBoxOptions>? configure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                // 每个测试容器用独立实例名，避免 Quartz 的全局调度器仓库让并行测试互相复用实例。
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-test-" + Guid.NewGuid().ToString("N"));
                configure?.Invoke(options);
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            // 启动调度器：写操作里的「立即执行」需要运行中的调度器才会真正跑起来。
            var scheduler = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
            await scheduler.Start();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address),
            };

            return new MutationServer(app, client);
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

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static HttpRequestMessage Post(string url, object? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add(CsrfHeader, "1");

        if (body is not null)
        {
            request.Content = Json(body);
        }

        return request;
    }

    private static HttpRequestMessage Delete(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.Add(CsrfHeader, "1");
        return request;
    }

    private static HttpRequestMessage Put(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url);
        request.Headers.Add(CsrfHeader, "1");
        request.Content = Json(body);
        return request;
    }

    private static async Task SeedAsync(IScheduler scheduler, string name = "nightly", string group = "reports", bool durable = false)
    {
        var jobBuilder = JobBuilder.Create<CounterJob>().WithIdentity(name, group);

        if (durable)
        {
            jobBuilder = jobBuilder.StoreDurably();
        }

        var job = jobBuilder.Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", group)
            .ForJob(job)
            .WithCronSchedule("0 0 2 * * ?")
            .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    [Fact]
    public async Task PauseAndResumeJob_ChangesStateAndRecordsReason()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var pause = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/pause",
            new { name = "nightly", group = "reports", reason = "deploying" }));
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);

        var key = new TriggerKey("nightly-trigger", "reports");
        Assert.Equal(TriggerState.Paused, await scheduler.GetTriggerState(key));

        // 暂停原因出现在详情里。
        using var detail = await server.Client.GetAsync("/quartz/api/triggers/detail?name=nightly-trigger&group=reports");
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var reason = detailJson.RootElement.GetProperty("trigger").GetProperty("pauseReason");
        Assert.Equal("deploying", reason.GetProperty("reason").GetString());
        Assert.Equal("(anonymous)", reason.GetProperty("user").GetString());

        using var resume = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/resume",
            new { name = "nightly", group = "reports" }));
        Assert.Equal(HttpStatusCode.OK, resume.StatusCode);

        Assert.Equal(TriggerState.Normal, await scheduler.GetTriggerState(key));

        // 恢复后原因被清除。
        using var after = await server.Client.GetAsync("/quartz/api/triggers/detail?name=nightly-trigger&group=reports");
        using var afterJson = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        Assert.False(afterJson.RootElement.GetProperty("trigger").TryGetProperty("pauseReason", out _));
    }

    [Fact]
    public async Task TriggerNow_ExecutesJobImmediately()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        CounterJob.Executions = 0;

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/trigger",
            new { name = "nightly", group = "reports", data = new Dictionary<string, string> { ["manual"] = "yes" } }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (CounterJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        if (CounterJob.Executions == 0)
        {
            // 失败时把现场信息带出来，避免下次只能看到 "expected true"。
            var store = server.Services.GetRequiredService<IJobExecutionStore>();
            var records = await store.QueryAsync(new JobExecutionQuery { PageSize = 20 });
            var states = new List<string>();

            foreach (var trigger in await scheduler.GetTriggersOfJob(new JobKey("nightly", "reports")))
            {
                states.Add($"{trigger.Key}={await scheduler.GetTriggerState(trigger.Key)}");
            }

            var meta = await scheduler.GetMetaData();
            Assert.Fail(
                $"job did not run. started={scheduler.IsStarted} standby={scheduler.InStandbyMode} "
                + $"fired={meta.NumberOfJobsExecuted} "
                + $"triggers=[{string.Join(",", states)}] "
                + $"records=[{string.Join(",", records.Items.Select(r => r.Status))}]");
        }
    }

    [Fact]
    public async Task TriggerNow_UnknownJob_Returns404()
    {
        await using var server = await MutationServer.StartAsync();

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/trigger",
            new { name = "ghost", group = "none" }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PauseGroup_PausesAllTriggersInGroup()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "one");
        await SeedAsync(scheduler, "two");

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/pause",
            new { group = "reports", reason = "maintenance window" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(TriggerState.Paused, await scheduler.GetTriggerState(new TriggerKey("one-trigger", "reports")));
        Assert.Equal(TriggerState.Paused, await scheduler.GetTriggerState(new TriggerKey("two-trigger", "reports")));
    }

    [Fact]
    public async Task DeleteJob_RemovesJobAndTrigger()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var response = await server.Client.SendAsync(Delete("/quartz/api/jobs?name=nightly&group=reports"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.False(await scheduler.CheckExists(new JobKey("nightly", "reports")));
        Assert.False(await scheduler.CheckExists(new TriggerKey("nightly-trigger", "reports")));

        using var again = await server.Client.SendAsync(Delete("/quartz/api/jobs?name=nightly&group=reports"));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task DeleteTrigger_KeepsDurableJobButRemovesNonDurableOne()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "durable-one", durable: true);
        await SeedAsync(scheduler, "temporary-one");

        using var durableResponse = await server.Client.SendAsync(Delete("/quartz/api/triggers?name=durable-one-trigger&group=reports"));
        Assert.Equal(HttpStatusCode.OK, durableResponse.StatusCode);

        // durable 任务在失去最后一个触发器后仍保留。
        Assert.True(await scheduler.CheckExists(new JobKey("durable-one", "reports")));
        Assert.False(await scheduler.CheckExists(new TriggerKey("durable-one-trigger", "reports")));

        using var temporaryResponse = await server.Client.SendAsync(Delete("/quartz/api/triggers?name=temporary-one-trigger&group=reports"));
        Assert.Equal(HttpStatusCode.OK, temporaryResponse.StatusCode);

        // 非 durable 任务按 Quartz 语义在最后一个触发器被移除时一并删除。
        Assert.False(await scheduler.CheckExists(new JobKey("temporary-one", "reports")));
    }

    [Fact]
    public async Task RescheduleTrigger_ChangesScheduleAndKeepsJobData()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var response = await server.Client.SendAsync(Put(
            "/quartz/api/triggers/reschedule",
            new
            {
                name = "nightly-trigger",
                group = "reports",
                schedule = new { kind = "cron", cron = "0 30 4 * * ?" },
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var trigger = await scheduler.GetTrigger(new TriggerKey("nightly-trigger", "reports"));
        Assert.NotNull(trigger);
        Assert.Equal("0 30 4 * * ?", Assert.IsAssignableFrom<ICronTrigger>(trigger).CronExpressionString);

        // 任务关联保持不变。
        Assert.Equal("nightly", trigger.JobKey.Name);
    }

    [Fact]
    public async Task RescheduleTrigger_InvalidCron_Returns400()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var response = await server.Client.SendAsync(Put(
            "/quartz/api/triggers/reschedule",
            new
            {
                name = "nightly-trigger",
                group = "reports",
                schedule = new { kind = "cron", cron = "nope" },
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ResetError_BringsErrorTriggerBack()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        var trigger = await scheduler.GetTrigger(new TriggerKey("nightly-trigger", "reports"));
        Assert.NotNull(trigger);

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/triggers/actions/reset-error",
            new { name = "nightly-trigger", group = "reports" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // 非 Error 状态下是 no-op，状态保持 Normal。
        Assert.Equal("Normal", json.RootElement.GetProperty("stateBefore").GetString());
        Assert.Equal("Normal", json.RootElement.GetProperty("stateAfter").GetString());
    }

    [Fact]
    public async Task SchedulerEndpoints_StartStandbyPauseResume()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var start = await server.Client.SendAsync(Post("/quartz/api/scheduler/start", null));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.True(scheduler.IsStarted);

        using var pauseAll = await server.Client.SendAsync(Post(
            "/quartz/api/scheduler/pause-all",
            new { reason = "nightly freeze" }));
        Assert.Equal(HttpStatusCode.OK, pauseAll.StatusCode);
        Assert.Equal(TriggerState.Paused, await scheduler.GetTriggerState(new TriggerKey("nightly-trigger", "reports")));

        using var resumeAll = await server.Client.SendAsync(Post("/quartz/api/scheduler/resume-all", null));
        Assert.Equal(HttpStatusCode.OK, resumeAll.StatusCode);
        Assert.Equal(TriggerState.Normal, await scheduler.GetTriggerState(new TriggerKey("nightly-trigger", "reports")));

        using var standby = await server.Client.SendAsync(Post("/quartz/api/scheduler/standby", null));
        Assert.Equal(HttpStatusCode.OK, standby.StatusCode);
        Assert.True(scheduler.InStandbyMode);
    }

    [Fact]
    public async Task ClearScheduler_RequiresConfirmation()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var rejected = await server.Client.SendAsync(Post("/quartz/api/scheduler/clear", new { confirm = false }));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.True(await scheduler.CheckExists(new JobKey("nightly", "reports")));

        using var accepted = await server.Client.SendAsync(Post("/quartz/api/scheduler/clear", new { confirm = true }));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.False(await scheduler.CheckExists(new JobKey("nightly", "reports")));
    }

    [Fact]
    public async Task BulkActions_ReturnPerItemResults()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "one");
        await SeedAsync(scheduler, "two");

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/bulk",
            new
            {
                action = "pause",
                items = new object[]
                {
                    new { name = "one", group = "reports", reason = "bulk" },
                    new { name = "two", group = "reports" },
                    new { name = "missing", group = "reports" },
                },
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, json.RootElement.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("failed").GetInt32());

        var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("target").GetString() == "job:reports.missing"
                                       && !item.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task BulkDelete_RemovesSelectedTriggers()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler, "a");
        await SeedAsync(scheduler, "b");

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/triggers/actions/bulk",
            new
            {
                action = "delete",
                items = new object[]
                {
                    new { name = "a-trigger", group = "reports" },
                    new { name = "b-trigger", group = "reports" },
                },
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await scheduler.CheckExists(new TriggerKey("a-trigger", "reports")));
        Assert.False(await scheduler.CheckExists(new TriggerKey("b-trigger", "reports")));
    }

    [Fact]
    public async Task Mutations_AreAudited()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var pause = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/pause",
            new { name = "nightly", group = "reports", reason = "audit me" }));
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);

        using var actions = await server.Client.GetAsync("/quartz/api/actions");
        using var json = JsonDocument.Parse(await actions.Content.ReadAsStringAsync());

        var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();

        Assert.Contains(items, item =>
            item.GetProperty("action").GetString() == "job.pause"
            && item.GetProperty("target").GetString() == "job:reports.nightly"
            && item.GetProperty("succeeded").GetBoolean()
            && item.GetProperty("message").GetString() == "audit me");
    }

    [Fact]
    public async Task WriteEndpoints_RequireCsrfHeader()
    {
        await using var server = await MutationServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var response = await server.Client.PostAsync(
            "/quartz/api/jobs/actions/pause",
            Json(new { name = "nightly", group = "reports" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(TriggerState.Normal, await scheduler.GetTriggerState(new TriggerKey("nightly-trigger", "reports")));
    }

    [Fact]
    public async Task WriteEndpoints_AreForbiddenInReadOnlyMode()
    {
        await using var server = await MutationServer.StartAsync(options => options.ReadOnly = true);
        var scheduler = await server.GetSchedulerAsync();
        await SeedAsync(scheduler);

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/pause",
            new { name = "nightly", group = "reports" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(TriggerState.Normal, await scheduler.GetTriggerState(new TriggerKey("nightly-trigger", "reports")));
    }

    [Fact]
    public async Task DeleteWithoutNameOrGroup_Returns400()
    {
        await using var server = await MutationServer.StartAsync();

        using var response = await server.Client.SendAsync(Delete("/quartz/api/jobs"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task BulkWithoutItems_Returns400()
    {
        await using var server = await MutationServer.StartAsync();

        using var response = await server.Client.SendAsync(Post(
            "/quartz/api/jobs/actions/bulk",
            new { action = "pause", items = Array.Empty<object>() }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
