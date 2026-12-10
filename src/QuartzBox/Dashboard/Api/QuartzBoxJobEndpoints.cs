namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>任务（Job）的只读端点。</summary>
internal static class QuartzBoxJobEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/jobs", (Delegate) ListAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Jobs");

        api.MapGet("/jobs/detail", (Delegate) DetailAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.JobDetail");
    }

    private static async Task<IResult> ListAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var query = SchedulerQuery.ReadListQuery(http);
        var (page, pageSize) = query.Normalize();

        var keys = await scheduler
            .GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), http.RequestAborted)
            .ConfigureAwait(false);

        var filtered = keys
            .Where(key => query.MatchesGroup(key.Group) && query.MatchesName(key.Name))
            .ToList();

        filtered.Sort(query.Desc
            ? static (left, right) => string.CompareOrdinal(right.Group + right.Name, left.Group + left.Name)
            : static (left, right) => string.CompareOrdinal(left.Group + left.Name, right.Group + right.Name));

        var slice = filtered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToArray();

        var items = new List<ApiContracts.JobSummary>(slice.Length);

        foreach (var key in slice)
        {
            var detail = await scheduler.GetJobDetail(key, http.RequestAborted).ConfigureAwait(false);
            if (detail is null)
            {
                continue;
            }

            var triggers = await scheduler.GetTriggersOfJob(key, http.RequestAborted).ConfigureAwait(false);
            var next = triggers
                .Select(trigger => trigger.GetNextFireTimeUtc())
                .Where(time => time.HasValue)
                .Select(time => time!.Value)
                .DefaultIfEmpty()
                .Min();

            items.Add(new ApiContracts.JobSummary(
                key.Name,
                key.Group,
                detail.Description,
                detail.JobType.FullName ?? detail.JobType.Name,
                detail.Durable,
                detail.ConcurrentExecutionDisallowed,
                detail.PersistJobDataAfterExecution,
                detail.RequestsRecovery,
                triggers.Count,
                next == default ? null : next));
        }

        return Results.Json(
            new
            {
                items,
                totalCount = filtered.Count,
                page,
                pageSize,
                totalPages = pageSize < 1 ? 0 : (int) Math.Ceiling(filtered.Count / (double) pageSize),
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> DetailAsync(HttpContext http)
    {
        if (!SchedulerQuery.TryParseJobKey(http, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var detail = await scheduler.GetJobDetail(key, http.RequestAborted).ConfigureAwait(false);

        if (detail is null)
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{key.Group}.{key.Name}");
        }

        var triggers = await scheduler.GetTriggersOfJob(key, http.RequestAborted).ConfigureAwait(false);
        var summaries = new List<ApiContracts.TriggerSummary>(triggers.Count);
        var pauseStore = http.RequestServices.GetService<IQuartzBoxPauseReasonStore>();
        var jobReason = pauseStore?.Find($"job:{key.Group}.{key.Name}");

        foreach (var trigger in triggers)
        {
            var state = await scheduler.GetTriggerState(trigger.Key, http.RequestAborted).ConfigureAwait(false);
            var triggerReason = pauseStore?.Find($"trigger:{trigger.Key.Group}.{trigger.Key.Name}") ?? jobReason;
            summaries.Add(TriggerProjection.ToSummary(trigger, state, triggerReason));
        }

        var dto = new ApiContracts.JobDetailDto(
            key.Name,
            key.Group,
            detail.Description,
            detail.JobType.FullName ?? detail.JobType.Name,
            detail.Durable,
            detail.ConcurrentExecutionDisallowed,
            detail.PersistJobDataAfterExecution,
            detail.RequestsRecovery,
            JobExecutionCapture.Snapshot(detail.JobDataMap),
            summaries,
            jobReason);

        return Results.Json(dto, QuartzBoxApiConventions.JsonOptions);
    }
}
