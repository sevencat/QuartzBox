namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>调度器级别的控制端点。刻意不暴露 Shutdown：误操作会直接杀掉宿主进程。</summary>
internal static class QuartzBoxSchedulerEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/scheduler").WithTags("QuartzBox.Scheduler");

        group.MapPost("/start", (Delegate) StartAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.SchedulerStart");

        group.MapPost("/standby", (Delegate) StandbyAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.SchedulerStandby");

        group.MapPost("/pause-all", (Delegate) PauseAllAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.SchedulerPauseAll");

        group.MapPost("/resume-all", (Delegate) ResumeAllAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.SchedulerResumeAll");

        group.MapPost("/clear", (Delegate) ClearAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.SchedulerClear");
    }

    private static async Task<IResult> StartAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        await scheduler.Start(http.RequestAborted).ConfigureAwait(false);

        MutationSupport.Audit(http, MutationSupport.Actions.SchedulerStart, "scheduler", succeeded: true);
        return Results.Json(new { started = true, state = await DescribeAsync(scheduler, http.RequestAborted).ConfigureAwait(false) }, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> StandbyAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        await scheduler.Standby(http.RequestAborted).ConfigureAwait(false);

        MutationSupport.Audit(http, MutationSupport.Actions.SchedulerStandby, "scheduler", succeeded: true);
        return Results.Json(new { standby = true, state = await DescribeAsync(scheduler, http.RequestAborted).ConfigureAwait(false) }, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> PauseAllAsync(HttpContext http, MutationSupport.KeyRequest? request)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        await scheduler.PauseAll(http.RequestAborted).ConfigureAwait(false);

        // 暂停原因记在组级之外的全局键上，前端在概览里展示。
        http.RequestServices
            .GetService<IQuartzBoxPauseReasonStore>()?
            .Set("scheduler:all", request?.Reason, MutationSupport.CurrentUser(http), DateTimeOffset.UtcNow);

        MutationSupport.Audit(http, MutationSupport.Actions.SchedulerPauseAll, "scheduler", succeeded: true, request?.Reason);
        return Results.Json(new { pausedAll = true }, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> ResumeAllAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        await scheduler.ResumeAll(http.RequestAborted).ConfigureAwait(false);

        http.RequestServices.GetService<IQuartzBoxPauseReasonStore>()?.Clear("scheduler:all");

        MutationSupport.Audit(http, MutationSupport.Actions.SchedulerResumeAll, "scheduler", succeeded: true);
        return Results.Json(new { resumedAll = true }, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>清空所有调度数据。破坏性操作，要求请求体里显式写 <c>confirm: true</c>。</summary>
    private static async Task<IResult> ClearAsync(HttpContext http, ConfirmRequest request)
    {
        if (!request.Confirm)
        {
            return QuartzBoxApiConventions.Invalid("Clearing the scheduler deletes every job and trigger. Send {\"confirm\": true} to proceed.");
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        await scheduler.Clear(http.RequestAborted).ConfigureAwait(false);

        MutationSupport.Audit(http, MutationSupport.Actions.SchedulerClear, "scheduler", succeeded: true);
        return Results.Json(new { cleared = true }, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<object> DescribeAsync(IScheduler scheduler, CancellationToken cancellationToken)
    {
        var metadata = await scheduler.GetMetaData(cancellationToken).ConfigureAwait(false);

        return new
        {
            started = metadata.Started,
            standby = metadata.InStandbyMode,
            shutdown = metadata.Shutdown,
        };
    }

    /// <summary>破坏性操作的确认体。</summary>
    internal sealed record ConfirmRequest(bool Confirm, string? Reason);
}
