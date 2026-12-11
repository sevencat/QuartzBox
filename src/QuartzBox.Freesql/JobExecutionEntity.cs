namespace QuartzBox.Freesql;

using FreeSql.DataAnnotations;

/// <summary>
/// 执行历史的数据库实体。CodeFirst 会据此自动建表。
/// </summary>
/// <remarks>
/// <para>
/// <b>时间为什么存 Unix 毫秒而不是 DATETIME</b>：SQLite 的 provider 会把
/// <see cref="DateTime"/> 格式化成秒级精度（实测 <c>2026-12-11 02:00:03</c>），
/// MySQL 的 <c>DATETIME</c> 与 SQL Server 的 <c>datetime</c> 默认也无毫秒。
/// 执行历史里同一秒内多次触发很常见，秒级精度会让排序错乱。
/// 用 <see cref="long"/> 存 Unix 毫秒在所有 provider 上都是精确且可比较的。
/// </para>
/// <para>
/// <b>状态为什么存字符串</b>：枚举数值会随代码调整而漂移，字符串在库里可直接读懂，
/// 换 provider 也不会出现「枚举值被写成 0」这类问题。
/// </para>
/// <para>
/// 表名固定为 <c>quartz_box_execution</c>，不做配置：FreeSql 的实体映射按类型注册在
/// <c>IFreeSql</c> 上，运行时改表名会和特性声明的优先级打架，反而容易错位。
/// 索引名里的 <c>{TableName}</c> 是 FreeSql 的占位符，会替换成实际表名。
/// </para>
/// </remarks>
[Table(Name = "quartz_box_execution")]
[Index("ix_qbx_{TableName}_started", nameof(StartedAtUtc), false)]
[Index("ix_qbx_{TableName}_job", nameof(JobGroup) + ", " + nameof(JobName) + ", " + nameof(StartedAtUtc), false)]
[Index("ix_qbx_{TableName}_status", nameof(Status) + ", " + nameof(StartedAtUtc), false)]
public sealed class JobExecutionEntity
{
    /// <summary>主键，等于 Quartz 的 FireInstanceId；同一次执行先写 Running 再写终态，靠它 upsert。</summary>
    [Column(IsPrimary = true, StringLength = 64)]
    public string Id { get; set; } = string.Empty;

    /// <summary>调度器名称。</summary>
    [Column(StringLength = 128, IsNullable = true)]
    public string? SchedulerName { get; set; }

    /// <summary>Quartz 实例 id，集群中用于区分节点。</summary>
    [Column(StringLength = 128, IsNullable = true)]
    public string? InstanceId { get; set; }

    /// <summary>任务名称。</summary>
    [Column(StringLength = 256, IsNullable = false)]
    public string JobName { get; set; } = string.Empty;

    /// <summary>任务分组。</summary>
    [Column(StringLength = 256, IsNullable = false)]
    public string JobGroup { get; set; } = string.Empty;

    /// <summary>任务类型全名。</summary>
    [Column(StringLength = 512, IsNullable = true)]
    public string? JobType { get; set; }

    /// <summary>触发器名称。</summary>
    [Column(StringLength = 256, IsNullable = true)]
    public string? TriggerName { get; set; }

    /// <summary>触发器分组。</summary>
    [Column(StringLength = 256, IsNullable = true)]
    public string? TriggerGroup { get; set; }

    /// <summary>触发器类型全名。</summary>
    [Column(StringLength = 512, IsNullable = true)]
    public string? TriggerType { get; set; }

    /// <summary>计划触发时间（Unix 毫秒，UTC）。</summary>
    [Column(IsNullable = true)]
    public long? ScheduledFireTimeUtc { get; set; }

    /// <summary>实际触发时间（Unix 毫秒，UTC）。</summary>
    [Column(IsNullable = true)]
    public long? FireTimeUtc { get; set; }

    /// <summary>本次执行开始时间（Unix 毫秒，UTC）。</summary>
    [Column(IsNullable = false)]
    public long StartedAtUtc { get; set; }

    /// <summary>本次执行结束时间（Unix 毫秒，UTC）；运行中为空。</summary>
    [Column(IsNullable = true)]
    public long? FinishedAtUtc { get; set; }

    /// <summary>耗时（毫秒）；运行中为空。</summary>
    [Column(IsNullable = true)]
    public double? DurationMs { get; set; }

    /// <summary>状态，取 <c>JobExecutionStatus</c> 的名称（Running/Succeeded/Failed/Cancelled/Vetoed/Misfired）。</summary>
    [Column(StringLength = 32, IsNullable = false)]
    public string Status { get; set; } = nameof(JobExecutionStatus.Running);

    /// <summary>是否因故障恢复而重新执行。</summary>
    [Column(IsNullable = false)]
    public bool Recovering { get; set; }

    /// <summary>重试次数。</summary>
    [Column(IsNullable = false)]
    public int RefireCount { get; set; }

    /// <summary>任务设置的 context.Result。</summary>
    [Column(IsNullable = true, StringLength = -1)]
    public string? Result { get; set; }

    /// <summary>异常类型全名。</summary>
    [Column(StringLength = 512, IsNullable = true)]
    public string? ExceptionType { get; set; }

    /// <summary>异常消息。</summary>
    [Column(IsNullable = true, StringLength = -1)]
    public string? ExceptionMessage { get; set; }

    /// <summary>异常堆栈。</summary>
    [Column(IsNullable = true, StringLength = -1)]
    public string? ExceptionStackTrace { get; set; }

    /// <summary>JobDataMap 快照（JSON）；未采集时为空。</summary>
    [Column(IsNullable = true, StringLength = -1)]
    public string? JobDataMapJson { get; set; }
}
