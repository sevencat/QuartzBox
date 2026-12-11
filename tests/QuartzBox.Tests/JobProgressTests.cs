using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;

using Xunit;

namespace QuartzBox.Tests;

/// <summary>
/// 任务进度：上报、快照存储、结束清理，以及「运行中」与执行详情两个端点的输出。
/// </summary>
public sealed class JobProgressTests
{
    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    /// <summary>
    /// 上报一次进度后停住，等测试放行。用来在「运行中」状态观察进度。
    /// </summary>
    private sealed class GatedProgressJob : IJob
    {
        private static TaskCompletionSource started = NewSignal();
        private static TaskCompletionSource release = NewSignal();

        private readonly IJobProgress progress;

        public GatedProgressJob(IJobProgress progress) => this.progress = progress;

        public static Task Started => started.Task;

        public static void Reset()
        {
            started = NewSignal();
            release = NewSignal();
        }

        public static void AllowFinish() => release.TrySetResult();

        public async Task Execute(IJobExecutionContext context)
        {
            await progress.ReportAsync(context, 42.5, "half way");
            started.TrySetResult();

            // 超时兜底：测试失败没放行时也不要把任务永久挂住。
            await Task.WhenAny(release.Task, Task.Delay(TimeSpan.FromSeconds(20), context.CancellationToken));
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProgressServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private ProgressServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => app.Services;

        public static async Task<ProgressServer> StartAsync(Action<QuartzBoxOptions>? configure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();

            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.HistoryFlushInterval = TimeSpan.FromMilliseconds(30);
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-progress-" + Guid.NewGuid().ToString("N"));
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

            return new ProgressServer(app, new HttpClient { BaseAddress = new Uri(address) });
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
        var job = JobBuilder.Create(jobType).WithIdentity(name, "progress").Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity(name + "-trigger", "progress")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    /// <summary>等任务真的开始执行（已经上报过进度）。</summary>
    private static async Task WaitForJobStartedAsync()
    {
        var finished = await Task.WhenAny(GatedProgressJob.Started, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(GatedProgressJob.Started, finished);
    }

    /// <summary>轮询「运行中」端点，直到出现指定任务。</summary>
    private static async Task<JsonElement> WaitForRunningItemAsync(HttpClient client, string jobName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync("/quartz/api/running");
            var body = await response.Content.ReadAsStringAsync();

            Assert.True(response.IsSuccessStatusCode, body);

            using var json = JsonDocument.Parse(body);

            foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
            {
                if (item.GetProperty("jobName").GetString() == jobName)
                {
                    // JsonDocument 会随 using 一起释放，复制一份出去。
                    return item.Clone();
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"任务 {jobName} 没有出现在运行中列表里。");
    }

    [Fact]
    public async Task RunningEndpoint_ExposesReportedProgress()
    {
        GatedProgressJob.Reset();
        await using var server = await ProgressServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(GatedProgressJob), "gated-running");

        try
        {
            await WaitForJobStartedAsync();

            var item = await WaitForRunningItemAsync(server.Client, "gated-running");

            var progress = item.GetProperty("progress");
            Assert.Equal(JsonValueKind.Object, progress.ValueKind);
            Assert.Equal(42.5, progress.GetProperty("percent").GetDouble(), 3);
            Assert.Equal("half way", progress.GetProperty("message").GetString());
        }
        finally
        {
            GatedProgressJob.AllowFinish();
        }
    }

    [Fact]
    public async Task ExecutionDetail_ExposesProgressWhileRunning()
    {
        GatedProgressJob.Reset();
        await using var server = await ProgressServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(GatedProgressJob), "gated-detail");

        try
        {
            await WaitForJobStartedAsync();

            var item = await WaitForRunningItemAsync(server.Client, "gated-detail");
            var id = item.GetProperty("fireInstanceId").GetString();

            Assert.False(string.IsNullOrEmpty(id));

            // 执行记录走写队列，可能比进度晚一点落库，这里等它出现。
            var deadline = DateTime.UtcNow.AddSeconds(15);

            while (DateTime.UtcNow < deadline)
            {
                using var response = await server.Client.GetAsync($"/quartz/api/executions/{id}");

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var progress = json.RootElement.GetProperty("progress");

                    if (progress.ValueKind == JsonValueKind.Object)
                    {
                        Assert.Equal(42.5, progress.GetProperty("percent").GetDouble(), 3);
                        return;
                    }
                }

                await Task.Delay(50);
            }

            Assert.Fail("详情端点始终没有带出进度。");
        }
        finally
        {
            GatedProgressJob.AllowFinish();
        }
    }

    [Fact]
    public async Task Progress_IsRemovedAfterExecution()
    {
        GatedProgressJob.Reset();
        await using var server = await ProgressServer.StartAsync();
        var scheduler = await server.GetSchedulerAsync();

        await ScheduleOnceAsync(scheduler, typeof(GatedProgressJob), "gated-cleanup");

        await WaitForJobStartedAsync();

        var item = await WaitForRunningItemAsync(server.Client, "gated-cleanup");
        var id = item.GetProperty("fireInstanceId").GetString()!;

        var store = server.Services.GetRequiredService<IJobProgressStore>();
        Assert.NotNull(store.Read(id));

        GatedProgressJob.AllowFinish();

        // 执行结束后由作业工厂清理；容量上限之外不留快照。
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline && store.Read(id) is not null)
        {
            await Task.Delay(50);
        }

        Assert.Null(store.Read(id));
    }

    [Fact]
    public void InMemoryStore_KeepsLatestSnapshotPerFiring()
    {
        var store = new InMemoryJobProgressStore(capacity: 10);
        var now = DateTimeOffset.UtcNow;

        store.Write(new JobProgressSnapshot("f1", 10, "start", now));
        store.Write(new JobProgressSnapshot("f1", 90, "almost", now.AddSeconds(1)));

        var snapshot = store.Read("f1");

        Assert.NotNull(snapshot);
        Assert.Equal(90, snapshot.Percent);
        Assert.Equal("almost", snapshot.Message);
        Assert.Equal(1, store.Count);
        Assert.Equal(2, store.Updated);
    }

    [Fact]
    public void InMemoryStore_EvictsLeastRecentlyUpdated()
    {
        var store = new InMemoryJobProgressStore(capacity: 2);
        var now = DateTimeOffset.UtcNow;

        store.Write(new JobProgressSnapshot("a", 10, null, now));
        store.Write(new JobProgressSnapshot("b", 20, null, now));

        // 再更新 a：a 变成最近使用的，b 才是最旧的。
        store.Write(new JobProgressSnapshot("a", 30, null, now.AddSeconds(1)));
        store.Write(new JobProgressSnapshot("c", 40, null, now.AddSeconds(2)));

        Assert.Equal(2, store.Count);
        Assert.NotNull(store.Read("a"));
        Assert.Null(store.Read("b"));
        Assert.NotNull(store.Read("c"));
        Assert.Equal(1, store.Evicted);
    }

    [Fact]
    public void InMemoryStore_RemoveDropsSnapshot()
    {
        var store = new InMemoryJobProgressStore();
        store.Write(new JobProgressSnapshot("f1", 50, null, DateTimeOffset.UtcNow));

        store.Remove("f1");

        Assert.Null(store.Read("f1"));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void InMemoryStore_ReadManySkipsUnknownIds()
    {
        var store = new InMemoryJobProgressStore();
        store.Write(new JobProgressSnapshot("a", 10, null, DateTimeOffset.UtcNow));
        store.Write(new JobProgressSnapshot("b", 20, null, DateTimeOffset.UtcNow));

        var found = store.ReadMany(["a", "b", "missing", ""]);

        Assert.Equal(2, found.Count);
        Assert.True(found.ContainsKey("a"));
        Assert.False(found.ContainsKey("missing"));
    }

    [Fact]
    public void InMemoryStore_RejectsEmptyFiringId()
    {
        var store = new InMemoryJobProgressStore();

        store.Write(new JobProgressSnapshot(string.Empty, 10, null, DateTimeOffset.UtcNow));

        Assert.Equal(0, store.Count);
        Assert.Equal(0, store.Updated);
    }

    [Fact]
    public void Normalize_ClampsToPercentageRange()
    {
        Assert.Equal(0, JobProgressReporter.Normalize(double.NaN));
        Assert.Equal(0, JobProgressReporter.Normalize(-5));
        Assert.Equal(0, JobProgressReporter.Normalize(double.NegativeInfinity));
        Assert.Equal(50, JobProgressReporter.Normalize(50));
        Assert.Equal(100, JobProgressReporter.Normalize(150));
        Assert.Equal(100, JobProgressReporter.Normalize(double.PositiveInfinity));
    }

    [Fact]
    public void Truncate_LimitsLongMessages()
    {
        var message = new string('x', JobProgressReporter.MaxMessageLength + 50);
        var truncated = JobProgressReporter.Truncate(message);

        Assert.NotNull(truncated);
        Assert.Equal(JobProgressReporter.MaxMessageLength + 1, truncated!.Length);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);

        Assert.Null(JobProgressReporter.Truncate(null));
        Assert.Equal("ok", JobProgressReporter.Truncate("ok"));
    }
}
