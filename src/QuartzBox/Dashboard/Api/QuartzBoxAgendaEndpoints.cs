namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>
/// 日程端点：列出未来一段时间内将要触发的计划（对应 Quartz 4 的 Agenda）。
/// </summary>
/// <remarks>
/// Quartz 3 没有 "接下来会触发什么" 的查询，只能逐个触发器用
/// <see cref="ITrigger.GetFireTimeAfter"/> 向后推演。因此这里对总量做了封顶：
/// 触发次数上限 1000、时间窗终点最远 30 天，避免大集群下把请求拖死。
/// </remarks>
internal static class QuartzBoxAgendaEndpoints
{
    /// <summary>单次请求最多返回的触发次数。</summary>
    internal const int MaxOccurrences = 1000;

    /// <summary>单个触发器在窗口内最多占用多少条，默认 500。</summary>
    /// <remarks>
    /// 没有这个上限时，一个每 10 秒运行的任务（24 小时内 8640 次）会独占全部配额，
    /// 其他触发器完全看不到。500 足以覆盖「每 15 分钟一次、看 24 小时」这类常见需求（96 次），
    /// 又能拦住真正的高频任务。
    /// </remarks>
    internal const int DefaultPerTrigger = 500;

    /// <summary>逾期判定阈值。</summary>
    internal static readonly TimeSpan OverdueThreshold = TimeSpan.FromMinutes(5);

    /// <summary>时间窗终点最远可达的天数。</summary>
    internal const int MaxWindowDays = 30;

    /// <summary>逾期触发器超过这个数量就拒绝请求，要求收窄窗口。</summary>
    internal const int MaxOverdueTriggers = 10000;

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/agenda", (Delegate) GetAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Agenda");
    }

    private static async Task<IResult> GetAsync(HttpContext http)
    {
        var cancellationToken = http.RequestAborted;
        var now = DateTimeOffset.UtcNow;

        if (!TryResolveWindow(http, now, out var from, out var to, out var windowError))
        {
            return QuartzBoxApiConventions.Invalid(windowError!);
        }

        var groupFilter = SchedulerQuery.TrimOrNull(http.Request.Query["group"]);
        var max = Math.Clamp(SchedulerQuery.ParseInt(http.Request.Query["max"], MaxOccurrences), 1, MaxOccurrences);
        var perTrigger = Math.Clamp(
            SchedulerQuery.ParseInt(http.Request.Query["perTrigger"], DefaultPerTrigger), 1, MaxOccurrences);

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var triggerKeys = await scheduler
            .GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), cancellationToken)
            .ConfigureAwait(false);

        var overdue = new List<AgendaOccurrence>();
        var upcoming = new List<AgendaOccurrence>();
        var overdueTriggerCount = 0;
        var truncated = false;
        var scannedTriggers = 0;

        foreach (var key in triggerKeys)
        {
            if (groupFilter is not null && !string.Equals(key.Group, groupFilter, StringComparison.Ordinal))
            {
                continue;
            }

            var trigger = await scheduler.GetTrigger(key, cancellationToken).ConfigureAwait(false);

            if (trigger is null)
            {
                continue;
            }

            var state = await scheduler.GetTriggerState(key, cancellationToken).ConfigureAwait(false);

            // 暂停与错误状态的触发器不会自动触发，放进日程只会误导。
            if (state is TriggerState.Paused or TriggerState.Error)
            {
                continue;
            }

            scannedTriggers++;

            var description = TriggerProjection.Describe(trigger);
            var next = trigger.GetNextFireTimeUtc();

            // 逾期：下次触发时间早于「现在 - 阈值」，且状态仍是 Normal。
            if (next is { } due && due < now - OverdueThreshold && state == TriggerState.Normal)
            {
                overdueTriggerCount++;

                if (overdueTriggerCount > MaxOverdueTriggers)
                {
                    return QuartzBoxApiConventions.Invalid(
                        $"More than {MaxOverdueTriggers} triggers are overdue; narrow the window with 'group' or fix the backlog first.");
                }

                overdue.Add(new AgendaOccurrence(
                    key.Name,
                    key.Group,
                    trigger.JobKey.Name,
                    trigger.JobKey.Group,
                    due,
                    due,
                    state.ToString(),
                    description,
                    IsOverdue: true));

                continue;
            }

            // 从下次触发开始向后推演，只收窗口内的次数。
            var cursor = next;
            var takenByThisTrigger = 0;

            while (cursor is { } current && current <= to)
            {
                if (current >= from)
                {
                    if (upcoming.Count >= max)
                    {
                        truncated = true;
                        break;
                    }

                    // 每个触发器单独限流：否则一个高频任务会占满整个配额。
                    if (takenByThisTrigger >= perTrigger)
                    {
                        truncated = true;
                        break;
                    }

                    upcoming.Add(new AgendaOccurrence(
                        key.Name,
                        key.Group,
                        trigger.JobKey.Name,
                        trigger.JobKey.Group,
                        current,
                        next,
                        state.ToString(),
                        description,
                        IsOverdue: false));

                    takenByThisTrigger++;
                }

                cursor = trigger.GetFireTimeAfter(current);
            }
        }

        if (upcoming.Count > max)
        {
            upcoming = [.. upcoming.Take(max)];
            truncated = true;
        }
        // 按小时分组：逾期区置顶，其余按时间升序。
        upcoming.Sort(static (left, right) => left.FireTimeUtc.CompareTo(right.FireTimeUtc));

        var groups = upcoming
            .GroupBy(static item => new DateTimeOffset(
                item.FireTimeUtc.UtcDateTime.Year,
                item.FireTimeUtc.UtcDateTime.Month,
                item.FireTimeUtc.UtcDateTime.Day,
                item.FireTimeUtc.UtcDateTime.Hour,
                0,
                0,
                TimeSpan.Zero))
            .OrderBy(static group => group.Key)
            .Select(group => new AgendaHourGroup(group.Key, group.ToArray()))
            .ToArray();

        var dto = new AgendaDto(
            from,
            to,
            now,
            scannedTriggers,
            triggerKeys.Count,
            upcoming.Count,
            truncated,
            overdueTriggerCount,
            overdue.ToArray(),
            groups);

        return Results.Json(dto, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 解析时间窗。<c>window</c> 支持 <c>1h</c> / <c>today</c> / <c>24h</c> / <c>7d</c>；
    /// 也允许直接给 <c>from</c>/<c>to</c> 覆盖。
    /// </summary>
    /// <remarks>
    /// 「今天」按<b>服务器本地时区</b>理解（运维说的今天就是本地的今天），
    /// 再换算成 UTC 参与比较。不能直接用 <c>now.Date</c>：它返回 <see cref="DateTime"/>，
    /// 隐式转成 <see cref="DateTimeOffset"/> 时会套本地偏移，在 UTC+8 下会算成「昨天」。
    /// </remarks>
    internal static bool TryResolveWindow(
        HttpContext http,
        DateTimeOffset now,
        out DateTimeOffset from,
        out DateTimeOffset to,
        out string? error)
    {
        var query = http.Request.Query;
        var latest = now.AddDays(MaxWindowDays);

        // 本地今天 00:00 换算成 UTC：不允许查询更早的过去（逾期触发器单独列出）。
        var localToday = DateTime.Today;
        var earliest = new DateTimeOffset(localToday, TimeZoneInfo.Local.GetUtcOffset(localToday)).ToUniversalTime();

        from = now;
        to = now.AddHours(24);
        error = null;

        var explicitFrom = SchedulerQuery.TrimOrNull(query["from"]);
        var explicitTo = SchedulerQuery.TrimOrNull(query["to"]);

        if (explicitFrom is not null || explicitTo is not null)
        {
            if (explicitFrom is not null && DateTimeOffset.TryParse(explicitFrom, out var parsedFrom))
            {
                from = parsedFrom.ToUniversalTime();
            }

            if (explicitTo is not null && DateTimeOffset.TryParse(explicitTo, out var parsedTo))
            {
                to = parsedTo.ToUniversalTime();
            }

            return ValidateWindow(from, to, earliest, latest, out error);
        }

        var window = (SchedulerQuery.TrimOrNull(query["window"]) ?? "24h").ToLowerInvariant();

        switch (window)
        {
            case "1h":
                to = now.AddHours(1);
                break;
            case "today":
                // 本地今天的 24:00，换算成 UTC。
                var localTomorrow = DateTime.Today.AddDays(1);
                to = new DateTimeOffset(localTomorrow, TimeZoneInfo.Local.GetUtcOffset(localTomorrow)).ToUniversalTime();
                break;
            case "24h":
                to = now.AddHours(24);
                break;
            case "7d":
                to = now.AddDays(7);
                break;
            default:
                error = $"Unsupported window '{window}'. Use 1h, today, 24h or 7d.";
                return false;
        }

        return ValidateWindow(from, to, earliest, latest, out error);
    }

    private static bool ValidateWindow(
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset earliest,
        DateTimeOffset latest,
        out string? error)
    {
        error = null;

        if (to <= from)
        {
            error = "'to' must be later than 'from'.";
            return false;
        }

        if (from < earliest)
        {
            error = "Agenda cannot look further back than the start of today; overdue triggers are listed separately.";
            return false;
        }

        if (to > latest)
        {
            error = $"Agenda window cannot extend beyond {MaxWindowDays} days from now.";
            return false;
        }

        return true;
    }

    /// <summary>一次计划触发。</summary>
    /// <param name="TriggerName">触发器名称。</param>
    /// <param name="TriggerGroup">触发器分组。</param>
    /// <param name="JobName">任务名称。</param>
    /// <param name="JobGroup">任务分组。</param>
    /// <param name="FireTimeUtc">本次计划触发时间。</param>
    /// <param name="NextFireTimeUtc">触发器当前的下次触发时间。</param>
    /// <param name="State">触发器状态。</param>
    /// <param name="Schedule">调度描述。</param>
    /// <param name="IsOverdue">是否属于逾期区。</param>
    internal sealed record AgendaOccurrence(
        string TriggerName,
        string TriggerGroup,
        string JobName,
        string JobGroup,
        DateTimeOffset FireTimeUtc,
        DateTimeOffset? NextFireTimeUtc,
        string State,
        string Schedule,
        bool IsOverdue);

    /// <summary>按小时分组的一批触发。</summary>
    internal sealed record AgendaHourGroup(DateTimeOffset HourUtc, IReadOnlyList<AgendaOccurrence> Items);

    /// <summary>日程结果。</summary>
    /// <param name="FromUtc">窗口起点。</param>
    /// <param name="ToUtc">窗口终点。</param>
    /// <param name="NowUtc">服务器当前时间，便于前端对齐时钟差。</param>
    /// <param name="ScannedTriggers">实际参与推演的触发器数（已按组筛选）。</param>
    /// <param name="TotalTriggers">调度器中的触发器总数。</param>
    /// <param name="OccurrenceCount">窗口内的触发次数。</param>
    /// <param name="Truncated">是否因上限而截断。</param>
    /// <param name="OverdueCount">逾期触发器数量。</param>
    /// <param name="Overdue">逾期触发器明细。</param>
    /// <param name="Hours">按小时分组的计划触发。</param>
    internal sealed record AgendaDto(
        DateTimeOffset FromUtc,
        DateTimeOffset ToUtc,
        DateTimeOffset NowUtc,
        int ScannedTriggers,
        int TotalTriggers,
        int OccurrenceCount,
        bool Truncated,
        int OverdueCount,
        IReadOnlyList<AgendaOccurrence> Overdue,
        IReadOnlyList<AgendaHourGroup> Hours);
}
