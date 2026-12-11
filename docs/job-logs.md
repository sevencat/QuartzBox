# 任务日志：怎么输出、怎么看、内部怎么跑

这份文档讲清三件事：任务代码怎么把日志打出来、在 Dashboard 的哪里能看到、以及从任务线程到浏览器之间那条链路上每一步都做了什么。

相关代码：

| 关注点 | 位置 |
|---|---|
| 对外 API | `src/QuartzBox/History/Logs/IJobLogger.cs`、`IJobLogStore.cs` |
| 采集 | `JobLogger.cs`、`JobLoggingProvider.cs`、`JobLoggingJobFactory.cs`、`JobLogScope.cs` |
| 判定与缓冲 | `JobLogRecorder.cs`、`JobLogWriter.cs`、`JobLogPersist.cs` |
| 落库与清理 | `JobLogFlushService.cs`、`InMemoryJobLogStore.cs` |
| 实时推送 | `IJobLogSink.cs`、`JobLogStreamHub.cs` |
| HTTP | `src/QuartzBox/Dashboard/Api/QuartzBoxExecutionEndpoints.cs` |
| 页面 | `web/src/pages/HistoryPage.vue` |

---

## 1. 两个入口，一句话区别

任务里有两个能打日志的东西，目的地不一样：

| 入口 | 写进 Dashboard | 写进宿主日志（控制台/文件/Seq） | 用途 |
|---|---|---|---|
| `IJobLogger` | **是**（默认入库） | 否 | 业务关键节点，希望事后能在界面上查到 |
| `ILogger<T>` | 默认**否**，`LogPersistence = All` 时是 | 是 | 常规日志；开了全局策略后才额外镜像一份到 Dashboard |

也就是说：**想让这行日志一定出现在 Dashboard，就用 `IJobLogger`**（或者宿主把 `LogPersistence` 设成 `All`）。用 `ILogger` 写的日志默认只进宿主自己的日志管道，Dashboard 里看不到——这是刻意的，因为一次执行可能打几十行框架噪音，全量落库会把历史表撑大。

如果业务程序集不该依赖 QuartzBox，见 [2.5 让业务层完全不引用 QuartzBox](#25-让业务层完全不引用-quartzbox)：业务层定义自己的接口，宿主写一个薄适配器接到 `IJobLogger` 上。

---

## 2. 在任务里输出

### 2.1 显式记录（推荐）

构造函数注入 `IJobLogger`，在 `Execute` 里带上 `context` 调用：

```csharp
public sealed class DemoJob : IJob
{
    private readonly IJobLogger log;

    public DemoJob(IJobLogger log) => this.log = log;

    public async Task Execute(IJobExecutionContext context)
    {
        await log.InfoAsync(context, "开始处理");
        await log.WarnAsync(context, "库存为 0，走补货分支");

        try
        {
            // ... 业务 ...
        }
        catch (Exception ex)
        {
            // 异常消息和堆栈一起记录，比只写一句摘要好排查
            await log.ErrorAsync(context, "处理失败", ex);
            throw;
        }

        await log.InfoAsync(context, "处理完成");
    }
}
```

可用的方法：`DebugAsync` / `InfoAsync` / `WarnAsync` / `ErrorAsync` / `ErrorAsync(..., Exception)` / `LogAsync(level, ...)`。

每条都可以携带第三个参数控制是否入库：

```csharp
// 只在实时视图里出现，不写历史（适合高频进度打点）
await log.DebugAsync(context, $"进度 {done}/{total}", JobLogPersist.Transient);

// 强制入库，忽略全局 LogPersistence 设置
await log.InfoAsync(context, "关键节点", JobLogPersist.Store);
```

`IJobLogger` 的所有方法都**不会抛异常**：`context` 或 `message` 为 null 时直接跳过，存储/队列出错也被吞掉。日志写失败了不该把任务搞挂。

### 2.2 沿用 `ILogger`（零改动）

已有代码不用改。只要那段日志是在任务执行期间打的（即 `JobLogScope.Current` 非 null），就会额外镜像一份：

```csharp
public sealed class LegacyJob : IJob
{
    private readonly ILogger<LegacyJob> logger;

    public LegacyJob(ILogger<LegacyJob> logger) => this.logger = logger;

    public Task Execute(IJobExecutionContext context)
    {
        logger.LogInformation("处理 {Count} 行", 120);   // 默认只进宿主日志
        return Task.CompletedTask;
    }
}
```

要让它也落库，宿主侧开全局开关：

```csharp
builder.Services.AddQuartzBox(options =>
{
    options.LogPersistence = JobLogPersistence.All;
});
```

开了之后这类日志的 `category` 是 `ILogger` 的类别名（如 `DemoJob`），界面上据此区分是业务打的还是依赖库打的。`JobLogPersist.Transient` 在旁路里同样有效（不会入库）。

> 关掉日志采集后 `IJobLogger` 不会被注册，任务构造函数注入它会解析失败。要么别关 `EnableJobLogs`，要么自己注册一个空实现。

### 2.3 示例项目里的写法

`samples/QuartzBox.Sample/DemoJob.cs` 同时演示了两个入口：

```csharp
await jobLog.InfoAsync(context, $"开始执行，重复 {repeat} 次，触发时间 {context.FireTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");

for (var i = 0; i < repeat; i++)
{
    logger.LogInformation("{Message} at {FireTime}", message, context.FireTimeUtc);  // 旁路
    await jobLog.InfoAsync(context, $"[{i + 1}/{repeat}] {message}");                  // 入库
    await jobLog.DebugAsync(context, $"进度 {((i + 1) * 100) / repeat}%", JobLogPersist.Transient);
}

await jobLog.WarnAsync(context, "这是一条演示用的警告日志");
await jobLog.InfoAsync(context, "执行完成");
```

### 2.4 不需要 context 的写法

上面每个方法都要传 `context`，这在任务体里很方便（`Execute` 本来就拿着它），但一旦日志调用往下沉到业务层就不合适了——业务层通常不引用 Quartz，根本不可能拿到 `IJobExecutionContext`。

所以每个方法都有一个**不接收 context 的重载**：

```csharp
await jobLog.InfoAsync("开始处理");
await jobLog.WarnAsync("这一行缺少必填列");
await jobLog.ErrorAsync("处理失败", exception);
```

归属信息（`FireInstanceId` / 任务名 / 分组）由 `JobLogScope` 自动推断——它在 `Execute` 之前就被作业工厂设好了（见 4.2）。因此**任务体调用的任何下游代码**，哪怕跨了几个类库，都能安全地这样写。

不在任务执行期间调用（例如 HTTP 请求里、定时器回调里）时没有 firing 可归属，**这些调用会静默跳过**：写不进任何执行记录，也不会抛异常。这是刻意的——把日志当纯副作用，比让它把业务代码搞挂更合理。

### 2.5 让业务层完全不引用 QuartzBox

业务程序集通常不该依赖调度器。做法是业务层定义自己的日志接口，宿主侧写一个很薄的适配器：

**业务层**（零包引用、零项目引用，连 `Microsoft.Extensions.Logging` 都不需要）：

```csharp
namespace MyApp.Business;

public interface IImportLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception exception);
}

public sealed class ImportHandler
{
    public async Task RunAsync(int rows, IImportLog log, Action<double, string>? onProgress, CancellationToken ct)
    {
        log.Info($"开始导入，共 {rows} 行");
        // ... 业务 ...
    }
}
```

**宿主层**（唯一同时认识两边的文件）：

```csharp
using QuartzBox;

internal sealed class JobLogImportLogAdapter : IImportLog
{
    private readonly IJobLogger logger;

    public JobLogImportLogAdapter(IJobLogger logger) => this.logger = logger;

    // IJobLogger 的实现是同步入队的（返回已完成的 Task），丢弃返回值不会丢日志。
    public void Info(string message) => _ = logger.InfoAsync(message);
    public void Warn(string message) => _ = logger.WarnAsync(message);
    public void Error(string message, Exception exception) => _ = logger.ErrorAsync(message, exception);
}
```

```csharp
builder.Services.AddSingleton<ImportHandler>();
builder.Services.AddSingleton<IImportLog, JobLogImportLogAdapter>();
```

**任务体**只负责把两边的调用接起来：

```csharp
public sealed class ImportJob : IJob
{
    private readonly ImportHandler handler;
    private readonly IImportLog log;
    private readonly IJobProgress progress;

    public ImportJob(ImportHandler handler, IImportLog log, IJobProgress progress)
    {
        this.handler = handler;
        this.log = log;
        this.progress = progress;
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var rows = context.MergedJobDataMap.GetInt("rows");

        try
        {
            await handler.RunAsync(
                rows,
                log,
                (percent, text) => _ = progress.ReportAsync(context, percent, text),
                context.CancellationToken);
        }
        catch (Exception exception)
        {
            log.Error("导入失败", exception);
            throw;
        }
    }
}
```

关键点：

- 适配器**不持有 `IJobExecutionContext`**，所以可以注册成单例，任何业务代码都能直接注入 `IImportLog`。
- 同一个思路可以套到进度上：业务层用 `Action<double, string> onProgress` 回调，任务体负责转成 `IJobProgress`。
- 业务层从此可以脱离调度单独测试——`ImportHandler` 只需要一个假的 `IImportLog`。

可运行的完整示例：`samples/QuartzBox.Sample.Business`（业务层）+ `samples/QuartzBox.Sample` 里的 `JobLogImportLogAdapter` / `ImportJob`。用 `dotnet list samples/QuartzBox.Sample.Business package` 可以看到它**没有任何包引用**。

> 注意：这种写法依赖「当前正在执行哪次 firing」的 AsyncLocal，所以**不要**在 `Task.Run` 起的不 `await` 的后台线程里调它——那条链路的执行上下文是创建时复制的，可能已经结束，日志会因为没有归属而被丢弃。需要这类并发时，把 `IJobLogger` 的 `context` 版本和一个显式的 context 一路传下去。

---

## 3. 在 Dashboard 里查看

### 3.1 路径

```
http://<host>/<PathBase>/#/history  →  列表里点某一行的「结果」  →  抽屉底部「任务日志」
```

默认 `PathBase` 是 `/quartz`，所以本地示例是 `http://127.0.0.1:5199/quartz/#/history`。

### 3.2 界面上有什么

抽屉顶部是这次执行的身份信息（`sample.demo`、成功/失败、开始时间）和 `FireInstanceId`、耗时；下面是「任务日志」区块：

```
任务日志                                    ⟳ 刷新
┌──────────────────────────────────────────────────┐
│ ⓘ  开始执行，重复 1 次，触发时间 2026-12-11 08:52:42 │
│    08:52 · Job                                    │
│ ⓘ  [1/1] DemoJob fired                            │
│    08:52 · Job                                    │
│ ⚠  这是一条演示用的警告日志                         │
│    08:52 · Job                                    │
│ ⓘ  执行完成                                        │
│    08:52 · Job                                    │
└──────────────────────────────────────────────────┘
```

- **图标与颜色按级别映射**：`Error`/`Critical` 红色叉、`Warning` 黄色三角、`Debug`/`Trace` 灰色问号、其余（含 `Information`）绿色 i。
- **第二行**是时间 + `category`。时间显示到**分钟**（`HH:mm`，按浏览器本地时区换算，后台一律存 UTC）；`IJobLogger` 写的是固定类别 `Job`，`ILogger` 旁路写的是原始类别名。
- **「刷新」按钮**只重取日志，不重取整条执行记录；打开抽屉时如果 `hasLogs` 为真会自动加载一次。
- 这次执行没有任何入库日志时，区块里显示「本次执行没有记录日志。」。
- 条数顶到前端请求上限（500）时，底部出现橙色提示「只显示最近的 500 条；更早的日志未加载。」——能看多少由 `GET .../logs?limit=500` 决定，想要更多直接调 API 把 `limit` 调大（上限 2000）。
- 区块只在详情返回 `hasLogs === true` 时渲染。所以「这次执行压根没日志」不会出现一个空区块；但如果是日志先写进去、执行记录还在、日志被保留期清掉了（`hasLogs` 已为 `false`），区块同样不会出现——这时候靠执行记录本身判断就够了。

### 3.3 直接查 HTTP API

日志是普通的 HTTP 端点，脚本/外部系统也能读：

```
GET /quartz/api/executions/{fireInstanceId}/logs?limit=500
```

- `FireInstanceId` 就是列表/详情里的 `id`（界面上的 `FireInstanceId` 字段）。
- `limit`：默认 200，上限 2000（`JobLogQuery.Normalize` 会夹紧到 `1..2000`）。
- 顺序：按时间正序，**最早的在前**；超出 `limit` 时取最近的 N 条。

响应：

```json
{
  "enabled": true,
  "items": [
    {
      "timestampUtc": "2026-12-11T00:52:42.6181841+00:00",
      "level": "Information",
      "category": "Job",
      "message": "开始执行，重复 1 次，触发时间 2026-12-11 08:52:42"
    }
  ],
  "count": 1,
  "limit": 500,
  "truncated": false
}
```

- `enabled=false` 表示日志存储没注册（`EnableJobLogs` 或 `EnableExecutionHistory` 被关），此时 `items` 永远是空数组；前端会显示「本次执行没有记录日志。」。
- `truncated=true` 是保守判断：取回的条数**正好等于** `limit` 时，很可能还有更早的没取回来。

详情端点 `GET /quartz/api/executions/{id}` 里额外带一个 `hasLogs` 布尔值。它是「探一条」算出来的（`ReadAsync(id, limit: 1)`），不会把全部日志拉出来，读失败时按 `false` 处理——日志是附加信息，不该影响详情本身。

---

## 4. 内部机制

### 4.1 全链路

```
任务体
  │  IJobLogger.InfoAsync(context, "…")        ILogger.LogInformation("…")
  │        │                                          │
  │        │                                   JobLoggingProvider（ILoggerProvider）
  │        │                                          │  读 JobLogScope.Current 判归属
  │        ▼                                          ▼
  └────────────► JobLogRecorder.Record(entry, persist, storeByDefault)
                        │
        ┌───────────────┼────────────────┐
        ▼               ▼                ▼
   IJobLogSink      ShouldStore?      （未注册，SSE 预留）
   （实时广播，         │
     当前未注册）       ▼ 是
                  JobLogWriter.TryWrite  →  有界 Channel（DropOldest）
                                                   │
                                     JobLogFlushService（后台，500ms 一次）
                                                   │
                                                   ▼
                                            IJobLogStore.AppendAsync
                                        （默认 InMemoryJobLogStore）
                                                   │
                                  GET /api/executions/{id}/logs
                                                   │
                                            HistoryPage.vue 抽屉
```

### 4.2 第一步：确定「这条日志属于哪次执行」

日志要挂在执行记录上，就必须知道当前是哪一次 firing。这里用的是 `AsyncLocal`：

```csharp
internal static class JobLogScope
{
    private static readonly AsyncLocal<Scope?> CurrentScope = new();
    internal static Scope? Current => CurrentScope.Value;   // 不在任务体内时为 null
}
```

用 `AsyncLocal` 而不是 `ThreadStatic`，因为 Quartz 在线程池线程上执行、`async` 方法在 `await` 之后可能换线程；`AsyncLocal` 随执行上下文流动，任务体、它 `await` 的异步方法都能读到，两个并发任务之间也不会串。

**关键点：作用域是在作业工厂里包出来的，不是在监听器里设的。**

```csharp
internal sealed class JobLoggingJobFactory : MicrosoftDependencyInjectionJobFactory
{
    protected override IJob InstantiateJob(TriggerFiredBundle bundle, IScheduler scheduler) =>
        new ScopedJob(base.InstantiateJob(bundle, scheduler));   // 外面套一层

    private sealed class ScopedJob : IJob, IJobWrapper
    {
        public async Task Execute(IJobExecutionContext context)
        {
            var scope = JobLogScope.Enter(context.FireInstanceId, context.JobDetail.Key.Name, context.JobDetail.Key.Group);
            try { await inner.Execute(context); }
            finally { JobLogScope.Exit(scope); }
        }
    }
}
```

把 `AsyncLocal` 放在 `IJobListener.JobToBeExecuted` 里是**不行**的：Quartz 用 `await NotifyJobListenersToBeExecuted(...)` 通知监听器，监听器内部设置的值属于它自己的执行上下文；监听器返回后，调用方在 `await` 之前捕获的上下文里继续，看不到那个值，任务体里读到的永远是 `null`。包住 `Execute` 是向下传递，方向才对。

`ScopedJob` 实现 `IJobWrapper.Target => 最内层真实作业`，所以 `context.JobInstance`、作业属性注入、释放逻辑看到的仍然是用户自己的作业类，不是这层壳；`DisposeAsync` 也会转交给内层。

替换 `IJobFactory` 有个前提：只有在宿主**没换过**自定义工厂时才替换（当前注册是 `MicrosoftDependencyInjectionJobFactory` 或压根没注册）。宿主已经注册了自己的工厂就不硬抢，代价是 `ILogger` 旁路拿不到归属、这些日志不进 Dashboard；`IJobLogger` 不受影响，因为它不走 `AsyncLocal`，`context` 是显式传进去的。

### 4.3 第二步：两条采集路径

**显式路径**——`JobLogger`：

```csharp
var entry = new JobLogEntry(
    DateTimeOffset.UtcNow,
    context.FireInstanceId,
    context.JobDetail.Key.Name,
    context.JobDetail.Key.Group,
    level,
    "Job",                              // 固定类别，界面上与 ILogger 区分
    JobLogCapture.Truncate(message));

recorder.Record(entry, persist, storeByDefault: true);   // 默认入库
```

**旁路**——`JobLoggingProvider` 注册成 `ILoggerProvider`，`LoggerFactory` 构造时会把它收进管道，于是任务里的每个 `ILogger` 调用都会经过 `JobLoggingBridge.Log`：

```csharp
var scope = JobLogScope.Current;
if (scope is null) return;          // 不在任务执行期间，交回宿主自己的日志管道

var entry = new JobLogEntry(..., scope.FireInstanceId, scope.JobName, scope.JobGroup,
                            logLevel, category, JobLogCapture.Truncate(message));
recorder.Record(entry, JobLogPersist.Default, storeByDefault);   // 入库与否看全局设置
```

这里的 `IsEnabled` **不按类别名前缀过滤**。曾经想跳过本库自身日志以规避递归，但那会误伤命名空间恰好以 `QuartzBox` 开头的业务作业（测试里就撞过）。现在日志链路本身不依赖 `ILogger`（见下），不会递归，不需要过滤。

异常会连同堆栈拼进消息（`$"{message}{NewLine}{exception}"`），然后统一截断。

### 4.4 第三步：判定要不要入库

唯一判定点在 `JobLogRecorder.ShouldStore`，两级策略——全局默认 + 单条覆盖：

| 单条设置 | 来源默认入库（`IJobLogger`） | 来源默认不入库（`ILogger` 旁路，`None`） |
|---|---|---|
| `Default` | 入库 | 不入库 |
| `Store` | 入库 | 入库 |
| `Transient` | 不入库 | 不入库 |

```csharp
internal static bool ShouldStore(JobLogPersist persist, bool storeByDefault) => persist switch
{
    JobLogPersist.Store => true,
    JobLogPersist.Transient => false,
    _ => storeByDefault,
};
```

**实时广播在入库判断之前**：不管最后存不存，都会先给 `IJobLogSink` 推一份（当前版本没注册实现，是给后续 SSE 预留的）。所以以后接实时视图时，`Transient` 的进度打点照样能实时看到。

### 4.5 第四步：入队，绝不阻塞任务

`JobLogWriter` 是一个**有界** `Channel`：

```csharp
channel = Channel.CreateBounded<JobLogEntry>(new BoundedChannelOptions(capacity)
{
    FullMode = BoundedChannelFullMode.DropOldest,   // 宁可丢最旧的，也不能阻塞任务
    SingleReader = true,
    SingleWriter = false,
});
```

- 容量 `LogBufferCapacity`，默认 4096。
- 队列满了由 Channel 丢最旧的，`TryWrite` 返回 false，`dropped` 计数 +1。
- 丢包数会在 `JobLogFlushService` 落库的间隙报到宿主日志：

```
Job log buffer dropped 37 entries so far (capacity 4096). Raise QuartzBoxOptions.LogBufferCapacity or lower the log volume.
```

这里有个**必须遵守的约束**：`JobLogWriter`、`JobLogRecorder`、`JobLoggingProvider` 都**不能注入 `ILogger`**。它们的上游是注册在 DI 里的 `ILoggerProvider`，而 `ILoggerFactory` 构造时要解析所有 provider——一旦注入 `ILogger` 就会形成 `ILoggerFactory → ILoggerProvider → 本类 → ILogger → ILoggerFactory` 的循环依赖。所以丢包/失败告警由 `JobLogFlushService` 输出，它在容器建好之后才被解析。

### 4.6 第五步：批量落库

`JobLogFlushService` 是个 `BackgroundService`，每 `LogFlushInterval`（默认 500ms）把队列 `TryRead` 干净，逐条 `AppendAsync` 到 `IJobLogStore`。存储抛异常就记一条 Warning 继续下一条——日志写失败不能让后台服务挂掉。

它在 **`QuartzHostedService` 之前**注册。`IHostedService` 关停按逆序执行，于是关停时 Quartz 先停（跑完运行中的任务、写完日志），本服务后停（把队列里剩下的落库），不会丢尾部日志。

### 4.7 第六步：存储

默认实现是 `InMemoryJobLogStore`，两层上限：

| 上限 | 配置 | 默认 | 作用 |
|---|---|---|---|
| 每次执行保留条数 | `LogCapacityPerFiring` | 200 | 单次执行刷几万行也顶得住，超出丢最旧的（环形） |
| 保留多少次执行 | `LogFiringCapacity` | 500 | 超出淘汰最久没写入的 firing |
| 时间窗口 | `LogRetention` | 7 天 | 按 `TimestampUtc` 裁剪过期条目 |

两层都要有：只限总条数会让一个刷屏任务挤掉别人的日志；只限 firing 数又挡不住单次执行打几万行。

进程重启即清空。需要跨重启保留就换成外部存储。

`IJobLogStore` 契约很小：

```csharp
ValueTask AppendAsync(JobLogEntry entry, CancellationToken ct = default);
ValueTask<IReadOnlyList<JobLogEntry>> ReadAsync(string fireInstanceId, int limit = 200, CancellationToken ct = default);
```

实现必须线程安全、按 `limit` 封顶、按时间正序返回，并且按 `FireInstanceId` 建索引。再可选实现 `IJobLogRetentionStore.DeleteOlderThanAsync`，`JobLogRetentionService` 会按 `HistorySweepInterval`（默认 10 分钟）调它清理过期数据；不实现就表示生命周期由存储自己管。

### 4.8 第七步：读出来

`GET /api/executions/{id}/logs` 调 `store.ReadAsync(id, limit)`，把 `JobLogEntry` 映射成 `{ timestampUtc, level, category, message }`。前端拿到后按级别映射图标和颜色、用 `toLocaleTimeString` 换成浏览器本地时间显示。

### 4.9 实时推送（SSE）

任务还在跑的时候，不用等它结束就能看到日志。链路在 4.1 那张图里是最上面那条旁路：

```
JobLogRecorder.Record()
  ├─ IJobLogSink.Write(entry)   ← 实时优先，入库之前
  └─ JobLogWriter.TryWrite()    ← 入库
```

`IJobLogSink` 的默认实现是 `JobLogStreamHub`：按 `FireInstanceId` 维护订阅列表，每条日志扇出到所有正在看这次执行的浏览器。

**端点**：

```
GET /api/executions/{id}/stream          # text/event-stream
```

事件格式：

```
event: log
data: {"timestampUtc":"...","level":"Information","category":"Job","message":"已导入第 42 行"}

event: ready
data: {}
```

连上后的顺序是：先**补发**已落库的最近 200 条（`event: log`），再发一条 `event: ready`，之后是实时推送。
补发是为了「任务跑到一半才打开抽屉」时上下文不至于空白；因此同一条日志可能出现两次（一次来自补发、一次来自实时），前端按 `(timestamp, message)` 与最后一条比较去重。

**非阻塞**：`Write` 由任务线程调用，每个订阅者一个有界队列（512 条，满了丢最旧的）。慢的浏览器只会丢掉自己的一部分实时日志，**不会拖慢任务**。

**释放**：浏览器关掉页面/抽屉时连接断开，`RequestAborted` 触发，订阅随 `using` 释放；服务端还会在最后一个订阅者离开时把字典项删掉。

**幂等与容错**：
- 未知的 `{id}` 也允许订阅（任务可能刚启动、执行记录还没落库），没有日志时只有心跳。
- 空闲时每 15 秒发一行 `: ping` 注释，防止中间设备把空闲连接掐掉。
- 日志采集关闭（`EnableJobLogs = false`）时端点返回 **404**，前端不会挂一个收不到事件的连接。
- 同一次执行的并发订阅上限 32，超出返回 **429**。

**前端行为**（`HistoryPage.vue`）：打开详情时如果 `status === "Running"` 就订阅；`EventSource.onopen` 让「实时」徽章出现；每 2 秒轻量查一次详情，一旦不是 `Running` 就关闭连接、用终态刷新详情并重新拉一次全量日志。抽屉关闭或切到别的执行时立刻关闭连接。

**换实现**：`IJobLogSink` 是公开接口，宿主要转发到自己的消息总线就注册自己的实现（`AddQuartzBox` 用 `TryAdd`，先注册的赢）。此时 `/stream` 端点会因为拿不到 `JobLogStreamHub` 而返回 404，需要宿主自己提供推送通道。

---

## 5. 配置项

全部在 `QuartzBoxOptions` 上：

| 属性 | 默认 | 说明 |
|---|---|---|
| `EnableJobLogs` | `true` | 总开关。关掉后 `IJobLogger` / `ILogger` 旁路都不生效，也不会注册 `IJobLogStore` |
| `LogPersistence` | `None` | `ILogger` 旁路的入库策略：`None` 只实时、`All` 全部入库 |
| `LogCapacityPerFiring` | `200` | 单次执行保留条数（内存存储） |
| `LogFiringCapacity` | `500` | 保留多少次执行的日志 |
| `LogRetention` | `7 天` | 日志保留时长；`null` 表示不按时间裁剪 |
| `LogBufferCapacity` | `4096` | 写队列容量，满了丢最旧的 |
| `LogFlushInterval` | `500ms` | 队列落库间隔 |

注意 `EnableJobLogs` 还叠了执行历史：`historyEnabled && EnableJobLogs` 才启用日志。日志挂在执行记录上展示，关掉执行历史就没地方可看，所以一起关。

```csharp
builder.Services.AddQuartzBox(options =>
{
    options.EnableJobLogs = true;
    options.LogPersistence = JobLogPersistence.All;       // 连 ILogger 一起落库
    options.LogCapacityPerFiring = 500;
    options.LogRetention = TimeSpan.FromDays(3);
});
```

---

## 6. 换成外部存储

接数据库（`QuartzBox.Freesql` 里已有 `FreeSqlJobExecutionStore` 的同类做法）只要替换 `IJobLogStore` 的注册，Dashboard 和 API 都不用改：

```csharp
builder.Services.AddSingleton<IJobLogStore, MySqlJobLogStore>();
```

注册要在 `AddQuartzBox` **之后**（它用的是 `TryAddSingleton`，先注册的赢）：

```csharp
builder.Services.AddQuartzBox(...);
builder.Services.AddSingleton<IJobLogStore, MySqlJobLogStore>();   // 覆盖默认的内存实现
```

表结构建议：

| 列 | 类型 | 说明 |
|---|---|---|
| `FireInstanceId` | 字符串 | 索引列，与执行记录关联 |
| `TimestampUtc` | Unix 毫秒（`long`） | **不要存 `DateTime`**：SQLite / MySQL / SQL Server 的 `DATETIME` 都会丢毫秒，同一秒内的多条日志会失去顺序 |
| `JobName` / `JobGroup` | 字符串 | 冗余存储，便于按任务聚合查询 |
| `Level` | 整数或短字符串 | `Microsoft.Extensions.Logging.LogLevel` |
| `Category` | 字符串，可空 | `ILogger` 类别名；`IJobLogger` 固定为 `Job` |
| `Message` | 文本 | 入库前已被截断到 4 KB |

---

## 7. 日志会在哪些地方丢

| 场景 | 结果 | 怎么发现 / 怎么调 |
|---|---|---|
| 写队列满了（`LogBufferCapacity`） | 丢最旧的，计数 | 宿主日志里的 `dropped N entries` 警告；调大容量或降日志量 |
| 单次执行超过 `LogCapacityPerFiring` | 丢该次执行最旧的 | 存储的 `Dropped` 计数；调大 `LogCapacityPerFiring` |
| 超过 `LogFiringCapacity` | 最久没写入的 firing 的所有日志被淘汰 | 调大 `LogFiringCapacity` 或改用外部存储 |
| 超过 `LogRetention` | 过期条目被裁剪 | 调大 `LogRetention` |
| 消息超过 4096 字符 | 截断并追加 `… (truncated)` | 自己精简日志 |
| 进程重启（内存存储） | 全部清空 | 换外部存储 |
| `ILogger` 旁路且 `LogPersistence = None` | 不入库（仍可实时） | 设 `All` 或改用 `IJobLogger` |
| `Task.Run` 起的不 `await` 的后台线程 | 拿不到 firing 归属，被丢弃 | 把 `context` 显式传给子任务，用 `IJobLogger` 打 |
| 宿主注册了自定义 `IJobFactory` | `ILogger` 旁路失去归属 | `IJobLogger` 不受影响；或自己在新工厂里调用 `JobLogScope.Enter/Exit` |
| `EnableJobLogs=false` | 不采集 | 打开；注意此时 `IJobLogger` 也没有注册 |

---

## 8. 排查清单

日志看不到时，按顺序排：

1. **执行记录本身有吗？** 没有记录说明执行历史没开（`EnableExecutionHistory`），日志也随之关闭。
2. **详情里有「任务日志」区块吗？** 没有说明 `hasLogs=false`——这次执行确实没产生入库日志。看第 3 步。
3. **用的是 `IJobLogger` 还是 `ILogger`？** 后者默认不入库。要看到就开 `LogPersistence = All`。
4. **日志是不是标了 `Transient`？** 只实时、不入库。
5. **等够 500ms 了吗？** 日志走异步写队列，刚打完不会立刻出现在详情里；点一下区块里的「刷新」。
6. **宿主日志里有 `dropped` 警告吗？** 有就是队列溢出，调大 `LogBufferCapacity`。
7. **是不是在 `Task.Run` 起的不 `await` 的线程里打的？** 拿不到 firing 归属，会被丢弃。
8. **是不是宿主的自定义 `IJobFactory` 顶掉了工厂替换？** 只影响 `ILogger` 旁路，`IJobLogger` 应该还能用。
