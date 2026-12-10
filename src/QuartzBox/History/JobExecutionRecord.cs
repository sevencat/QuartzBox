namespace QuartzBox;

/// <summary>
/// 一次任务执行的记录。<see cref="Id"/> 与 Quartz 的 <c>FireInstanceId</c> 相同，
/// 因此“开始”与“结束”两次写入会以 upsert 落到同一行。
/// </summary>
/// <remarks>
/// 时间是 UTC。所有字符串字段都可能为 <see langword="null"/>，外部存储实现应按可空列处理。
/// </remarks>
public sealed record JobExecutionRecord
{
    /// <summary>记录主键，等于 Quartz 的 FireInstanceId。</summary>
    public required string Id { get; init; }

    /// <summary>调度器名称（<c>quartz.scheduler.instanceName</c>）。</summary>
    public string? SchedulerName { get; init; }

    /// <summary>Quartz 实例 id；集群中用于区分节点。</summary>
    public string? InstanceId { get; init; }

    /// <summary>任务名称。</summary>
    public required string JobName { get; init; }

    /// <summary>任务分组。</summary>
    public required string JobGroup { get; init; }

    /// <summary>任务类型的完整名称。</summary>
    public string? JobType { get; init; }

    /// <summary>触发器名称；misfire 记录没有关联执行，但仍有触发器。</summary>
    public string? TriggerName { get; init; }

    /// <summary>触发器分组。</summary>
    public string? TriggerGroup { get; init; }

    /// <summary>触发器类型的完整名称。</summary>
    public string? TriggerType { get; init; }

    /// <summary>计划触发时间。</summary>
    public DateTimeOffset? ScheduledFireTimeUtc { get; init; }

    /// <summary>实际触发时间。</summary>
    public DateTimeOffset? FireTimeUtc { get; init; }

    /// <summary>本次执行开始时间。</summary>
    public DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>本次执行结束时间；运行中为 <see langword="null"/>。</summary>
    public DateTimeOffset? FinishedAtUtc { get; init; }

    /// <summary>耗时；运行中为 <see langword="null"/>。</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>状态。</summary>
    public JobExecutionStatus Status { get; init; } = JobExecutionStatus.Running;

    /// <summary>是否因故障恢复而重新执行。</summary>
    public bool Recovering { get; init; }

    /// <summary>重试次数（Quartz 的 RefireCount）。</summary>
    public int RefireCount { get; init; }

    /// <summary>任务设置的 <c>context.Result</c>，转成字符串。</summary>
    public string? Result { get; init; }

    /// <summary>异常类型全名。</summary>
    public string? ExceptionType { get; init; }

    /// <summary>异常消息。</summary>
    public string? ExceptionMessage { get; init; }

    /// <summary>异常堆栈（已按上限截断）。</summary>
    public string? ExceptionStackTrace { get; init; }

    /// <summary>执行时的 JobDataMap 快照（已脱敏）。为 <see langword="null"/> 表示未采集。</summary>
    public IReadOnlyDictionary<string, string>? JobDataMap { get; init; }

    /// <summary>标记为已结束。</summary>
    public bool IsFinished => Status != JobExecutionStatus.Running;
}
