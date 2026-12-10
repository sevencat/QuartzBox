namespace QuartzBox;

/// <summary>QuartzBox 记录的活动类型。</summary>
public enum QuartzBoxEventKind
{
    /// <summary>调度器开始启动。</summary>
    SchedulerStarting,

    /// <summary>调度器已启动。</summary>
    SchedulerStarted,

    /// <summary>调度器进入待机（standby）。</summary>
    SchedulerInStandby,

    /// <summary>调度器开始关停。</summary>
    SchedulerShuttingDown,

    /// <summary>调度器已关停。</summary>
    SchedulerShutdown,

    /// <summary>调度器内部错误。</summary>
    SchedulerError,

    /// <summary>任务被调度。</summary>
    JobScheduled,

    /// <summary>触发器的任务被取消调度（关联触发器被移除）。</summary>
    JobUnscheduled,

    /// <summary>任务被添加。</summary>
    JobAdded,

    /// <summary>任务被删除。</summary>
    JobDeleted,

    /// <summary>任务被暂停。</summary>
    JobPaused,

    /// <summary>任务被恢复。</summary>
    JobResumed,

    /// <summary>任务被执行中断。</summary>
    JobInterrupted,

    /// <summary>触发器不再触发（finalized）。</summary>
    TriggerFinalized,

    /// <summary>触发器被暂停。</summary>
    TriggerPaused,

    /// <summary>触发器被恢复。</summary>
    TriggerResumed,

    /// <summary>全部调度数据被清空。</summary>
    SchedulingDataCleared,
}

/// <summary>一条 QuartzBox 活动记录。时间一律为 UTC。</summary>
/// <param name="Timestamp">事件发生时间（UTC）。</param>
/// <param name="Kind">事件类型。</param>
/// <param name="Subject">涉及的对象，例如 <c>job:group/name</c> 或 <c>trigger:group/name</c>；无对象时为 <see langword="null"/>。</param>
/// <param name="Message">补充说明；没有时为 <see langword="null"/>。</param>
public sealed record QuartzBoxEvent(
    DateTimeOffset Timestamp,
    QuartzBoxEventKind Kind,
    string? Subject = null,
    string? Message = null);

/// <summary>
/// 调度器活动的只读视图，供 Dashboard 的概览/审计页面展示。
/// 默认实现是进程内环形缓冲，重启即清空；不参与任务执行结果的历史持久化。
/// </summary>
public interface IQuartzBoxEventLog
{
    /// <summary>追加一条事件。实现必须是线程安全的。</summary>
    /// <param name="boxEvent">事件。</param>
    void Append(QuartzBoxEvent boxEvent);

    /// <summary>按时间倒序（最新在前）返回最近的至多 <paramref name="count"/> 条事件。</summary>
    /// <param name="count">条数上限；小于 1 时返回空集合。</param>
    IReadOnlyList<QuartzBoxEvent> Recent(int count = 100);
}
