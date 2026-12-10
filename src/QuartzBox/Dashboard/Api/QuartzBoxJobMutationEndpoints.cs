namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>任务（Job）的写操作端点。</summary>
internal static class QuartzBoxJobMutationEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/jobs/actions").WithTags("QuartzBox.Jobs.Write");

        group.MapPost("/pause", (Delegate) PauseAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobPause");

        group.MapPost("/resume", (Delegate) ResumeAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobResume");

        group.MapPost("/trigger", (Delegate) TriggerAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobTrigger");

        group.MapPost("/interrupt", (Delegate) InterruptAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobInterrupt");

        group.MapPost("/bulk", (Delegate) BulkAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobBulk");

        api.MapDelete("/jobs", (Delegate) DeleteAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobDelete");
    }

    /// <summary>
    /// 暂停任务。带 <c>group</c> 但没有 <c>name</c> 时暂停整组；
    /// 暂停原因单独保存在 <see cref="IQuartzBoxPauseReasonStore"/>（Quartz 3 不支持带原因暂停）。
    /// </summary>
    private static async Task<IResult> PauseAsync(HttpContext http, MutationSupport.KeyRequest request)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            if (string.IsNullOrWhiteSpace(request.Group))
            {
                return QuartzBoxApiConventions.Invalid("Provide 'name' or 'group'.");
            }

            await scheduler.PauseJobs(GroupMatcher<JobKey>.GroupEquals(request.Group), http.RequestAborted).ConfigureAwait(false);

            var target = MutationSupport.GroupTarget("jobs", request.Group);
            Remember(http, target, request.Reason);

            // 同组任务的触发器也记一份，便于触发器页面显示原因。
            var groupTriggers = await scheduler
                .GetTriggerKeys(GroupMatcher<TriggerKey>.GroupEquals(request.Group), http.RequestAborted)
                .ConfigureAwait(false);

            foreach (var triggerKey in groupTriggers)
            {
                Remember(http, MutationSupport.TriggerTarget(triggerKey), request.Reason);
            }

            MutationSupport.Audit(http, MutationSupport.Actions.JobPause, target, succeeded: true, request.Reason);

            return Results.Json(new { paused = target }, QuartzBoxApiConventions.JsonOptions);
        }

        if (!MutationSupport.TryGetJobKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{key.Group}.{key.Name}");
        }

        try
        {
            await scheduler.PauseJob(key, http.RequestAborted).ConfigureAwait(false);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, MutationSupport.Actions.JobPause, MutationSupport.JobTarget(key), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.JobTarget(key));
        }

        // 任务级暂停会连带其触发器；原因同时记到任务与各触发器上，
        // 这样触发器列表/详情也能显示「为什么暂停」，与 Quartz 4 的体验一致。
        Remember(http, MutationSupport.JobTarget(key), request.Reason);

        var triggers = await scheduler.GetTriggersOfJob(key, http.RequestAborted).ConfigureAwait(false);
        foreach (var trigger in triggers)
        {
            Remember(http, MutationSupport.TriggerTarget(trigger.Key), request.Reason);
        }

        MutationSupport.Audit(http, MutationSupport.Actions.JobPause, MutationSupport.JobTarget(key), succeeded: true, request.Reason);

        return Results.Json(new { paused = MutationSupport.JobTarget(key) }, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> ResumeAsync(HttpContext http, MutationSupport.KeyRequest request)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            if (string.IsNullOrWhiteSpace(request.Group))
            {
                return QuartzBoxApiConventions.Invalid("Provide 'name' or 'group'.");
            }

            await scheduler.ResumeJobs(GroupMatcher<JobKey>.GroupEquals(request.Group), http.RequestAborted).ConfigureAwait(false);

            var groupTarget = MutationSupport.GroupTarget("jobs", request.Group);
            Forget(http, groupTarget);

            var resumedTriggers = await scheduler
                .GetTriggerKeys(GroupMatcher<TriggerKey>.GroupEquals(request.Group), http.RequestAborted)
                .ConfigureAwait(false);

            foreach (var triggerKey in resumedTriggers)
            {
                Forget(http, MutationSupport.TriggerTarget(triggerKey));
            }

            MutationSupport.Audit(http, MutationSupport.Actions.JobResume, groupTarget, succeeded: true);

            return Results.Json(new { resumed = groupTarget }, QuartzBoxApiConventions.JsonOptions);
        }

        if (!MutationSupport.TryGetJobKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{key.Group}.{key.Name}");
        }

        try
        {
            await scheduler.ResumeJob(key, http.RequestAborted).ConfigureAwait(false);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, MutationSupport.Actions.JobResume, MutationSupport.JobTarget(key), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.JobTarget(key));
        }

        Forget(http, MutationSupport.JobTarget(key));

        var triggers = await scheduler.GetTriggersOfJob(key, http.RequestAborted).ConfigureAwait(false);
        foreach (var trigger in triggers)
        {
            Forget(http, MutationSupport.TriggerTarget(trigger.Key));
        }

        MutationSupport.Audit(http, MutationSupport.Actions.JobResume, MutationSupport.JobTarget(key), succeeded: true);

        return Results.Json(new { resumed = MutationSupport.JobTarget(key) }, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>立即执行一次；可选覆盖 JobDataMap。</summary>
    private static async Task<IResult> TriggerAsync(HttpContext http, TriggerNowRequest request)
    {
        if (!MutationSupport.TryGetJobKey(new MutationSupport.KeyRequest(request.Name, request.Group, null), out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{key.Group}.{key.Name}");
        }

        try
        {
            if (request.Data is { Count: > 0 })
            {
                var map = new JobDataMap();
                foreach (var pair in request.Data)
                {
                    map[pair.Key] = pair.Value;
                }

                await scheduler.TriggerJob(key, map, http.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                await scheduler.TriggerJob(key, http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, MutationSupport.Actions.JobTrigger, MutationSupport.JobTarget(key), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.JobTarget(key));
        }

        MutationSupport.Audit(http, MutationSupport.Actions.JobTrigger, MutationSupport.JobTarget(key), succeeded: true);

        return Results.Json(new { triggered = MutationSupport.JobTarget(key) }, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>中断该任务当前正在执行的 firing（不影响后续计划）。</summary>
    private static async Task<IResult> InterruptAsync(HttpContext http, MutationSupport.KeyRequest request)
    {
        if (!MutationSupport.TryGetJobKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{key.Group}.{key.Name}");
        }

        var interrupted = await scheduler.Interrupt(key, http.RequestAborted).ConfigureAwait(false);
        MutationSupport.Audit(http, MutationSupport.Actions.JobInterrupt, MutationSupport.JobTarget(key), interrupted);

        return Results.Json(
            new { interrupted, target = MutationSupport.JobTarget(key) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>删除任务（连带其触发器）。带 <c>group</c> 但没有 <c>name</c> 时删除整组。</summary>
    private static async Task<IResult> DeleteAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var name = SchedulerQuery.TrimOrNull(http.Request.Query["name"]);
        var group = SchedulerQuery.TrimOrNull(http.Request.Query["group"]);

        if (name is null)
        {
            if (group is null)
            {
                return QuartzBoxApiConventions.Invalid("Provide query parameter 'name' or 'group'.");
            }

            var target = MutationSupport.GroupTarget("jobs", group);
            var keys = await scheduler.GetJobKeys(GroupMatcher<JobKey>.GroupEquals(group), http.RequestAborted).ConfigureAwait(false);
            var deleted = await scheduler.DeleteJobs([.. keys], http.RequestAborted).ConfigureAwait(false);

            // 组级删除会把该组下的暂停原因全部清掉。
            Forget(http, target);
            MutationSupport.Audit(http, MutationSupport.Actions.JobDelete, target, succeeded: true, $"{deleted} job(s)");

            return Results.Json(new { deleted, target }, QuartzBoxApiConventions.JsonOptions);
        }

        var jobKey = new JobKey(name, group ?? SchedulerConstants.DefaultGroup);

        if (!await scheduler.CheckExists(jobKey, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{jobKey.Group}.{jobKey.Name}");
        }

        var removed = await scheduler.DeleteJob(jobKey, http.RequestAborted).ConfigureAwait(false);
        Forget(http, MutationSupport.JobTarget(jobKey));
        MutationSupport.Audit(http, MutationSupport.Actions.JobDelete, MutationSupport.JobTarget(jobKey), removed);

        return Results.Json(
            new { deleted = removed ? 1 : 0, target = MutationSupport.JobTarget(jobKey) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>批量操作：逐项执行并返回每一项的结果，不因单项失败而整体失败。</summary>
    private static async Task<IResult> BulkAsync(HttpContext http, MutationSupport.BulkRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Action))
        {
            return QuartzBoxApiConventions.Invalid("Body field 'action' is required (pause|resume|trigger|interrupt|delete).");
        }

        if (request.Items is not { Count: > 0 } items)
        {
            return QuartzBoxApiConventions.Invalid("Body field 'items' must contain at least one entry.");
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var results = new List<MutationSupport.BulkItemResult>(items.Count);

        foreach (var item in items)
        {
            if (!MutationSupport.TryGetJobKey(item, out var key, out var error))
            {
                results.Add(new MutationSupport.BulkItemResult("(invalid)", false, error));
                continue;
            }

            var target = MutationSupport.JobTarget(key);

            try
            {
                if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
                {
                    results.Add(new MutationSupport.BulkItemResult(target, false, "not found"));
                    continue;
                }

                await ExecuteAsync(scheduler, request.Action, key, item.Reason, http.RequestAborted).ConfigureAwait(false);
                results.Add(new MutationSupport.BulkItemResult(target, true));
            }
            catch (SchedulerException exception)
            {
                results.Add(new MutationSupport.BulkItemResult(target, false, exception.Message));
            }
        }

        var succeeded = results.Count(static item => item.Succeeded);
        MutationSupport.Audit(
            http,
            $"job.bulk.{request.Action}",
            $"{items.Count} item(s)",
            succeeded == results.Count,
            $"{succeeded}/{results.Count} succeeded");

        return Results.Json(
            new { action = request.Action, succeeded, failed = results.Count - succeeded, items = results },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task ExecuteAsync(
        IScheduler scheduler,
        string action,
        JobKey key,
        string? reason,
        CancellationToken cancellationToken)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "pause":
                await scheduler.PauseJob(key, cancellationToken).ConfigureAwait(false);
                break;
            case "resume":
                await scheduler.ResumeJob(key, cancellationToken).ConfigureAwait(false);
                break;
            case "trigger":
                await scheduler.TriggerJob(key, cancellationToken).ConfigureAwait(false);
                break;
            case "interrupt":
                await scheduler.Interrupt(key, cancellationToken).ConfigureAwait(false);
                break;
            case "delete":
                await scheduler.DeleteJob(key, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new SchedulerException($"Unsupported bulk action '{action}'.");
        }

        _ = reason;
    }

    private static void Remember(HttpContext http, string target, string? reason)
    {
        http.RequestServices
            .GetService<IQuartzBoxPauseReasonStore>()?
            .Set(target, reason, MutationSupport.CurrentUser(http), DateTimeOffset.UtcNow);
    }

    private static void Forget(HttpContext http, string target) =>
        http.RequestServices.GetService<IQuartzBoxPauseReasonStore>()?.Clear(target);

    /// <summary>「立即执行一次」的请求体。</summary>
    internal sealed record TriggerNowRequest(string? Name, string? Group, IReadOnlyDictionary<string, string>? Data);
}
