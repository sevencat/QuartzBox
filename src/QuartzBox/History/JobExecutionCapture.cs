namespace QuartzBox;

using System.Globalization;
using System.Text;

using Quartz;

/// <summary>
/// 执行历史的采集规则：状态判定、异常提取、JobDataMap 脱敏与截断。
/// 一律按 UTC 记录，敏感字段不落库。
/// </summary>
internal static class JobExecutionCapture
{
    /// <summary>敏感键名包含这些片段时，值被替换成掩码。</summary>
    private static readonly string[] SensitiveHints =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "api_key",
        "credential", "privatekey", "private_key", "connectionstring", "connection_string",
    ];

    private const string Mask = "***";
    private const int MaxValueLength = 512;
    private const int MaxStackTraceLength = 8 * 1024;
    private const int MaxMessageLength = 2 * 1024;

    /// <summary>由执行上下文构造一条“运行中”的记录。</summary>
    internal static JobExecutionRecord CreateRunning(
        IJobExecutionContext context,
        string? schedulerName,
        bool captureJobDataMap)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new JobExecutionRecord
        {
            Id = context.FireInstanceId,
            SchedulerName = schedulerName,
            InstanceId = SafeSchedulerId(context),
            JobName = context.JobDetail.Key.Name,
            JobGroup = context.JobDetail.Key.Group,
            JobType = context.JobDetail.JobType.FullName,
            TriggerName = context.Trigger.Key.Name,
            TriggerGroup = context.Trigger.Key.Group,
            TriggerType = context.Trigger.GetType().FullName,
            ScheduledFireTimeUtc = context.ScheduledFireTimeUtc,
            FireTimeUtc = context.FireTimeUtc,
            StartedAtUtc = DateTimeOffset.UtcNow,
            Status = JobExecutionStatus.Running,
            Recovering = context.Recovering,
            RefireCount = context.RefireCount,
            JobDataMap = captureJobDataMap ? Snapshot(context.MergedJobDataMap) : null,
        };
    }

    /// <summary>由执行上下文与异常构造终态记录；主键与 <see cref="CreateRunning"/> 相同，因此是 upsert。</summary>
    internal static JobExecutionRecord CreateFinished(
        IJobExecutionContext context,
        JobExecutionException? jobException,
        string? schedulerName,
        bool captureJobDataMap)
    {
        ArgumentNullException.ThrowIfNull(context);

        var running = CreateRunning(context, schedulerName, captureJobDataMap);
        var status = DetermineStatus(context, jobException, out var root);

        return running with
        {
            Status = status,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            Duration = context.JobRunTime,
            Result = SafeResult(context.Result),
            ExceptionType = root?.GetType().FullName,
            ExceptionMessage = Truncate(root?.Message, MaxMessageLength),
            ExceptionStackTrace = Truncate(root?.StackTrace, MaxStackTraceLength),
        };
    }

    /// <summary>被触发器监听器否决时只有“未执行”这一条记录。</summary>
    internal static JobExecutionRecord CreateVetoed(
        ITrigger trigger,
        IJobExecutionContext context,
        string? schedulerName)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(context);

        return new JobExecutionRecord
        {
            Id = context.FireInstanceId,
            SchedulerName = schedulerName,
            InstanceId = SafeSchedulerId(context),
            JobName = context.JobDetail.Key.Name,
            JobGroup = context.JobDetail.Key.Group,
            JobType = context.JobDetail.JobType.FullName,
            TriggerName = trigger.Key.Name,
            TriggerGroup = trigger.Key.Group,
            TriggerType = trigger.GetType().FullName,
            ScheduledFireTimeUtc = context.ScheduledFireTimeUtc,
            FireTimeUtc = context.FireTimeUtc,
            StartedAtUtc = DateTimeOffset.UtcNow,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            Duration = TimeSpan.Zero,
            Status = JobExecutionStatus.Vetoed,
        };
    }

    /// <summary>misfire 没有执行上下文，只能记录触发器与任务 key。</summary>
    internal static JobExecutionRecord CreateMisfired(ITrigger trigger, string? schedulerName)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        var now = DateTimeOffset.UtcNow;

        return new JobExecutionRecord
        {
            // misfire 不占用 FireInstanceId，用独立前缀避免与外层执行记录冲突。
            Id = $"misfire:{Guid.NewGuid():N}",
            SchedulerName = schedulerName,
            JobName = trigger.JobKey.Name,
            JobGroup = trigger.JobKey.Group,
            TriggerName = trigger.Key.Name,
            TriggerGroup = trigger.Key.Group,
            TriggerType = trigger.GetType().FullName,
            ScheduledFireTimeUtc = trigger.GetNextFireTimeUtc(),
            StartedAtUtc = now,
            FinishedAtUtc = now,
            Duration = TimeSpan.Zero,
            Status = JobExecutionStatus.Misfired,
        };
    }

    private static JobExecutionStatus DetermineStatus(
        IJobExecutionContext context,
        JobExecutionException? jobException,
        out Exception? rootException)
    {
        rootException = Unwrap(jobException);

        if (jobException is null)
        {
            // 作业正常返回，但可能是在取消请求之后返回的。
            return context.CancellationToken.IsCancellationRequested
                ? JobExecutionStatus.Cancelled
                : JobExecutionStatus.Succeeded;
        }

        if (rootException is OperationCanceledException || context.CancellationToken.IsCancellationRequested)
        {
            return JobExecutionStatus.Cancelled;
        }

        return JobExecutionStatus.Failed;
    }

    /// <summary>Quartz 把任务抛出的异常包在 <see cref="JobExecutionException"/> 里，这里取最内层。</summary>
    private static Exception? Unwrap(JobExecutionException? jobException)
    {
        if (jobException is null)
        {
            return null;
        }

        var current = (Exception) jobException;
        while (current.InnerException is { } inner)
        {
            current = inner;
        }

        return current;
    }

    /// <summary>
    /// 拷贝 JobDataMap 并按敏感键名脱敏、按长度截断。
    /// </summary>
    internal static IReadOnlyDictionary<string, string> Snapshot(JobDataMap map)
    {
        var snapshot = new Dictionary<string, string>(map.Count, StringComparer.Ordinal);

        foreach (var pair in map)
        {
            snapshot[pair.Key] = IsSensitive(pair.Key) ? Mask : Format(pair.Value);
        }

        return snapshot;
    }

    private static bool IsSensitive(string key)
    {
        foreach (var hint in SensitiveHints)
        {
            if (key.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Format(object? value) => value switch
    {
        null => string.Empty,
        string text => Truncate(text, MaxValueLength) ?? string.Empty,
        byte[] bytes => $"<binary {bytes.Length} bytes>",
        IFormattable formattable => Truncate(formattable.ToString(null, CultureInfo.InvariantCulture), MaxValueLength) ?? string.Empty,
        _ => Truncate(value.ToString(), MaxValueLength) ?? string.Empty,
    };

    private static string? SafeResult(object? result) => result is null
        ? null
        : Truncate(Format(result), MaxValueLength);

    private static string? SafeSchedulerId(IJobExecutionContext context)
    {
        try
        {
            return context.Scheduler.SchedulerInstanceId;
        }
        catch (Exception)
        {
            // 某些执行上下文实现不提供 scheduler；取不到就不记。
            return null;
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        var builder = new StringBuilder(maxLength + 16);
        builder.Append(value, 0, maxLength);
        builder.Append("… (truncated)");
        return builder.ToString();
    }
}
