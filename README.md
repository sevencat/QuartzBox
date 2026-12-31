# QuartzBox

给 Quartz.NET 3 加一个**内嵌管理面板**和**可插拔的执行历史**，一个包搞定。

- **内嵌 Dashboard**：单文件 Quasar 页面压进 DLL，`app.MapQuartzBox()` 一行挂上，不需要静态文件目录、不需要额外中间件、不引外部 CDN。
- **执行历史**：手动跑、定时跑、misfire、被否决都记一条，默认内存实现，换数据库只要实现三个方法。
- **任务日志与进度**：任务体里能打日志、能报进度，界面上直接看到。日志不是控制台日志的替代品，而是跟着**这一次执行**走的。
- **不引乱七八糟的依赖**：Quartz 的 DI / Hosting / System.Text.Json 序列化全部内置源码，整套只依赖 `Quartz` 本身，没有 `Newtonsoft.Json`。

包名带 `Sevencat.` 前缀，工程名与程序集名保持 `QuartzBox`。

| 包 | 用途 |
|---|---|
| [`Sevencat.QuartzBox`](src/QuartzBox) | 主包：Dashboard + 执行历史 + 日志 + 进度 |
| [`Sevencat.QuartzBox.Freesql`](src/QuartzBox.Freesql) | 同上，但执行历史落 FreeSql（CodeFirst 自动建表），可选初始化 Quartz 的 `QRTZ_*` 表 |

> 两个包**不能一起引用**：FreeSql 包按源码方式编译了主包的全部代码，同时引用会出现同名类型冲突（CS0433）。
> 二选一即可，FreeSql 包的功能是主包的超集。

---

## 快速开始

```bash
dotnet add package Sevencat.QuartzBox --version 0.2.0
```

```csharp
using Quartz;
using QuartzBox;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddQuartz(q =>
{
    q.AddJob<HeartbeatJob>(job => job.WithIdentity("heartbeat", "demo"));
    q.AddTrigger(trigger => trigger
        .ForJob("heartbeat", "demo")
        .WithIdentity("heartbeat-every-10s", "demo")
        .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(10).RepeatForever()));
});

builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

// 只做补充，不改宿主已有的 Quartz 配置
builder.Services.AddQuartzBox(options =>
{
    options.Title = "我的调度面板";

    // 想让 Dashboard 能按类型新建任务时登记；只扫显式给定的程序集（详见下文「从面板创建任务」）
    options.JobCatalog.ScanAssemblyContaining<HeartbeatJob>();
});

var app = builder.Build();

// Minimal API 路由组：不插入中间件，不改变宿主管道顺序
app.MapQuartzBox();

app.Run();
```

打开 `http://localhost:<port>/quartz/` 就是面板。

不想挂面板（纯后台服务）时，只调 `AddQuartzBox` 即可——执行历史、日志、进度照常采集。

---

## 面板里有什么

| 页面 | 路由 | 内容 |
|---|---|---|
| 概览 | `/#/` | 调度器状态、任务/触发器计数、近 24 小时执行分布、失败集中区 |
| 任务 | `/#/jobs` | 列表、详情、暂停/恢复/立即触发/中断/删除、批量操作、按类型新建 |
| 触发器 | `/#/triggers` | 列表、详情、暂停/恢复/清除错误状态/删除、改期 |
| 执行历史 | `/#/history` | 统计卡片、按状态筛选、分页列表、详情抽屉（异常堆栈、JobDataMap、**日志**、**进度**） |
| 正在执行 | `/#/running` | 当前节点运行中的 firing、已运行时长、**进度条**、中断 |
| 日历 | `/#/calendars` | Cron / 日历型日历的查看与增删 |
| 日程 | `/#/agenda` | 未来一段时间的触发安排，按时间分组 |
| 诊断 | `/#/diagnostics` | 调度器、任务存储、线程池、触发器状态的自检 |
| 操作 | `/#/actions` | 调度器启动/待机/全部暂停/全部恢复/清空 |

前端约定（体积预算、排版、状态色、刷新策略）见 [docs/dashboard-conventions.md](docs/dashboard-conventions.md)。

---

## 执行历史

默认是进程内内存存储：保留最近 10 000 条（`HistoryCapacity`）、7 天（`HistoryRetention`），进程重启即清空。

换数据库只要实现三个方法：

```csharp
public interface IJobExecutionStore
{
    ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default);
    ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default);
    ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(JobExecutionQuery query, CancellationToken cancellationToken = default);
}
```

注册顺序有讲究：**在 `AddQuartzBox` 之前**注册才会生效（内部用 `TryAddSingleton`，先注册的赢）。

```csharp
builder.Services.AddSingleton<IJobExecutionStore>(new MyDbJobExecutionStore(connectionString));
builder.Services.AddQuartzBox();
```

再加可选的 `IJobExecutionStatisticsStore`（统计卡片）与 `IJobExecutionRetentionStore`（按期清理），面板会自动适配：不实现统计接口时统计卡片隐藏，其余功能照常。

完整契约、字段语义、索引建议、逐库注意事项、最小实现骨架见 **[docs/execution-store.md](docs/execution-store.md)**。
可直接抄的实现是 [`samples/QuartzBox.Sample.SqliteStore`](samples/QuartzBox.Sample.SqliteStore)（SQLite，含真实落库契约测试）。

---

## 任务日志

```csharp
public sealed class ImportJob : IJob
{
    private readonly IJobLogger log;

    public ImportJob(IJobLogger log) => this.log = log;

    public async Task Execute(IJobExecutionContext context)
    {
        await log.InfoAsync(context, "开始导入");

        try
        {
            // ... 业务 ...
        }
        catch (Exception ex)
        {
            await log.ErrorAsync(context, "导入失败", ex);   // 消息 + 堆栈一起记
            throw;
        }
    }
}
```

写进 `IJobLogger` 的内容会挂在这次执行上，出现在「执行历史 → 详情 → 任务日志」。
现有的 `ILogger` 调用零改动即可镜像一份（默认只实时、不入库，`LogPersistence = All` 时连 `ILogger` 也入库）。

任务还在跑的时候，详情抽屉里的日志会**实时流式刷新**（SSE，走 `GET /executions/{id}/stream`）：
打开时补发已落库的最近日志，之后持续推送新行；任务结束、抽屉关闭或页面离开时自动断开。
标记为 `JobLogPersist.Transient` 的日志也会出现在实时流里（只是不进历史）。

### 业务层可以不引用 QuartzBox

`IJobLogger` 除了接收 `context` 的版本，还有一套**不接收 context** 的重载，归属由当前 firing 自动推断：

```csharp
await jobLog.InfoAsync("开始处理");     // 不用传 IJobExecutionContext
```

这让「业务程序集只依赖自己的接口」成为可能——业务层定义 `IImportLog`，宿主写一个 4 行的适配器转调 `IJobLogger`，业务代码完全不认识 Quartz：

```csharp
// 业务层：零包引用
public interface IImportLog { void Info(string message); }

// 宿主层：唯一同时认识两边的文件，可注册为单例（因为不持有 context）
internal sealed class ImportLogAdapter(IJobLogger log) : IImportLog
{
    public void Info(string message) => _ = log.InfoAsync(message);
}
```

不在任务执行期间调用（比如 HTTP 请求里）时不会报错，只是静默跳过。
完整示例（业务工程 `dotnet list package` 为空）：`samples/QuartzBox.Sample.Business`。

详见 **[docs/job-logs.md](docs/job-logs.md)**：两个入口的区别、分层写法、入库策略、异步写队列、截断与丢弃规则、排查清单。

---

## 任务进度

```csharp
await progress.ReportAsync(context, (i + 1) * 100.0 / total, $"已处理 {i + 1} / {total}");
```

「正在执行」页面和执行详情里会出现进度条。进度是**实时状态不是历史**：每个 firing 只留最新快照，任务结束即清理，不落库。

详见 **[docs/job-progress.md](docs/job-progress.md)**。

---

## 从面板创建任务（任务目录）

默认情况下 Dashboard **不能**创建任务。它不做全盘反射，只认识你显式登记的类型——这样不会因为某个类恰好实现了 `IJob` 就被列到界面上。

登记分两步：**标注元数据**，再**交给目录**。

### 1. 标注元数据

```csharp
[QuartzBoxJob(Name = "示例任务", Group = "sample", Description = "按调度输出日志，用于验证面板")]
[QuartzBoxJobParameter("message", QuartzBoxParameterType.String, Description = "日志内容")]
[QuartzBoxJobParameter("repeat", QuartzBoxParameterType.Int, DefaultValue = "4", Description = "重复次数")]
public sealed class DemoJob : IJob
{
    public Task Execute(IJobExecutionContext context)
    {
        // 参数仍然走 Quartz 的 JobDataMap，特性只是「可展示的元数据」，不改变运行语义
        var data = context.MergedJobDataMap;
        var message = data.ContainsKey("message") ? data.GetString("message") : "DemoJob fired";
        var repeat = data.ContainsKey("repeat") ? data.GetInt("repeat") : 1;

        // ...
        return Task.CompletedTask;
    }
}
```

### 2. 登记进目录

```csharp
builder.Services.AddQuartzBox(options =>
{
    // 扫描这个程序集里所有带 [QuartzBoxJob] 的类型
    options.JobCatalog.ScanAssemblyContaining<DemoJob>();

    // 也可以逐个显式登记：没有特性时用类型名 + 默认分组
    options.JobCatalog.Register<CleanupJob>();
});
```

只标注、不登记 → 界面上看不到这个类型。反过来，`Register<T>()` 不要求有特性，只是显示名会退化成类型名。

### `[QuartzBoxJob]` 的属性

| 属性 | 为空时 | 作用 |
|---|---|---|
| `Name` | 类型名 | 新建对话框里的显示名 |
| `Group` | `SchedulerConstants.DefaultGroup`（`DEFAULT`） | 分组输入框的**默认值** |
| `Description` | `null` | 选中类型后显示的说明 |

三者都只是**默认值**，表单里可以改。`Inherited = false`：子类不会继承父类的标记，要自己标。

### `[QuartzBoxJobParameter]`：参数 schema

可重复标注，每个声明一个 `JobDataMap` 键：

```csharp
[QuartzBoxJobParameter("apiKey", QuartzBoxParameterType.String, Required = true, Secret = true)]
[QuartzBoxJobParameter("batchSize", QuartzBoxParameterType.Int, DefaultValue = "100")]
[QuartzBoxJobParameter("runAt", QuartzBoxParameterType.DateTime, Description = "ISO 8601，按 UTC 存")]
```

| 成员 | 说明 |
|---|---|
| `Key`（构造参数） | `JobDataMap` 里的键名，必填 |
| `Type`（构造参数） | `String` / `Int` / `Long` / `Double` / `Bool` / `DateTime`，默认 `String` |
| `Required` | 必填；留空直接返回 400 |
| `DefaultValue` | 默认值，**文本形式**，按 `Type` 解析 |
| `Description` | 作为输入框的 hint |
| `Secret` | 界面上用密码框输入 |

没有声明任何参数的任务照样可以创建，只是对话框里没有可填字段。

**类型转换在后端做**（界面传来的都是字符串，写入 `JobDataMap` 的才是强类型）：

| 类型 | 规则 |
|---|---|
| `String` | 原样，首尾空白会 trim |
| `Int` / `Long` / `Double` | `InvariantCulture` 解析，避免千分位与小数点差异 |
| `Bool` | `bool.TryParse`，只认 `true` / `false`（传 `1` 会失败） |
| `DateTime` | ISO 8601，`AssumeUniversal` 后转 UTC，避免多节点差时区 |

声明成 `Int` 却传了 `abc`，会**在创建时返回 400**，不会等到运行时才炸。

`DefaultValue` 只在表单留空时生效；`Required` 的字段即使有默认值也要求有值（默认值会先填进去，所以两者不冲突）。

**schema 之外的键允许额外传入**，按字符串存——临时加参数不必改代码：

```json
{ "data": { "message": "hello", "extraFlag": "on" } }
```

### 界面长什么样

「任务」页 → 「新建任务」，三步：

1. **选类型**：下拉框列出目录里的类型，选中后显示 `Description`；同时填名称与分组（预填目录里的默认分组）。
2. **填参数**：按 `Type` 渲染控件——数字用 number 输入框，`Bool` 用开关，`Secret` 用密码框，其余用文本框；每个字段的 hint 来自 `Description`。
3. **设调度**：`cron` / `simple` / `interval` / `daily` / `once`；不设调度则存为 **durable** 任务（没有触发器也留在存储里，等后续再绑）。

目录为空时，页面不显示「新建任务」入口。

### 等价 HTTP 调用

```http
POST /quartz/api/jobs
Content-Type: application/json

{
  "jobType": "QuartzBox.Sample.DemoJob",
  "name": "demo-manual",
  "group": "sample",
  "description": "手动建的任务",
  "data": { "message": "hello", "repeat": "3" },
  "schedule": { "kind": "cron", "cron": "0 0/5 * * * ?", "timeZone": "Asia/Shanghai" }
}
```

```json
{
  "job": "job:sample.demo-manual",
  "trigger": "trigger:sample.demo-manual-trigger",
  "durable": false,
  "nextFireTimeUtc": "2026-12-11T01:05:00+00:00"
}
```

- `jobType` 必须是**目录里的类型全名**，否则返回 400 并提示去 `JobCatalog` 登记——请求体改不动这一点。
- `data` 的值**全部是字符串**，后端按 schema 转换。
- 省略 `schedule` 时任务存为 durable（响应里 `durable: true`、`trigger: null`）。
- 名称已存在时返回 409，并提示改用 `PUT`。

改已有任务的参数用 `PUT /quartz/api/jobs`（只换 `JobDataMap`，身份与触发器不动；任务正在执行时返回 409）：

```json
{ "name": "demo-manual", "group": "sample", "data": { "message": "changed" } }
```

### 几个容易踩的点

1. **`Secret` 只影响输入框**。后端没有任何地方用它做脱敏，`JobDataMap` 里存的是明文。想避免泄漏到执行历史，键名要能命中历史采集的关键词（`password` / `secret` / `token` / `apikey` / `connectionstring` 等，见 `JobExecutionCapture`），否则就把秘密留在配置里、不要放进 `JobDataMap`。
2. **扫描的是整个程序集**，`internal` 类也会被扫到。可见性由「哪个程序集被传进 `ScanAssembly`」控制，不是 `public`。
3. **`ScanAssemblyContaining<T>()` 用的是 `typeof(T).Assembly`**，`T` 必须在目标程序集里，否则会扫错程序集。
4. **抽象类、接口、泛型定义**会被跳过，即使标了特性。
5. **`PUT` 对目录外的类型会降级**：任务只在代码里 `AddJob` 注册过时，参数按字符串原样写回（`QuartzBoxJobCreateEndpoints`）。
6. 特性只影响创建流程。代码里 `AddJob` / `ScheduleJob` 注册的任务**不需要**任何特性，也照常出现在任务列表与执行历史里。

相关端点：`GET /api/job-types`（目录）、`POST /api/jobs`（新建）、`PUT /api/jobs`（改参数）、`DELETE /api/jobs`（删除）。

---

## FreeSql 包

```bash
dotnet add package Sevencat.QuartzBox.Freesql --version 0.2.0
```

```csharp
var fsql = new FreeSqlBuilder()
    .UseConnectionString(DataType.Sqlite, "Data Source=quartzbox.db")
    .Build();

builder.Services.AddQuartzBoxFreeSql(
    fsql,
    ensureQuartzSchema: true,          // 用 AdoJobStore 时顺手把 QRTZ_* 表建好
    options => options.Title = "我的调度面板");

var app = builder.Build();
app.MapQuartzBox();
```

如果注册时 `IFreeSql` 还没有（例如交给容器创建，或连接串要等配置就绪），**不要传实例**，改用延迟重载：

```csharp
// 让容器建 IFreeSql（注册期完全不连数据库）
builder.Services.AddSingleton<IFreeSql>(sp => new FreeSqlBuilder()
    .UseConnectionString(DataType.Sqlite, sp.GetRequiredService<IConfiguration>()["Db"])
    .Build());

builder.Services.AddQuartzBoxFreeSql(
    ensureQuartzSchema: true,
    options => options.Title = "我的调度面板");

// 或者自己控制实例、不放进容器
builder.Services.AddQuartzBoxFreeSql(
    _ => new FreeSqlBuilder().UseConnectionString(DataType.Sqlite, conn).Build(),
    ensureQuartzSchema: true);
```

两种写法的区别只有「什么时候连数据库」：

| 传参 | 建表时机 | 适用 |
|---|---|---|
| `IFreeSql` 实例 | **注册期同步执行**，连不上立刻抛 | 实例已经建好 |
| 不传 / 传 `Func<IServiceProvider, IFreeSql>` | **宿主启动阶段**，由托管服务完成 | 实例由容器创建，或要延迟读配置 |

延迟路径下建表仍然**早于调度器启动**（建表服务注册在 `QuartzHostedService` 之前，启动顺序按注册顺序），所以「表不存在」的失败依然在启动阶段暴露，不会拖到第一个任务跑完。

- 历史表用 **CodeFirst** 自动建（表名固定 `quartz_box_execution`），任何 FreeSql provider 都行，具体 provider 包由使用方自选。
- **自动建 Quartz 表只支持 SQLite / MySQL / PostgreSQL**。其他 provider（SQL Server、Oracle、达梦等）会直接抛 `NotSupportedException`，请改用官方 `tables_*.sql` 脚本并把这个参数设为 `false`——它们的标识符大小写与类型映射各不相同，没实测过就不给一套可能错的 DDL。
- `ensureQuartzSchema: true` 会用 FreeSql CodeFirst 建 Quartz 自己的 11 张 `QRTZ_*` 表，**只建不删**：表已存在就完全不动，不会清数据。也可以继续用官方 SQL 脚本自己建，把这个参数保持 `false`。
- 不想自动建表时 `configureStore: store => store.SyncStructure = false`，然后自己跑建表 SQL。
- 容器里已经注册过 `IFreeSql` 时**以宿主的为准**，延迟重载不会覆盖它。

### 用 FreeSql 持久化 Quartz 任务（FreeSqlJobStore）

除了执行历史，Quartz 自己的任务、触发器、日历也能落 FreeSql。`FreeSqlJobStore` 是一个 `IJobStore` 实现，地位相当于内置的内存存储（`RAMJobStore`）与 `AdoJobStore`，但读写全部走 FreeSql 实体，复用同一套 `QRTZ_*` 表（首次初始化时自动建表，只建不删）：

```csharp
builder.Services.AddQuartzBoxFreeSql(
    fsql,
    ensureQuartzSchema: true,
    options =>
    {
        options.ConfigureQuartz = quartz =>
        {
            quartz.UseFreeSqlJobStore(store =>
            {
                store.MisfireThreshold = TimeSpan.FromSeconds(5);
            });
        };
    });
```

- 调度数据持久化到 `QRTZ_*` 表：重启后任务、触发器、日历、暂停组都还在；一次性触发器执行完会被清理。
- 时间列与 `AdoJobStore` 一致使用 UTC ticks；触发器类型判别符为 `SIMPLE` / `CRON` / `CAL_INT` / `DAILY_I` / `RECUR` / `BLOB`，子表字段映射与 AdoJobStore 保持一致。
- **单节点实现**（`Clustered == false`）：内部用异步信号量串行化操作，不参与 Quartz 集群心跳/行锁协议；启动时会清理上次异常退出遗留的 firing 记录并恢复被阻塞的触发器。
- 通过依赖注入创建，需要容器能解析 `IFreeSql`；`AddQuartzBoxFreeSql(fsql)` 与工厂/容器重载都会注册它。仅支持默认调度器（命名调度器由 `StdSchedulerFactory` 反射实例化，不走依赖注入）。
- 目前 SQLite 已做端到端验证；MySQL / PostgreSQL 沿用同一套表结构约定，运行期读写尚未在真实服务器上验证。

### PostgreSQL 的标识符必须是小写

Quartz 的 `PostgreSQLDelegate` 用**不带引号**的 SQL（`SELECT ... FROM QRTZ_LOCKS`），PostgreSQL 会把未引用的标识符折叠成小写，实际查找的是 `qrtz_locks`。所以 PG 上的表名和列名必须建成小写——建表时 `QuartzSchemaInitializer` 会自动处理：

- 打开 `CodeFirst.IsSyncStructureToLower`，让表名与列名都落成小写；
- 同步结束后恢复开关与表名（FreeSql 的实体元数据按类型共享，不还原会影响同进程的其他实例）。

MySQL 相反，官方脚本用大写 `QRTZ_JOB_DETAILS`，Linux 上表名区分大小写，所以保持大写。SQLite 两者皆可。

### 级联删除

Quartz 删触发器时只删 `QRTZ_TRIGGERS` 主表，四张子表（`SIMPLE` / `SIMPROP` / `CRON` / `BLOB`）靠数据库的 `ON DELETE CASCADE` 清。没有这一层，删触发器会留下孤儿子行，同名触发器重建时撞主键。

- **PostgreSQL / MySQL**：建 `ON DELETE CASCADE` 外键（与官方脚本一致），建前查 `information_schema` 避免重复。
- **SQLite**：外键要 `PRAGMA foreign_keys=ON` 才生效而 Quartz 不会开，改用等价的触发器。

时间列存 **Unix 毫秒**（`long`）而不是 `DATETIME`：SQLite / MySQL / SQL Server 的日期类型默认都不带毫秒，同一秒内多次触发会失去顺序。

---

## 访问控制

默认只允许**本机**访问（回环地址判定），远端请求一律拒绝。三种放开方式：

```csharp
builder.Services.AddQuartzBox(options =>
{
    // 1) 令牌：?token=、X-QuartzBox-Token 请求头、或 cookie
    options.DashboardToken = "s3cret";

    // 2) 只读：能看不能改
    options.ReadOnly = true;

    // 3) 接宿主已有的认证体系：整组端点要求通过该授权策略
    options.AuthorizationPolicy = "AdminOnly";
});
```

内置的 `IQuartzBoxAuthorizer`（回环/令牌判定）可以用宿主自己的实现覆盖。写操作会记审计（`IQuartzBoxAuditStore` 默认内存实现，可换成数据库版本）。

---

## 配置项

全部在 `QuartzBoxOptions` 上，**注册时立即读取**：`AddQuartzBox` 执行完后再改不会生效。

| 属性 | 默认 | 说明 |
|---|---|---|
| `PathBase` | `/quartz` | 页面与 API 的挂载前缀；页面在 `{PathBase}/`，API 在 `{PathBase}/api/*` |
| `Title` | `QuartzBox` | 导航栏与页面标题 |
| `DashboardToken` | `null` | 远端访问令牌；为空时只允许本机 |
| `ReadOnly` | `false` | 只读模式 |
| `AuthorizationPolicy` | `null` | 额外要求的 ASP.NET Core 授权策略名 |
| `RegisterHostedService` | `true` | 是否由 QuartzBox 注册 `QuartzHostedService` |
| `WaitForJobsToComplete` | `true` | 关停时等待运行中的任务结束 |
| `StartDelay` | `null` | 调度器启动前延迟 |
| `ConfigureQuartz` | `null` | 追加到宿主 Quartz 配置之后的委托（选 JobStore、序列化器等） |
| `JobCatalog` | 空 | 可在面板上创建的任务类型目录，用法见[从面板创建任务](#从面板创建任务任务目录) |
| `EnableExecutionHistory` | `true` | 是否采集执行历史 |
| `HistoryCapacity` | `10000` | 内存存储最多保留条数 |
| `HistoryRetention` | `7 天` | 保留时长；`null` 表示不按时间裁剪 |
| `HistoryBufferCapacity` | `1024` | 历史写队列容量，满了丢并计数 |
| `HistoryFlushInterval` | `500ms` | 历史批量落库间隔 |
| `HistorySweepInterval` | `10 分钟` | 清理过期数据的间隔 |
| `CaptureJobDataMap` | `false` | 是否保存 JobDataMap 快照（敏感键自动掩码） |
| `EnableJobLogs` | `true` | 是否采集任务日志 |
| `LogPersistence` | `None` | `ILogger` 旁路的入库策略；`All` 时连 `ILogger` 也入库 |
| `LogCapacityPerFiring` | `200` | 单次执行保留的日志条数 |
| `LogFiringCapacity` | `500` | 保留多少次执行的日志 |
| `LogRetention` | `7 天` | 日志保留时长 |
| `LogBufferCapacity` | `4096` | 日志写队列容量 |
| `LogFlushInterval` | `500ms` | 日志批量落库间隔 |
| `EnableJobProgress` | `true` | 是否采集任务进度 |
| `ProgressCapacity` | `1000` | 同时跟踪进度的 firing 上限 |

---

## HTTP API

页面用的就是这些端点，脚本/外部系统可以直接调。全部挂在 `{PathBase}/api` 下。

```
GET  /meta                    元信息（标题、版本、只读、历史是否启用）
GET  /overview                概览卡片
GET  /jobs  /jobs/detail      任务列表与详情
POST /jobs                    按类型新建任务
PUT  /jobs                    替换任务定义（改 JobDataMap 等）
POST /jobs/{pause,resume,trigger,interrupt,bulk}
DEL  /jobs                    删除任务
GET  /triggers  /triggers/detail
POST /triggers/{pause,resume,reset-error,bulk}
PUT  /triggers/reschedule     改触发器计划
DEL  /triggers
GET  /calendars  /calendars/detail
POST /calendars               新增或更新
DEL  /calendars
GET  /executions              分页 + 状态/任务/时间筛选
GET  /executions/{id}         详情（含 hasLogs、progress）
GET  /executions/{id}/logs    这次执行的日志
GET  /executions/{id}/stream  实时日志（SSE，任务运行中打开即可看到新日志）
GET  /executions/stats        统计（总数/成功/失败/平均/P95/连续失败）
GET  /running                 本节点正在执行的 firing（含 progress）
GET  /agenda                  未来触发安排
GET  /stats  /stats/jobs      图表数据
GET  /diagnostics/trigger     触发器状态自检
GET  /cron/preview            Cron 表达式预览
GET  /time-zones  /events  /actions
POST /scheduler/{start,standby,pause-all,resume-all,clear}
```

错误统一返回 `{ "error": "...", "detail": "..." }`，HTTP 状态码有意义（404 / 409 / 403）。不暴露 Shutdown：误操作会直接杀掉宿主进程。
注意 `/running` 与 Quartz 的 `GetCurrentlyExecutingJobs` 一样，只看得到**当前节点**。

---

## 实现说明

### Quartz 附加包是内置源码，不是依赖

`src/QuartzBox/Compat/` 下是 `Quartz.Extensions.DependencyInjection`、`Quartz.Extensions.Hosting`、`Quartz.Serialization.SystemTextJson` 的 v3.22.9 源码（Apache-2.0）。原因和具体改动见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

直接后果：

- **不要再引用** `Quartz.Extensions.DependencyInjection`、`Quartz.Extensions.Hosting`、`Quartz.AspNetCore` 或任何 `Quartz.Serialization.*` 包，会出现同名类型冲突。
- 数据库持久化用 `store.UseSystemTextJsonSerializer()`（内置实现），不需要 `Quartz.Serialization.Json`。
- 只面向 `net8.0`，源码里没有条件编译。

### 执行历史怎么保证不拖慢任务

监听器只把记录塞进有界队列（满了丢最旧的并计数），后台服务每 500ms 批量落库；关停时先停 Quartz 再停写队列，尾部记录不会丢。存储抛异常也只记一条警告，不影响任务本身。

### 日志与进度为什么是两套

日志回答「发生了什么」，要能事后查；进度回答「现在到哪了」，只在运行时有意义。所以日志落库、按 firing 归集、有容量与保留期；进度只留最新快照、结束即清理。

---

## 从源码构建

```bash
# 全量质量门禁：构建 + 测试 + 前端类型检查 + 前端构建
pwsh ./scripts/verify.ps1

# 再加打包（输出到 artifacts/packages/）
pwsh ./scripts/verify.ps1 -Pack
```

单独跑：

```bash
dotnet build QuartzBox.sln
dotnet test tests/QuartzBox.Tests
dotnet test tests/QuartzBox.Freesql.Tests

cd web && npm install && npm run typecheck && npm run build
```

前端构建会把单文件产物 `index.html.gz` 写回 `src/QuartzBox/WebUI/`，由 `csproj` 内嵌进程序集。**打包前必须先跑前端构建**，否则包里没有页面（Release 构建会给警告）。

当前产物约 634 KB / gzip 187 KB。Quasar 的样式是按需引入的（`web/src/styles/quasar.sass`），
新用到一个 Quasar 组件时要记得把它的 `.sass` 加进那个文件——漏加的后果是样式缺失而不是编译报错。
预算与维护规则见 [docs/dashboard-conventions.md](docs/dashboard-conventions.md)。

示例：

| 示例 | 内容 |
|---|---|
| [`samples/QuartzBox.Sample`](samples/QuartzBox.Sample) | Web 宿主 + Dashboard + 日志 + 进度 |
| [`samples/QuartzBox.Sample.Worker`](samples/QuartzBox.Sample.Worker) | 纯后台服务，无面板，执行历史落 SQLite |
| [`samples/QuartzBox.Sample.SqliteStore`](samples/QuartzBox.Sample.SqliteStore) | `IJobExecutionStore` 的完整参考实现 |

包图标由 `scripts/make-icon.ps1` 生成（`assets/icon.png`），手写 PNG 编码，不依赖 `System.Drawing`，可在没有桌面组件的 CI 里跑。

### 验证打出来的包

`verify.ps1 -Pack` 除了打包，还会检查两件事：图标与 README 真的进了包；两个程序集里真的嵌了
`QuartzBox.WebUI.index.html.gz`（页面是编译进 DLL 的嵌入资源，不在包的文件清单里，所以只能查程序集）。

想再确认「装到别人的工程里能跑」，可以临时建一个空工程，用一份只指向 `artifacts/packages` 的 `NuGet.config`
引用本地包，启动后打开 `/quartz/` 看页面、`/quartz/api/meta` 看元信息。这一步能暴露「包能装但页面 404」
「依赖漏声明」这类只在消费者侧才出现的问题。

### CI

`.github/workflows/ci.yml` 按这个顺序跑：前端构建 → 校验内嵌资源 → `dotnet build`(Release) → 两个测试工程 → 打包 → 校验包内容 → 上传 nupkg。

---

## 许可证

MIT，见 [LICENSE](LICENSE)。内置的 Quartz.NET 源码为 Apache-2.0，见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
