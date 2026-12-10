namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>触发器（Trigger）的只读端点。</summary>
internal static class QuartzBoxTriggerEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/triggers", (Delegate) ListAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Triggers");

        api.MapGet("/triggers/detail", (Delegate) DetailAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.TriggerDetail");
    }

    private static async Task<IResult> ListAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var query = SchedulerQuery.ReadListQuery(http);
        var (page, pageSize) = query.Normalize();
        var stateFilter = SchedulerQuery.TrimOrNull(http.Request.Query["state"]);

        var keys = await scheduler
            .GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), http.RequestAborted)
            .ConfigureAwait(false);

        var projected = new List<ApiContracts.TriggerSummary>(keys.Count);

        foreach (var key in keys)
        {
            if (!query.MatchesGroup(key.Group) || !query.MatchesName(key.Name))
            {
                continue;
            }

            var trigger = await scheduler.GetTrigger(key, http.RequestAborted).ConfigureAwait(false);
            if (trigger is null)
            {
                continue;
            }

            var state = await scheduler.GetTriggerState(key, http.RequestAborted).ConfigureAwait(false);

            if (stateFilter is not null && !string.Equals(state.ToString(), stateFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var pauseReason = SchedulerQuery.FindPauseReason(http, SchedulerQuery.PauseTarget(key));
            projected.Add(TriggerProjection.ToSummary(trigger, state, pauseReason));
        }

        projected.Sort((left, right) =>
        {
            // 默认按下次触发时间排序，没有下次触发的排最后。
            var leftKey = left.NextFireTimeUtc ?? DateTimeOffset.MaxValue;
            var rightKey = right.NextFireTimeUtc ?? DateTimeOffset.MaxValue;
            var comparison = leftKey.CompareTo(rightKey);
            return query.Desc ? -comparison : comparison;
        });

        // 状态筛选后才知道总数，这里同时提供各状态的计数供前端显示 Tab。
        var counts = await CountByStateAsync(scheduler, keys, http.RequestAborted).ConfigureAwait(false);

        var items = projected
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToArray();

        return Results.Json(
            new
            {
                items,
                totalCount = projected.Count,
                page,
                pageSize,
                totalPages = pageSize < 1 ? 0 : (int) Math.Ceiling(projected.Count / (double) pageSize),
                stateCounts = counts,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<Dictionary<string, int>> CountByStateAsync(
        IScheduler scheduler,
        IReadOnlyCollection<TriggerKey> keys,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            var state = await scheduler.GetTriggerState(key, cancellationToken).ConfigureAwait(false);
            var name = state.ToString();
            counts[name] = counts.TryGetValue(name, out var current) ? current + 1 : 1;
        }

        return counts;
    }

    private static async Task<IResult> DetailAsync(HttpContext http)
    {
        if (!SchedulerQuery.TryParseTriggerKey(http, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var trigger = await scheduler.GetTrigger(key, http.RequestAborted).ConfigureAwait(false);

        if (trigger is null)
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{key.Group}.{key.Name}");
        }

        var state = await scheduler.GetTriggerState(key, http.RequestAborted).ConfigureAwait(false);
        var summary = TriggerProjection.ToSummary(
            trigger,
            state,
            SchedulerQuery.FindPauseReason(http, SchedulerQuery.PauseTarget(key)));

        var upcoming = new List<DateTimeOffset>(SchedulerQuery.MaxUpcomingPreview);
        var cursor = trigger.GetNextFireTimeUtc();

        // 沿时间轴推演未来若干次触发；没有下次触发时为空。
        for (var i = 0; i < SchedulerQuery.MaxUpcomingPreview && cursor is { } current; i++)
        {
            upcoming.Add(current);
            cursor = trigger.GetFireTimeAfter(current);
        }

        var dto = new ApiContracts.TriggerDetailDto(
            summary,
            JobExecutionCapture.Snapshot(trigger.JobDataMap),
            await scheduler.IsJobGroupPaused(trigger.JobKey.Group, http.RequestAborted).ConfigureAwait(false),
            await scheduler.IsTriggerGroupPaused(key.Group, http.RequestAborted).ConfigureAwait(false),
            upcoming);

        return Results.Json(dto, QuartzBoxApiConventions.JsonOptions);
    }
}
