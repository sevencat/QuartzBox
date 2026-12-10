namespace QuartzBox.Hosting;

using Microsoft.Extensions.Logging;

using Quartz;

/// <summary>
/// 把调度器的生命周期与调度数据变更写入 <see cref="IQuartzBoxEventLog"/>，
/// 供 Dashboard 的概览/审计页面展示。任何异常都在这里吞掉，不能影响调度器本身。
/// </summary>
internal sealed class QuartzBoxSchedulerListener : ISchedulerListener
{
    private readonly IQuartzBoxEventLog eventLog;
    private readonly ILogger<QuartzBoxSchedulerListener> logger;

    public QuartzBoxSchedulerListener(IQuartzBoxEventLog eventLog, ILogger<QuartzBoxSchedulerListener> logger)
    {
        this.eventLog = eventLog;
        this.logger = logger;
    }

    public Task SchedulerStarting(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulerStarting);

    public Task SchedulerStarted(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulerStarted);

    public Task SchedulerInStandbyMode(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulerInStandby);

    public Task SchedulerShuttingdown(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulerShuttingDown);

    public Task SchedulerShutdown(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulerShutdown);

    public Task SchedulerError(string msg, SchedulerException cause, CancellationToken cancellationToken = default)
    {
        // 错误单独写日志，方便宿主在自己的日志里一眼看到。
        logger.LogError(cause, "Quartz scheduler error: {Message}", msg);
        return RecordAsync(QuartzBoxEventKind.SchedulerError, message: msg);
    }

    public Task JobScheduled(ITrigger trigger, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobScheduled, Subject("trigger", trigger.Key), Subject("job", trigger.JobKey));

    public Task JobUnscheduled(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobUnscheduled, Subject("trigger", triggerKey));

    public Task TriggerFinalized(ITrigger trigger, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.TriggerFinalized, Subject("trigger", trigger.Key));

    public Task TriggerPaused(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.TriggerPaused, Subject("trigger", triggerKey));

    public Task TriggersPaused(string? triggerGroup, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.TriggerPaused, Group("triggers", triggerGroup));

    public Task TriggerResumed(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.TriggerResumed, Subject("trigger", triggerKey));

    public Task TriggersResumed(string? triggerGroup, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.TriggerResumed, Group("triggers", triggerGroup));

    public Task JobAdded(IJobDetail jobDetail, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobAdded, Subject("job", jobDetail.Key));

    public Task JobDeleted(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobDeleted, Subject("job", jobKey));

    public Task JobPaused(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobPaused, Subject("job", jobKey));

    public Task JobInterrupted(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobInterrupted, Subject("job", jobKey));

    public Task JobsPaused(string jobGroup, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobPaused, Group("jobs", jobGroup));

    public Task JobResumed(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobResumed, Subject("job", jobKey));

    public Task JobsResumed(string jobGroup, CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.JobResumed, Group("jobs", jobGroup));

    public Task SchedulingDataCleared(CancellationToken cancellationToken = default) =>
        RecordAsync(QuartzBoxEventKind.SchedulingDataCleared);

    private Task RecordAsync(QuartzBoxEventKind kind, string? subject = null, string? message = null)
    {
        try
        {
            eventLog.Append(new QuartzBoxEvent(DateTimeOffset.UtcNow, kind, subject, message));
        }
        catch (Exception exception)
        {
            // 事件日志是附加功能：它坏了也不能让调度器的回调抛出去。
            logger.LogDebug(exception, "Failed to append QuartzBox event {Kind}.", kind);
        }

        return Task.CompletedTask;
    }

    private static string Subject(string kind, JobKey key) => $"{kind}:{key.Group}/{key.Name}";

    private static string Subject(string kind, TriggerKey key) => $"{kind}:{key.Group}/{key.Name}";

    private static string? Group(string kind, string? group) =>
        string.IsNullOrEmpty(group) ? null : $"{kind}:{group}";
}
