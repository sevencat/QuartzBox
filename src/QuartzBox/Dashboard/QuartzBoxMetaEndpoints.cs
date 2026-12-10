namespace QuartzBox;

using System.Reflection;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>Dashboard API 的元信息端点，前端用它决定显示哪些控件。</summary>
internal static class QuartzBoxMetaEndpoints
{
    /// <summary>把元信息端点挂到 API 路由组下。</summary>
    /// <param name="api">以 <c>{prefix}/api</c> 为前缀的路由组。</param>
    public static void Map(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        // 显式转成 Delegate，避免被推断成 RequestDelegate 而丢掉返回值。
        api.MapGet("/meta", (Delegate) GetMetaAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Meta");
    }

    private static async Task<IResult> GetMetaAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<QuartzBoxOptions>();
        var access = QuartzBoxAuthorizeFilter.GetAccess(http);
        var metrics = http.RequestServices.GetService<QuartzBoxHistoryMetrics>();

        string? schedulerName = null;
        string? instanceId = null;
        bool? isStarted = null;

        if (http.RequestServices.GetService<ISchedulerFactory>() is { } factory)
        {
            var scheduler = await factory.GetScheduler(http.RequestAborted).ConfigureAwait(false);
            schedulerName = scheduler.SchedulerName;
            instanceId = scheduler.SchedulerInstanceId;
            isStarted = scheduler.IsStarted;
        }

        return Results.Json(
            new
            {
                title = options.Title,
                pathBase = options.PathBase,
                version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0",
                schedulerName,
                instanceId,
                isStarted,
                readOnly = !access.CanWrite,
                historyEnabled = metrics is not null,
                history = metrics is null
                    ? null
                    : new
                    {
                        bufferCapacity = metrics.BufferCapacity,
                        enqueued = metrics.Enqueued,
                        dropped = metrics.Dropped,
                        flushed = metrics.Flushed,
                        failed = metrics.Failed,
                    },
                serverTimeUtc = DateTimeOffset.UtcNow,
            },
            QuartzBoxApiConventions.JsonOptions);
    }
}
