# 任务进度：怎么上报、在哪看、内部怎么跑

这份文档讲清三件事：任务代码怎么上报进度、进度在 Dashboard 的哪里能看到、以及从上报到浏览器之间那条链路做了什么。

关于日志（谁记了什么、怎么入库、怎么排查）见 [job-logs.md](job-logs.md)。两者是独立的：
进度回答「现在做到哪了」，日志回答「发生了什么」。

相关代码：

| 关注点 | 位置 |
|---|---|
| 对外 API | `src/QuartzBox/History/Progress/IJobProgress.cs`、`IJobProgressStore.cs` |
| 实现 | `JobProgressReporter.cs`、`InMemoryJobProgressStore.cs` |
| 清理 | `src/QuartzBox/History/Logs/JobLoggingJobFactory.cs` |
| HTTP | `src/QuartzBox/Dashboard/Api/QuartzBoxExecutionEndpoints.cs` |
| 页面 | `web/src/pages/RunningPage.vue`、`HistoryPage.vue` |

---

## 1. 一句话说明

进度是**实时状态，不是历史**：每个 firing 只保留最新一条快照，任务一结束就清掉。
它服务于「这个任务现在跑到哪了」，适合长时间执行、需要人盯着看的任务（导入、批量处理、扫描）。

如果你的场景是「事后要查这条执行做过什么」，那是日志（`IJobLogger`），不是进度。

---

## 2. 在任务里上报

构造函数注入 `IJobProgress`，把百分比和一句说明传进去：

```csharp
public sealed class ImportJob : IJob
{
    private readonly IJobProgress progress;

    public ImportJob(IJobProgress progress) => this.progress = progress;

    public async Task Execute(IJobExecutionContext context)
    {
        var total = rows.Count;

        for (var i = 0; i < total; i++)
        {
            await ImportAsync(rows[i]);

            // 百分比会被夹紧到 0..100；message 可省略
            await progress.ReportAsync(context, (i + 1) * 100.0 / total, $"已导入 {i + 1} / {total}");
        }
    }
}
```

要点：

- **覆盖语义**：同一个 firing 重复上报只保留最新一条，不排队、不累积，所以可以在循环里放心地每行调一次。
- **参数**：`percent` 为 `NaN` 按 0 处理，负数按 0、超过 100 按 100；`message` 超过 512 字符会被截断并追加 `…`。
- **不会抛异常**：`context` 为空、`FireInstanceId` 为空、存储实现内部出错，都会被吞掉。进度上报失败了不该影响任务。
- **不要拿它当日志**：想留下记录用 `IJobLogger`。同一个循环里两个都写是可以的，各司其职。

没有停顿的循环里，上报频率再高也没关系——每次只是覆盖一个字典项。

---

## 3. 在 Dashboard 里看

### 3.1 运行中页面

```
http://<host>/<PathBase>/#/running
```

每个运行中的任务下方会多出一条进度条 + 百分比，右侧显示上报的说明文字：

```
sample.demo                    [中断]
sample.demo-trigger · DemoJob
触发时间 2026/12/11 09:12:03 · 已运行 1s
▓▓▓▓▓▓▓░░░░░░░░░░░░░░░░  50%
2 / 4
```

- 这个页面本来就按 1 秒轮询（`useResource` 的 `intervalMs`），进度跟着一起刷新，没有新增请求。
- 达到 100% 时进度条变绿。
- **任务没调过 `IJobProgress` 就不显示进度条**，其他信息照旧——不会出现一条永远停在 0 的空条误导人。

### 3.2 执行历史详情

`/#/history` → 某行「结果」→ 抽屉里的信息列表：

```
FireInstanceId   6a1f...
进度             ▓▓▓▓▓▓▓░░░░░░░  50%
                 2 / 4
耗时             —
```

- 只有这一行执行**还在运行**、且上报过进度时才出现；已结束的执行没有进度行（耗时、结果、日志照常显示）。
- 详情是一次性快照，不自动刷新；要看进度变化请用「运行中」页面。

### 3.3 直接查 HTTP API

运行中列表（每项带 `progress`，没有上报时为 `null`）：

```
GET /quartz/api/running
```

```json
{
  "items": [
    {
      "fireInstanceId": "6a1f...",
      "jobName": "demo",
      "jobGroup": "sample",
      "progress": {
        "percent": 50,
        "message": "2 / 4",
        "updatedAtUtc": "2026-12-11T01:12:04.512+00:00"
      }
    }
  ],
  "count": 1,
  "scope": "this-node"
}
```

执行详情（同一个 `progress` 形状）：

```
GET /quartz/api/executions/{id}
```

```json
{ "id": "6a1f...", "status": "Running", "progress": { "percent": 50, "message": "2 / 4", "updatedAtUtc": "..." } }
```

`progress` 为 `null` 有三种情况：任务没上报过、进度采集被关掉、执行已经结束。

---

## 4. 内部机制

### 4.1 全链路

```
任务体
  │  IJobProgress.ReportAsync(context, 45, "450 / 1000")
  ▼
JobProgressReporter
  │  夹紧百分比、截断消息、补时间戳
  ▼
IJobProgressStore.Write(snapshot)
  │  默认 InMemoryJobProgressStore：按 firing 覆盖一个字典项
  ▼
（内存）Dictionary<FireInstanceId, JobProgressSnapshot>
  │
  ├─ GET /api/running      → ReadMany(当前执行的 id 集合)
  └─ GET /api/executions/{id} → Read(id)
  ▼
RunningPage / HistoryPage 的 q-linear-progress
```

没有任何队列、后台服务或落库环节——这也是它和日志链路最大的区别。

### 4.2 为什么是同步接口

`IJobProgressStore` 的方法都是同步的，这是刻意的：

- 进度是「最新值覆盖」，写一次只是改一个字典项，微秒级；
- 做成 `ValueTask` 会诱导实现去写数据库，而进度可能每秒上报几十次，写库既拖慢任务又没有价值；
- 真正需要留存的信息应该写日志或执行结果。

外部想接自己的存储（比如写 Redis 给多节点共享），实现 `IJobProgressStore` 即可，方法里自己保证快速返回。

### 4.3 快照存储怎么管内存

`InMemoryJobProgressStore` 用 `Dictionary` + `LinkedList` 维护「firing → 最新快照」：

- 写入时若 firing 已存在，覆盖内容并把节点挪到链表尾部（最近更新）；
- 新建节点后若超过容量（`ProgressCapacity`，默认 1000），从头部淘汰最久未更新的；
- 读取只返回快照，不复制历史。

正常情况下字典里只有**正在运行**的 firing，条目数受并发度限制；容量上限是兜底，防止异常的收尾路径让它无限增长。

### 4.4 什么时候清理

清理放在 `JobLoggingJobFactory` 包住 `Execute` 的那层壳里：

```csharp
try
{
    await inner.Execute(context);
}
finally
{
    // 退出日志作用域
    if (scope is not null) JobLogScope.Exit(scope);

    // 删掉这次执行的进度快照
    progressStore?.Remove(context.FireInstanceId);
}
```

放在 `finally` 而不是监听器里，是因为它和「这次执行结束了」严格对齐：正常返回、抛异常、被中断都走同一条路径。
清理失败（外部实现抛异常）也被吞掉，容量上限兜底。

### 4.5 和日志的关系

两者互不依赖：

- 关掉日志（`EnableJobLogs = false`）不影响进度；
- 关掉执行历史（`EnableExecutionHistory = false`）也不影响「运行中」页面的进度——那个页面直接读 Quartz 的 `GetCurrentlyExecutingJobs`，不需要历史记录；
- 但作业工厂的替换条件是「日志或进度任一开启」，所以只开进度时进度依然会被正确清理。

---

## 5. 配置项

| 属性 | 默认 | 说明 |
|---|---|---|
| `EnableJobProgress` | `true` | 总开关。关掉后 `IJobProgress` 不注册，界面上没有进度条；注意任务构造函数注入它会在启动时解析失败 |
| `ProgressCapacity` | `1000` | 同时跟踪的 firing 上限，超出淘汰最久未更新的 |

```csharp
builder.Services.AddQuartzBox(options =>
{
    options.EnableJobProgress = true;
    options.ProgressCapacity = 2000;
});
```

---

## 6. 换外部存储

实现 `IJobProgressStore` 并注册在 `AddQuartzBox` 之后（内部用 `TryAddSingleton`，先注册的赢）：

```csharp
builder.Services.AddQuartzBox(...);
builder.Services.AddSingleton<IJobProgressStore, RedisJobProgressStore>();
```

契约要求：

- 四个方法都必须**快速返回**，不能做网络往返重试；这里没有队列兜底，慢存储会直接拖慢任务；
- 必须线程安全；
- `Read` / `ReadMany` 只返回最新快照；
- `Remove` 在执行结束时被调用，外部实现要真的删掉（而不是靠 TTL 自然过期），否则 UI 可能在任务结束后还显示进度。

多节点部署时如果想在任意节点看到全量进度，用 Redis 之类的共享存储最直接；注意 `GET /api/running` 本身只列举**当前节点**正在执行的任务。

---

## 7. 排查清单

进度条不出现时，按顺序排：

1. **任务里调过 `IJobProgress.ReportAsync` 吗？** 没调用就没有快照，界面不显示空条。
2. **`EnableJobProgress` 是 `true` 吗？** 关掉后接口都不注册。
3. **是在「运行中」页面看的吗？** 执行结束后进度会被清掉，历史详情里看不到已经结束的进度。
4. **任务是不是已经结束了？** 短任务（毫秒级）在 1 秒轮询的间隙里就已经跑完，自然看不到。
5. **百分比一直是 0？** 检查传进去的是不是被夹紧前的越界值（比如按 0..1 传了 `0.5`，会显示 0%）。
6. **说明文字没变？** 每次上报要传新的 `message`，只传百分比不会保留旧文字以外的变化——快照是整体覆盖的。
7. **多节点部署看不到另一台的进度？** 默认是进程内存储，换共享存储，且 `GET /api/running` 本来就只看当前节点。
