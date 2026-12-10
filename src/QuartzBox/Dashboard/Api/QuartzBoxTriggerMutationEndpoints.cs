namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>触发器（Trigger）的写操作端点。</summary>
internal static class QuartzBoxTriggerMutationEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/triggers/actions").WithTags("QuartzBox.Triggers.Write");

        group.MapPost("/pause", (Delegate) PauseAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerPause");

        group.MapPost("/resume", (Delegate) ResumeAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerResume");

        group.MapPost("/reset-error", (Delegate) ResetErrorAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerResetError");

        group.MapPost("/bulk", (Delegate) BulkAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerBulk");

        api.MapPut("/triggers/reschedule", (Delegate) RescheduleAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerReschedule");

        api.MapDelete("/triggers", (Delegate) DeleteAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.TriggerDelete");
    }

    private static async Task<IResult> PauseAsync(HttpContext http, MutationSupport.KeyRequest request)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            if (string.IsNullOrWhiteSpace(request.Group))
            {
                return QuartzBoxApiConventions.Invalid("Provide 'name' or 'group'.");
            }

            await scheduler.PauseTriggers(GroupMatcher<TriggerKey>.GroupEquals(request.Group), http.RequestAborted).ConfigureAwait(false);

            var target = MutationSupport.GroupTarget("triggers", request.Group);
            Remember(http, target, request.Reason);
            MutationSupport.Audit(http, MutationSupport.Actions.TriggerPause, target, succeeded: true, request.Reason);

            return Results.Json(new { paused = target }, QuartzBoxApiConventions.JsonOptions);
        }

        if (!MutationSupport.TryGetTriggerKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{key.Group}.{key.Name}");
        }

        await scheduler.PauseTrigger(key, http.RequestAborted).ConfigureAwait(false);

        var triggerTarget = MutationSupport.TriggerTarget(key);
        Remember(http, triggerTarget, request.Reason);
        MutationSupport.Audit(http, MutationSupport.Actions.TriggerPause, triggerTarget, succeeded: true, request.Reason);

        return Results.Json(new { paused = triggerTarget }, QuartzBoxApiConventions.JsonOptions);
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

            await scheduler.ResumeTriggers(GroupMatcher<TriggerKey>.GroupEquals(request.Group), http.RequestAborted).ConfigureAwait(false);

            var target = MutationSupport.GroupTarget("triggers", request.Group);
            Forget(http, target);
            MutationSupport.Audit(http, MutationSupport.Actions.TriggerResume, target, succeeded: true);

            return Results.Json(new { resumed = target }, QuartzBoxApiConventions.JsonOptions);
        }

        if (!MutationSupport.TryGetTriggerKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{key.Group}.{key.Name}");
        }

        await scheduler.ResumeTrigger(key, http.RequestAborted).ConfigureAwait(false);

        var triggerTarget = MutationSupport.TriggerTarget(key);
        Forget(http, triggerTarget);
        MutationSupport.Audit(http, MutationSupport.Actions.TriggerResume, triggerTarget, succeeded: true);

        return Results.Json(new { resumed = triggerTarget }, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>把处于 Error 状态的触发器恢复为正常。</summary>
    private static async Task<IResult> ResetErrorAsync(HttpContext http, MutationSupport.KeyRequest request)
    {
        if (!MutationSupport.TryGetTriggerKey(request, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{key.Group}.{key.Name}");
        }

        var before = await scheduler.GetTriggerState(key, http.RequestAborted).ConfigureAwait(false);
        await scheduler.ResetTriggerFromErrorState(key, http.RequestAborted).ConfigureAwait(false);
        var after = await scheduler.GetTriggerState(key, http.RequestAborted).ConfigureAwait(false);

        MutationSupport.Audit(http, MutationSupport.Actions.TriggerResetError, MutationSupport.TriggerTarget(key), succeeded: true);

        return Results.Json(
            new { target = MutationSupport.TriggerTarget(key), stateBefore = before.ToString(), stateAfter = after.ToString() },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>删除触发器（连带其任务按 Quartz 语义保留）。</summary>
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

            var target = MutationSupport.GroupTarget("triggers", group);
            var keys = await scheduler.GetTriggerKeys(GroupMatcher<TriggerKey>.GroupEquals(group), http.RequestAborted).ConfigureAwait(false);
            var deleted = await scheduler.UnscheduleJobs([.. keys], http.RequestAborted).ConfigureAwait(false);

            Forget(http, target);
            MutationSupport.Audit(http, MutationSupport.Actions.TriggerDelete, target, succeeded: true, $"{deleted} trigger(s)");

            return Results.Json(new { deleted, target }, QuartzBoxApiConventions.JsonOptions);
        }

        var triggerKey = new TriggerKey(name, group ?? SchedulerConstants.DefaultGroup);

        if (!await scheduler.CheckExists(triggerKey, http.RequestAborted).ConfigureAwait(false))
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{triggerKey.Group}.{triggerKey.Name}");
        }

        var removed = await scheduler.UnscheduleJob(triggerKey, http.RequestAborted).ConfigureAwait(false);
        Forget(http, MutationSupport.TriggerTarget(triggerKey));
        MutationSupport.Audit(http, MutationSupport.Actions.TriggerDelete, MutationSupport.TriggerTarget(triggerKey), removed);

        return Results.Json(
            new { deleted = removed ? 1 : 0, target = MutationSupport.TriggerTarget(triggerKey) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 只改计划：按新的调度描述克隆触发器，保留 data map、优先级、日历与描述，
    /// 然后调用 <see cref="IScheduler.RescheduleJob"/>。
    /// </summary>
    private static async Task<IResult> RescheduleAsync(HttpContext http, RescheduleRequest request)
    {
        if (!MutationSupport.TryGetTriggerKey(new MutationSupport.KeyRequest(request.Name, request.Group, null), out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var current = await scheduler.GetTrigger(key, http.RequestAborted).ConfigureAwait(false);

        if (current is null)
        {
            return QuartzBoxApiConventions.NotFound("Trigger", $"{key.Group}.{key.Name}");
        }

        if (!TriggerScheduleBuilder.TryBuild(request.Schedule, out var schedule, out var buildError))
        {
            return QuartzBoxApiConventions.Invalid(buildError!);
        }

        // 用原触发器的属性做底（GetTriggerBuilder 已复制 key、data map、优先级、日历、描述与开始/结束时间），
        // 只替换调度；一次性的调度再把开始时间改成请求里的时间。
        var builder = current.GetTriggerBuilder().WithSchedule(schedule);

        if (TriggerScheduleBuilder.GetStartAt(request.Schedule) is { } runAt)
        {
            builder.StartAt(runAt);
        }

        var replacement = builder.Build();

        DateTimeOffset? next;
        try
        {
            next = await scheduler.RescheduleJob(key, replacement, http.RequestAborted).ConfigureAwait(false);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, MutationSupport.Actions.TriggerReschedule, MutationSupport.TriggerTarget(key), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.TriggerTarget(key));
        }

        MutationSupport.Audit(http, MutationSupport.Actions.TriggerReschedule, MutationSupport.TriggerTarget(key), succeeded: true);

        return Results.Json(
            new { target = MutationSupport.TriggerTarget(key), nextFireTimeUtc = next, schedule = TriggerProjection.Describe(replacement) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>批量操作：逐项执行并返回每一项的结果。</summary>
    private static async Task<IResult> BulkAsync(HttpContext http, MutationSupport.BulkRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Action))
        {
            return QuartzBoxApiConventions.Invalid("Body field 'action' is required (pause|resume|resetError|delete).");
        }

        if (request.Items is not { Count: > 0 } items)
        {
            return QuartzBoxApiConventions.Invalid("Body field 'items' must contain at least one entry.");
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var results = new List<MutationSupport.BulkItemResult>(items.Count);

        foreach (var item in items)
        {
            if (!MutationSupport.TryGetTriggerKey(item, out var key, out var error))
            {
                results.Add(new MutationSupport.BulkItemResult("(invalid)", false, error));
                continue;
            }

            var target = MutationSupport.TriggerTarget(key);

            try
            {
                if (!await scheduler.CheckExists(key, http.RequestAborted).ConfigureAwait(false))
                {
                    results.Add(new MutationSupport.BulkItemResult(target, false, "not found"));
                    continue;
                }

                switch (request.Action.Trim().ToLowerInvariant())
                {
                    case "pause":
                        await scheduler.PauseTrigger(key, http.RequestAborted).ConfigureAwait(false);
                        Remember(http, target, item.Reason);
                        break;
                    case "resume":
                        await scheduler.ResumeTrigger(key, http.RequestAborted).ConfigureAwait(false);
                        Forget(http, target);
                        break;
                    case "reseterror":
                        await scheduler.ResetTriggerFromErrorState(key, http.RequestAborted).ConfigureAwait(false);
                        break;
                    case "delete":
                        await scheduler.UnscheduleJob(key, http.RequestAborted).ConfigureAwait(false);
                        Forget(http, target);
                        break;
                    default:
                        throw new SchedulerException($"Unsupported bulk action '{request.Action}'.");
                }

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
            $"trigger.bulk.{request.Action}",
            $"{items.Count} item(s)",
            succeeded == results.Count,
            $"{succeeded}/{results.Count} succeeded");

        return Results.Json(
            new { action = request.Action, succeeded, failed = results.Count - succeeded, items = results },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static void Remember(HttpContext http, string target, string? reason) =>
        http.RequestServices
            .GetService<IQuartzBoxPauseReasonStore>()?
            .Set(target, reason, MutationSupport.CurrentUser(http), DateTimeOffset.UtcNow);

    private static void Forget(HttpContext http, string target) =>
        http.RequestServices.GetService<IQuartzBoxPauseReasonStore>()?.Clear(target);

    /// <summary>重排请求体：目标 key + 新调度。</summary>
    internal sealed record RescheduleRequest(string? Name, string? Group, ScheduleSpec? Schedule);
}
