# 执行历史存储契约

这份文档写给**要实现 `IJobExecutionStore` 的人**：怎么接数据库、字段怎么存、有哪些坑、要满足什么语义。

默认实现是进程内内存（`InMemoryJobExecutionStore`），进程重启即清空，只适合开发与单机轻量场景。
需要跨重启保留、或要在多个节点之间共享历史时，换成外部存储。

参考实现：[`samples/QuartzBox.Sample.SqliteStore/SqliteJobExecutionStore.cs`](../samples/QuartzBox.Sample.SqliteStore/SqliteJobExecutionStore.cs)（SQLite，约 480 行，含建表、upsert、分页、统计、清理）。
FreeSql 版本：[`src/QuartzBox.Freesql/FreeSqlJobExecutionStore.cs`](../src/QuartzBox.Freesql/FreeSqlJobExecutionStore.cs)（CodeFirst 自动建表）。

---

## 1. 注册

**必须在 `AddQuartzBox` 之前注册**。QuartzBox 内部用 `TryAddSingleton`，先注册的赢：

```csharp
// 正确：先注册自己的存储，AddQuartzBox 不会覆盖
builder.Services.AddSingleton<IJobExecutionStore>(new MyJobExecutionStore(connectionString));
builder.Services.AddQuartzBox();

// 错误：内存实现已经占位，后面的注册会被忽略
builder.Services.AddQuartzBox();
builder.Services.AddSingleton<IJobExecutionStore>(new MyJobExecutionStore(connectionString));
```

`AddQuartzBoxFreeSql` 已经处理好顺序（内部先注册存储再调 `AddQuartzBox`），不需要手动插队。

它的两个参数形态也决定了**建表时机**：

| 传参 | 建表时机 |
|---|---|
| `IFreeSql` 实例 | 注册期同步执行（连不上库立刻抛） |
| 不传实例 / 传 `Func<IServiceProvider, IFreeSql>` | 宿主启动阶段，由一个托管服务完成，仍早于调度器启动 |

注册时 `IFreeSql` 还没建好（交给容器创建、或要读配置拼连接串）就用延迟形态，别在注册期自己 `Build()` 一个出来。

自动建 `QRTZ_*` 表**只支持 SQLite / MySQL / PostgreSQL**，其他 provider 会抛 `NotSupportedException`（宁可报错也不给一套没验证过的 DDL）。三种 provider 的差异集中在 `QuartzSchemaDialect`：

| | 标识符大小写 | 级联删除 |
|---|---|---|
| SQLite | 保持大写（不区分大小写） | 触发器（外键默认不生效） |
| MySQL | 保持大写（Linux 上表名区分大小写） | `ON DELETE CASCADE` 外键 |
| PostgreSQL | **转小写**（Quartz 的 SQL 不带引号，会被折叠成小写） | `ON DELETE CASCADE` 外键 |

PG 的小写处理会在建表期间打开 `CodeFirst.IsSyncStructureToLower`，结束后连同表名一起还原——FreeSql 的实体元数据按类型共享，不还原会影响同进程的其他实例。

---

## 2. 三个必须实现的方法

```csharp
public interface IJobExecutionStore
{
    ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default);
    ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default);
    ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(JobExecutionQuery query, CancellationToken cancellationToken = default);
}
```

### 2.1 `SaveAsync` 必须是 upsert

这是最容易写错的地方。

同一次执行会写**两次**，主键相同（`record.Id` 就是 Quartz 的 `FireInstanceId`）：

| 时机 | 状态 | 关键字段 |
|---|---|---|
| 任务开始前（`JobToBeExecuted`） | `Running` | `StartedAtUtc`，`FinishedAtUtc` / `Duration` / 异常字段为空 |
| 任务结束后（`JobWasExecuted`） | `Succeeded` / `Failed` / `Cancelled` | 补上 `FinishedAtUtc`、`Duration`、`Result`、异常三件套 |

所以必须按主键**覆盖**：`INSERT ... ON CONFLICT DO UPDATE`（SQLite/PostgreSQL）、`INSERT ... ON DUPLICATE KEY UPDATE`（MySQL）、`MERGE`（SQL Server / Oracle），或者 FreeSql 的 `InsertOrUpdate`。

写成纯 `INSERT` 的表现是：第二条写入抛主键冲突 → 异常被吞掉 → 库里所有记录**永远停在 `Running`**。界面上看起来「任务全都没结束」，很难联想到是存储的问题。

另外两种记录只有一次写入，不会更新：

- `Vetoed`：触发器监听器否决，任务体没执行。
- `Misfired`：触发器 misfire，没有执行上下文，`Id` 形如 `misfire:{guid}`。注意它的 `Id` **不是** `FireInstanceId`——misfire 不占用 firing id，硬用会和外层真实执行记录撞主键。

### 2.2 `FindAsync`

按主键查一条，不存在返回 `null`。Dashboard 的详情抽屉用它。

注意 Dashboard 会对这个 id 再查一次日志（`GET /executions/{id}/logs`），`Misfired` 这类记录没有日志是正常的。

### 2.3 `QueryAsync`

分页 + 筛选。必须遵守的几条：

1. **先调 `query.Normalize()`** 拿到合法的 `(page, pageSize)`。它对页码取 `max(1, ...)`、对每页条数夹紧到 `1..MaxPageSize`（500）。不调用就会出现 `LIMIT -1`、`OFFSET 负数` 这类问题。
2. **排序**：`query.OldestFirst` 为 `false`（默认）时按 `StartedAtUtc` 倒序，为 `true` 时正序。
3. **`TotalCount` 是筛选后的总数**，不是当前页条数。
4. 筛选条件见下表，全部是可选的 AND 组合。

| 条件 | 语义 |
|---|---|
| `JobName` | 任务名**精确匹配** |
| `JobGroup` | 分组精确匹配 |
| `Text` | 对 `JobName` / `JobGroup` / `JobType` 做**不区分大小写的模糊匹配** |
| `Statuses` | 状态在集合内；为空表示不限 |
| `OnlyFailed` | 等价于 `Status IN ('Failed', 'Cancelled')` |
| `FromUtc` / `ToUtc` | 按 **`StartedAtUtc`** 过滤，闭区间 |
| `Page` / `PageSize` | 分页 |

`JobName` / `JobGroup` 与 `Text` 是互斥用法：Dashboard 的「精确匹配」开关打开时传前者，否则传后者。

---

## 3. 两个可选接口

实现它们是加分项，不实现也能正常工作——Dashboard 会自动降级。

```csharp
public interface IJobExecutionStatisticsStore
{
    ValueTask<JobExecutionStatistics> GetStatisticsAsync(JobExecutionQuery query, CancellationToken cancellationToken = default);
}

public interface IJobExecutionRetentionStore
{
    ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default);
}
```

### 3.1 统计

不实现 → 「执行历史」页的统计卡片隐藏（`GET /executions/stats` 返回 `supported: false`），列表功能照常。

`JobExecutionQuery` 里的分页字段会被忽略，其余筛选条件照常生效。

```csharp
public sealed record JobExecutionStatistics(
    int Total, int Succeeded, int Failed, int Cancelled, int Running,
    TimeSpan? AverageDuration, TimeSpan? P95Duration,
    DateTimeOffset? LastSucceededAtUtc, DateTimeOffset? LastFailedAtUtc,
    int ConsecutiveFailures);
```

几个语义约定：

- `AverageDuration` / `P95Duration` 只统计**已结束**记录（`Duration` 非空）。没有已结束记录时为 `null`，不是 `0`。
- `LastSucceededAtUtc` / `LastFailedAtUtc` 取 `FinishedAtUtc` 的最大值。
- `ConsecutiveFailures`：按 `StartedAtUtc` **倒序**扫，遇到第一个非失败状态就停。`Running` 记录跳过（还没出结果，不能打断计数）。建议在 SQL 里 `LIMIT` 个上限（参考实现取 100）而不是把整表拉回来。
- P95 的实现：排序后取 `ceil(0.95 * n) - 1` 位置。数据量大了应该由数据库算，但注意 SQL 方言差异很大（`PERCENTILE_CONT` 不是每个库都有），参考实现是拉取耗时列在内存里算，小数据量够用。

### 3.2 清理

不实现 → 生命周期由存储自己管（比如靠数据库的分区/TTL），QuartzBox 不会去删任何东西。

实现后 `JobExecutionRetentionService` 会按 `HistorySweepInterval`（默认 10 分钟）调用，传入 `UtcNow - HistoryRetention`。

- `HistoryRetention` 为 `null` 时**根本不会调用**——所以「关掉按时间裁剪」和「不实现接口」效果一样。
- 返回被删除的条数，用于日志。
- 只删 `StartedAtUtc` 早于截止时间的记录。别忘了顺便处置关联的日志：

```csharp
// 日志是另一个存储（IJobLogStore），执行记录删了以后它的日志就是孤儿。
// 内存存储提供了 RemoveFiring 便于联动；外部存储建议在日志表上也做同样的按期清理。
```

---

## 4. 字段怎么存

`JobExecutionRecord` 的完整定义见 [`src/QuartzBox/History/JobExecutionRecord.cs`](../src/QuartzBox/History/JobExecutionRecord.cs)。下面是**踩过的坑**。

### 4.1 时间一律存 Unix 毫秒（`long`）

不要用 `DATETIME`。

| 库 | 问题 |
|---|---|
| SQLite | provider 把 `DateTime` 格式化成**秒级**（实测 `2026-12-11 02:00:03`），毫秒全丢 |
| MySQL `DATETIME` | 默认精度 0 秒，同样丢毫秒 |
| SQL Server `datetime` | 精度 3.33ms，且 `datetime2` 要显式指定精度 |

执行历史里**同一秒内多次触发非常常见**（每 100ms 的触发器、批量补跑），秒级精度会让排序错乱、耗时算成 0。

`Unix 毫秒` 在所有 provider 上都是精确且可直接比较的。SQLite 参考实现用 ISO 8601 文本（`"O"` 格式）也能保精度，但跨库统一用 `long` 最省心——FreeSql 实现就是 `long`。

`MISFIRE_ORIG_FIRE_TIME` 这类列如果自己建 Quartz 表，也必须用 `BIGINT`：Unix 毫秒用 `int` 会溢出（2026 年的值约 1.8e12，`int` 上限 2.1e9）。

### 4.2 状态存字符串

`JobExecutionStatus` 的枚举数值会随代码调整漂移（以后加一个状态插在中间，历史数据就全错位）。
存名字（`"Succeeded"` / `"Failed"` / ...），库里能直接读懂，换版本也不会错。读回来时用
`Enum.TryParse(..., ignoreCase: true, out var status)`，解析失败按 `Running` 兜底——别让一条脏数据把整个查询打挂。

### 4.3 所有字符串列必须可空

除了 `Id`、`JobName`、`JobGroup`、`StartedAtUtc`、`Status`，其余字段都可能为 `null`。
`Misfired` 记录甚至没有 `JobType`、`InstanceId`。写成 `NOT NULL` 会在插入 misfire 记录时失败。

### 4.4 `JobDataMap` 存 JSON

`IReadOnlyDictionary<string, string>?`，序列化用库自带的 `JobExecutionJson.Options`（与 API 输出同形，避免两边序列化规则不一致）。

内容已经在采集侧处理过：敏感键（`password` / `secret` / `token` / `apikey` / `connectionstring` 等）的**值**被替换成 `***`，值长度截断到 512，`byte[]` 记成 `<binary N bytes>`。

反序列化失败时返回 `null` 而不是抛异常——手工改过库或旧格式数据不应该让查询整体失败。

### 4.5 截断上限

采集侧已经截断过，存储实现不需要再截：

| 字段 | 上限 |
|---|---|
| `ExceptionStackTrace` | 8 KB |
| `ExceptionMessage` | 2 KB |
| `Result` / JobDataMap 的每个值 | 512 字符 |

所以 `ExceptionStackTrace` / `Result` 这类列要用 `TEXT` / `NVARCHAR(MAX)` / `LONGTEXT`，不要用 `VARCHAR(200)`。

---

## 5. 索引

至少要三条，对应 Dashboard 的三种查询模式：

```sql
-- 默认列表：按开始时间倒序分页
CREATE INDEX ix_started ON job_executions (started_at_utc DESC);

-- 按任务筛选历史
CREATE INDEX ix_job ON job_executions (job_group, job_name, started_at_utc DESC);

-- 状态筛选 + 统计卡片
CREATE INDEX ix_status ON job_executions (status, started_at_utc DESC);
```

这些索引对存储实现不是强制的，但没有它们，表过 10 万行后「执行历史」页会明显卡。
FreeSql 实现把它们写成实体上的 `[Index]` 特性，随 `SyncStructure` 一起创建。

---

## 6. 线程安全与异常

- 实现**必须线程安全**，会被并发调用：多个任务同时结束 → 多个 `SaveAsync` 并发；Dashboard 轮询 → `QueryAsync` 与写入并发。
  SQLite 参考实现用 WAL 模式（`PRAGMA journal_mode=WAL`）让读写不互相阻塞。
- 实现抛出的异常会被调用方**吞掉并写日志**，不会影响任务执行。但别依赖这个兜底——
  写失败意味着历史丢失，应该让日志里能看出问题。
- 写队列是**有界**的（`HistoryBufferCapacity`，默认 1024），满了丢最旧的并计数。
  这个计数在 `/api/meta` 的 `history.dropped` 里能看到。存储太慢会直接表现为丢记录。

---

## 7. 不建议做的事

| 不要 | 原因 |
|---|---|
| 在 `SaveAsync` 里做重试/长事务 | 写队列是后台批量落库，单条写慢会累积到队列溢出丢数据 |
| 在 `SaveAsync` 里读回刚写的行 | 无意义，还多一次往返 |
| 把 `QueryAsync` 写成「先全表查出再内存分页」 | 内存实现可以这么干，数据库实现不行；务必在 SQL 层 `LIMIT/OFFSET` |
| 用 `Id` 之外的字段做主键 | 同一次执行的两次写入靠 `Id` 关联，用别的会变成两条记录 |
| 在存储里缓存 `IJobExecutionStore` 之外的库依赖 | 存储可能是单例，依赖项也要保证线程安全 |

---

## 8. 最小可用实现骨架

```csharp
public sealed class MyJobExecutionStore : IJobExecutionStore
{
    public async ValueTask SaveAsync(JobExecutionRecord record, CancellationToken ct = default)
    {
        // upsert：按 record.Id 覆盖
        await db.ExecuteAsync("""
            INSERT INTO job_executions (id, job_name, job_group, started_at_utc, status, ...)
            VALUES (@id, @jobName, @jobGroup, @startedAt, @status, ...)
            ON CONFLICT (id) DO UPDATE SET
                finished_at_utc = excluded.finished_at_utc,
                status = excluded.status,
                ...;
            """, new { id = record.Id, jobName = record.JobName, ... });
    }

    public async ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken ct = default) =>
        await db.QueryFirstOrDefaultAsync<JobExecutionRecord>("SELECT * FROM job_executions WHERE id = @id", new { id });

    public async ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
        JobExecutionQuery query, CancellationToken ct = default)
    {
        var (page, pageSize) = query.Normalize();   // 必须调用

        var (where, args) = BuildFilter(query);      // 见上文条件表

        var total = await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM job_executions{where}", args);
        var order = query.OldestFirst ? "ASC" : "DESC";
        var items = await db.QueryAsync<JobExecutionRecord>(
            $"SELECT * FROM job_executions{where} ORDER BY started_at_utc {order} LIMIT @take OFFSET @skip",
            args with { take = pageSize, skip = (page - 1) * pageSize });

        return new PagedResult<JobExecutionRecord>(items.ToList(), total, page, pageSize);
    }
}
```

写完先跑一遍**真实落库**的测试，别只测内存实现。
[`tests/QuartzBox.Tests/SqliteStoreContractTests.cs`](../tests/QuartzBox.Tests/SqliteStoreContractTests.cs) 是针对 SQLite 参考实现的契约测试，
覆盖「先写 Running 再写终态落在同一行」「全字段往返」「筛选与分页」「时间范围」「统计」「清理」「Dashboard 端点接上真实库」。
换成你的库时把这些用例照抄一份，是最省事的验证方式。
