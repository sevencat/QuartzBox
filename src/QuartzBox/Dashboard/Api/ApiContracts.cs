namespace QuartzBox;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>只读 API 用到的 DTO。</summary>
internal static class ApiContracts
{
    /// <summary>任务列表项。</summary>
    internal sealed record JobSummary(
        string Name,
        string Group,
        string? Description,
        string JobType,
        bool Durable,
        bool ConcurrentExecutionDisallowed,
        bool PersistJobDataAfterExecution,
        bool RequestsRecovery,
        int TriggerCount,
        DateTimeOffset? NextFireTimeUtc);

    /// <summary>任务详情。</summary>
    internal sealed record JobDetailDto(
        string Name,
        string Group,
        string? Description,
        string JobType,
        bool Durable,
        bool ConcurrentExecutionDisallowed,
        bool PersistJobDataAfterExecution,
        bool RequestsRecovery,
        IReadOnlyDictionary<string, string> JobDataMap,
        IReadOnlyList<TriggerSummary> Triggers,
        PauseReason? PauseReason);

    /// <summary>触发器列表项。</summary>
    internal sealed record TriggerSummary(
        string Name,
        string Group,
        string JobName,
        string JobGroup,
        string TriggerType,
        string Schedule,
        string? CronExpression,
        string State,
        DateTimeOffset StartTimeUtc,
        DateTimeOffset? EndTimeUtc,
        DateTimeOffset? NextFireTimeUtc,
        DateTimeOffset? PreviousFireTimeUtc,
        DateTimeOffset? FinalFireTimeUtc,
        int Priority,
        string? CalendarName,
        int MisfireInstruction,
        string? Description,
        PauseReason? PauseReason);

    /// <summary>触发器详情。</summary>
    internal sealed record TriggerDetailDto(
        TriggerSummary Trigger,
        IReadOnlyDictionary<string, string> JobDataMap,
        bool IsJobGroupPaused,
        bool IsTriggerGroupPaused,
        IReadOnlyList<DateTimeOffset> UpcomingFireTimes);

    /// <summary>日历列表项。</summary>
    internal sealed record CalendarSummary(string Name, string CalendarType, string? Description, int UsedByTriggerCount);

    /// <summary>
    /// 日历详情。除基本字段外还带可编辑内容（<see cref="Dates"/> / <see cref="Weekdays"/> /
    /// <see cref="Days"/> / <see cref="Cron"/>），前端据此渲染编辑表单。
    /// </summary>
    internal sealed record CalendarDetailDto(
        string Name,
        string CalendarType,
        string Kind,
        string? Description,
        string? TimeZone,
        IReadOnlyList<string> Dates,
        IReadOnlyList<string> Weekdays,
        IReadOnlyList<int> Days,
        string? Cron,
        IReadOnlyList<string> UsedByTriggers);

    /// <summary>运行中任务的进度快照。与 <see cref="JobProgressSnapshot"/> 的区别是不带 firing id（外层已有）。</summary>
    internal sealed record ProgressInfo(double Percent, string? Message, DateTimeOffset UpdatedAtUtc);

    /// <summary>运行中的 firing。</summary>
    internal sealed record RunningFiring(
        string FireInstanceId,
        string JobName,
        string JobGroup,
        string JobType,
        string TriggerName,
        string TriggerGroup,
        DateTimeOffset FireTimeUtc,
        DateTimeOffset? ScheduledFireTimeUtc,
        double ElapsedSeconds,
        int RefireCount,
        bool Recovering,
        ProgressInfo? Progress);

    /// <summary>执行历史列表项。</summary>
    internal sealed record ExecutionListItem(
        string Id,
        string JobName,
        string JobGroup,
        string? JobType,
        string? TriggerName,
        string? TriggerGroup,
        string Status,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? FinishedAtUtc,
        double? DurationMs,
        string? ExceptionType,
        string? ExceptionMessage);

    /// <summary>任务类型目录项。</summary>
    internal sealed record JobTypeInfo(string Type, string Name, string Group, string? Description);

    /// <summary>概览里的直方图。</summary>
    internal sealed record TriggerStateHistogram(int Normal, int Paused, int Blocked, int Error, int Complete, bool Truncated);

    /// <summary>按小时的成功/失败计数。</summary>
    internal sealed record HourlyExecutionCount(DateTimeOffset HourUtc, int Succeeded, int Failed);

    /// <summary>需要关注的项目。</summary>
    internal sealed record AttentionItem(string Kind, string Severity, string Subject, string Message);

    /// <summary>一次性返回给前端的调度器快照。</summary>
    internal sealed record OverviewDto(
        string SchedulerName,
        string InstanceId,
        bool Started,
        bool Standby,
        bool Shutdown,
        bool PersistentStore,
        bool Clustered,
        string Version,
        DateTimeOffset? RunningSinceUtc,
        int JobsExecuted,
        int JobCount,
        int TriggerCount,
        int RunningCount,
        bool ReadOnly,
        TriggerStateHistogram TriggerStates,
        IReadOnlyList<HourlyExecutionCount> Last24Hours,
        IReadOnlyList<AttentionItem> NeedsAttention,
        HistoryMetricsDto? History);
}

/// <summary>历史采集计数。</summary>
internal sealed record HistoryMetricsDto(int BufferCapacity, long Enqueued, long Dropped, long Flushed, long Failed);

/// <summary>列表分页与筛选参数。</summary>
internal sealed record ListQuery
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = DefaultPageSize;

    public string? Group { get; init; }

    public string? Name { get; init; }

    /// <summary>名称匹配方式：<c>equals</c> / <c>starts</c> / <c>contains</c> / <c>ends</c>。</summary>
    public string Match { get; init; } = "contains";

    public bool Desc { get; init; }

    public (int Page, int PageSize) Normalize() => (Math.Max(1, Page), Math.Clamp(PageSize, 1, MaxPageSize));

    /// <summary>名称是否匹配。组名始终精确比较（组是调度语义的一部分）。</summary>
    public bool MatchesName(string candidate)
    {
        if (string.IsNullOrEmpty(Name))
        {
            return true;
        }

        return Match switch
        {
            "equals" => string.Equals(candidate, Name, StringComparison.Ordinal),
            "starts" => candidate.StartsWith(Name, StringComparison.OrdinalIgnoreCase),
            "ends" => candidate.EndsWith(Name, StringComparison.OrdinalIgnoreCase),
            _ => candidate.Contains(Name, StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>组名是否匹配。</summary>
    public bool MatchesGroup(string candidate) =>
        string.IsNullOrEmpty(Group) || string.Equals(candidate, Group, StringComparison.Ordinal);
}

/// <summary>调度器访问与 Key 解析的公共辅助。</summary>
internal static class SchedulerQuery
{
    internal const int MaxHistogramTriggers = 2000;
    internal const int MaxUpcomingPreview = 5;

    internal static async Task<IScheduler> GetSchedulerAsync(HttpContext http, CancellationToken cancellationToken) =>
        await http.RequestServices
            .GetRequiredService<ISchedulerFactory>()
            .GetScheduler(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>从查询串读取分页与筛选参数。</summary>
    internal static ListQuery ReadListQuery(HttpContext http)
    {
        var query = http.Request.Query;

        return new ListQuery
        {
            Page = ParseInt(query["page"], 1),
            PageSize = ParseInt(query["pageSize"], ListQuery.DefaultPageSize),
            Group = TrimOrNull(query["group"]),
            Name = TrimOrNull(query["name"]),
            Match = (TrimOrNull(query["match"]) ?? "contains").ToLowerInvariant(),
            Desc = string.Equals(query["desc"].ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
    }

    internal static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    internal static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>读取某个目标的暂停原因。</summary>
    internal static PauseReason? FindPauseReason(HttpContext http, string target) =>
        http.RequestServices.GetService<IQuartzBoxPauseReasonStore>()?.Find(target);

    /// <summary>触发器目标的统一写法，与写操作端点保持一致。</summary>
    internal static string PauseTarget(TriggerKey key) => $"trigger:{key.Group}.{key.Name}";

    internal static bool TryParseJobKey(HttpContext http, out JobKey key, out string? error)
    {
        var name = http.Request.Query["name"].ToString();
        var group = http.Request.Query["group"].ToString();

        if (string.IsNullOrWhiteSpace(name))
        {
            key = null!;
            error = "Query parameter 'name' is required.";
            return false;
        }

        key = new JobKey(name, string.IsNullOrWhiteSpace(group) ? SchedulerConstants.DefaultGroup : group);
        error = null;
        return true;
    }

    internal static bool TryParseTriggerKey(HttpContext http, out TriggerKey key, out string? error)
    {
        var name = http.Request.Query["name"].ToString();
        var group = http.Request.Query["group"].ToString();

        if (string.IsNullOrWhiteSpace(name))
        {
            key = null!;
            error = "Query parameter 'name' is required.";
            return false;
        }

        key = new TriggerKey(name, string.IsNullOrWhiteSpace(group) ? SchedulerConstants.DefaultGroup : group);
        error = null;
        return true;
    }
}
