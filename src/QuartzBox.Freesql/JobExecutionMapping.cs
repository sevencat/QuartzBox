namespace QuartzBox.Freesql;

using System.Text.Json;

/// <summary>实体与领域对象之间的转换。</summary>
/// <remarks>
/// 单独抽出来便于测试：转换逻辑出错时，落库的数据会「看起来对、读出来错」，很难从接口层发现。
/// </remarks>
internal static class JobExecutionMapping
{
    /// <summary>Unix 纪元。</summary>
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    /// <summary>领域对象 → 实体。</summary>
    internal static JobExecutionEntity ToEntity(JobExecutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        return new JobExecutionEntity
        {
            Id = record.Id,
            SchedulerName = record.SchedulerName,
            InstanceId = record.InstanceId,
            JobName = record.JobName,
            JobGroup = record.JobGroup,
            JobType = record.JobType,
            TriggerName = record.TriggerName,
            TriggerGroup = record.TriggerGroup,
            TriggerType = record.TriggerType,
            ScheduledFireTimeUtc = ToMilliseconds(record.ScheduledFireTimeUtc),
            FireTimeUtc = ToMilliseconds(record.FireTimeUtc),
            StartedAtUtc = ToMilliseconds(record.StartedAtUtc)!.Value,
            FinishedAtUtc = ToMilliseconds(record.FinishedAtUtc),
            DurationMs = record.Duration?.TotalMilliseconds,
            Status = record.Status.ToString(),
            Recovering = record.Recovering,
            RefireCount = record.RefireCount,
            Result = record.Result,
            ExceptionType = record.ExceptionType,
            ExceptionMessage = record.ExceptionMessage,
            ExceptionStackTrace = record.ExceptionStackTrace,
            // 用与 Dashboard 相同的序列化配置，保证落库形状与接口输出一致。
            JobDataMapJson = record.JobDataMap is null
                ? null
                : JsonSerializer.Serialize(record.JobDataMap, JobExecutionJson.Options),
        };
    }

    /// <summary>实体 → 领域对象。</summary>
    internal static JobExecutionRecord ToRecord(JobExecutionEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return new JobExecutionRecord
        {
            Id = entity.Id,
            SchedulerName = entity.SchedulerName,
            InstanceId = entity.InstanceId,
            JobName = entity.JobName,
            JobGroup = entity.JobGroup,
            JobType = entity.JobType,
            TriggerName = entity.TriggerName,
            TriggerGroup = entity.TriggerGroup,
            TriggerType = entity.TriggerType,
            ScheduledFireTimeUtc = FromMilliseconds(entity.ScheduledFireTimeUtc),
            FireTimeUtc = FromMilliseconds(entity.FireTimeUtc),
            StartedAtUtc = FromMilliseconds(entity.StartedAtUtc)!.Value,
            FinishedAtUtc = FromMilliseconds(entity.FinishedAtUtc),
            Duration = entity.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            Status = Enum.TryParse<JobExecutionStatus>(entity.Status, ignoreCase: true, out var status)
                ? status
                : JobExecutionStatus.Running,
            Recovering = entity.Recovering,
            RefireCount = entity.RefireCount,
            Result = entity.Result,
            ExceptionType = entity.ExceptionType,
            ExceptionMessage = entity.ExceptionMessage,
            ExceptionStackTrace = entity.ExceptionStackTrace,
            JobDataMap = DeserializeMap(entity.JobDataMapJson),
        };
    }

    /// <summary>转成 Unix 毫秒（UTC）。</summary>
    internal static long? ToMilliseconds(DateTimeOffset? value) =>
        value is null ? null : value.Value.ToUniversalTime().ToUnixTimeMilliseconds();

    /// <summary>从 Unix 毫秒读回带零偏移的时间。</summary>
    internal static DateTimeOffset? FromMilliseconds(long? value) =>
        value is null ? null : Epoch.AddMilliseconds(value.Value);

    private static IReadOnlyDictionary<string, string>? DeserializeMap(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JobExecutionJson.Options);
        }
        catch (JsonException)
        {
            // 手工改过库或旧格式：不让一条坏数据把整个查询打挂。
            return null;
        }
    }
}
