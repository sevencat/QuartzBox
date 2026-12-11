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

/// <summary>
/// 实时日志：扇出中心的语义，以及 SSE 端点的端到端行为（推送 + 断开释放）。
/// </summary>
public sealed class JobLogStreamTests
{
    private static JobLogEntry Entry(string firing, string message, LogLevel level = LogLevel.Information) =>
        new(DateTimeOffset.UtcNow, firing, "job", "g", level, "Job", message);

    [Fact]
    public void Write_DeliversToEverySubscriberOfThatFiringOnly()
    {
        var hub = new JobLogStreamHub();

        using var first = hub.Subscribe("f1");
        using var second = hub.Subscribe("f1");
        using var other = hub.Subscribe("f2");

        hub.Write(Entry("f1", "hello"));

        Assert.True(first.Reader.TryRead(out var a));
        Assert.Equal("hello", a.Message);
        Assert.True(second.Reader.TryRead(out _));

        // 别的 firing 的订阅者不该收到。
        Assert.False(other.Reader.TryRead(out _));
    }

    [Fact]
    public void Dispose_RemovesSubscriberAndStopsDelivery()
    {
        var hub = new JobLogStreamHub();
        var subscriber = hub.Subscribe("f1");

        Assert.Equal(1, hub.SubscriberCount);

        subscriber.Dispose();

        Assert.Equal(0, hub.SubscriberCount);

        // 写入不再有任何接收方，也不该抛。
        hub.Write(Entry("f1", "after"));

        Assert.False(subscriber.Reader.TryRead(out _));
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var hub = new JobLogStreamHub();
        var subscriber = hub.Subscribe("f1");

        subscriber.Dispose();
        subscriber.Dispose();

        Assert.Equal(0, hub.SubscriberCount);
    }

    [Fact]
    public void Write_WithoutSubscribers_DoesNotThrow()
    {
        var hub = new JobLogStreamHub();

        hub.Write(Entry("nobody", "hello"));

        Assert.Equal(0, hub.SubscriberCount);
    }

    [Fact]
    public void Write_IgnoresEntriesWithoutFiring()
    {
        var hub = new JobLogStreamHub();
        using var subscriber = hub.Subscribe("f1");

        hub.Write(new JobLogEntry(DateTimeOffset.UtcNow, null, "job", "g", LogLevel.Information, "Job", "no firing"));

        // 无归属的日志不知道往哪送，直接丢弃（也不会命中任何订阅）。
        Assert.False(subscriber.Reader.TryRead(out _));
    }

    [Fact]
    public void Subscribe_EnforcesPerFiringLimit()
    {
        var hub = new JobLogStreamHub();
        var subscribers = new List<JobLogStreamHub.Subscriber>();

        try
        {
            for (var i = 0; i < JobLogStreamHub.MaxSubscribersPerFiring; i++)
            {
                subscribers.Add(hub.Subscribe("f1"));
            }

            Assert.Throws<InvalidOperationException>(() => hub.Subscribe("f1"));

            // 别的 firing 不受影响。
            using var other = hub.Subscribe("f2");
            Assert.Equal(JobLogStreamHub.MaxSubscribersPerFiring + 1, hub.SubscriberCount);
        }
        finally
        {
            foreach (var subscriber in subscribers)
            {
                subscriber.Dispose();
            }
        }
    }

    [Fact]
    public void Write_DropsOldestWhenSubscriberFallsBehind()
    {
        var hub = new JobLogStreamHub();
        using var subscriber = hub.Subscribe("f1");

        // 容量是 512；写 600 条，前面的会被丢掉，但绝不能阻塞或抛。
        for (var i = 0; i < 600; i++)
        {
            hub.Write(Entry("f1", $"m{i}"));
        }

        Assert.True(hub.Dropped > 0);

        // 读出来的是较新的那一批（最后一条一定在）。
        var last = string.Empty;

        while (subscriber.Reader.TryRead(out var entry))
        {
            last = entry.Message;
        }

        Assert.Equal("m599", last);
    }

    /// <summary>持续产生日志的任务，用来喂 SSE。默认打 20 条、每条间隔 150ms（约 3 秒）。</summary>
    private sealed class StreamingJob : IJob
    {
        private readonly IJobLogger log;

        public StreamingJob(IJobLogger log) => this.log = log;

        public async Task Execute(IJobExecutionContext context)
        {
            for (var i = 0; i < 20; i++)
            {
                await log.InfoAsync(context, $"stream line {i}");
                await Task.Delay(150, context.CancellationToken);
            }
        }
    }

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    private sealed class StreamServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private StreamServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<StreamServer> StartAsync(bool enableLogs = true)
        {
            var builder = WebApplication.CreateSlimBuilder();

            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.EnableJobLogs = enableLogs;
                options.LogFlushInterval = TimeSpan.FromMilliseconds(30);
                options.HistoryFlushInterval = TimeSpan.FromMilliseconds(30);
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-stream-" + Guid.NewGuid().ToString("N"));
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

            return new StreamServer(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private static async Task ScheduleOnceAsync(IScheduler scheduler, Type jobType, string name)
    {
        var job = JobBuilder.Create(jobType).WithIdentity(name, "stream").Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", "stream")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    private static async Task<string> WaitForRunningIdAsync(HttpClient client, string jobName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync("/quartz/api/running");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
            {
                if (item.GetProperty("jobName").GetString() == jobName)
                {
                    return item.GetProperty("fireInstanceId").GetString()!;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"任务 {jobName} 没有出现在运行中列表里。");
    }

    [Fact]
    public async Task StreamEndpoint_PushesLiveLogsThenReleasesOnDisconnect()
    {
        await using var server = await StreamServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(StreamingJob), "live");

        var handler = server.Services.GetRequiredService<JobLogStreamHub>();
        var id = await WaitForRunningIdAsync(server.Client, "live");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/quartz/api/executions/{id}/stream");

        using var response = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        // 连上之后应当立刻有一条订阅（补发历史 + 后续实时）。
        Assert.True(await WaitUntilAsync(() => handler.SubscriberCount > 0), "服务端没有登记订阅");

        var messages = new List<string>();

        await using (var stream = await response.Content.ReadAsStreamAsync())
        using (var reader = new StreamReader(stream))
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);

            while (DateTime.UtcNow < deadline && messages.Count < 3)
            {
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));

                if (line is null)
                {
                    break;
                }

                if (!line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    continue;
                }

                // 只有日志事件带 message；ready 事件的 data 是 {}。
                using var payload = JsonDocument.Parse(line["data: ".Length..]);

                if (payload.RootElement.TryGetProperty("message", out var message))
                {
                    messages.Add(message.GetString()!);
                }
            }
        }

        Assert.True(messages.Count >= 3, $"只收到 {messages.Count} 条实时日志");
        Assert.Contains(messages, static m => m.StartsWith("stream line", StringComparison.Ordinal));

        // 关闭连接 → 服务端的订阅必须在合理时间内消失，否则就是泄漏。
        Assert.True(await WaitUntilAsync(() => handler.SubscriberCount == 0), "断开连接后订阅没有释放");
    }

    [Fact]
    public async Task StreamEndpoint_ReturnsNotFoundWhenLogsAreDisabled()
    {
        await using var server = await StreamServer.StartAsync(enableLogs: false);

        // 采集没开：没有实时源，明确告诉客户端，别让它挂着一个永远没事件的连接。
        using var response = await server.Client.GetAsync("/quartz/api/executions/x/stream");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task StreamEndpoint_AcceptsUnknownFiringId()
    {
        await using var server = await StreamServer.StartAsync();

        // 未知 firing 也允许订阅：任务可能刚启动、执行记录还没落库。
        // 没有日志时只会收到心跳，不会报错。
        using var request = new HttpRequestMessage(HttpMethod.Get, "/quartz/api/executions/not-a-real-firing/stream");
        using var response = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }
}
