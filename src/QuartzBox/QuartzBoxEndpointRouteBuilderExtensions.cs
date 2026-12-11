using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QuartzBox;

/// <summary>
/// 把 QuartzBox 的管理页面与 API 挂到宿主。只注册端点（Minimal API 路由组），
/// 不插入中间件，因此不会改变宿主既有的管道顺序。
/// </summary>
public static class QuartzBoxEndpointRouteBuilderExtensions
{
    /// <summary>
    /// 挂载 Dashboard 页面与 API：页面在 <c>{PathBase}/</c>，API 在 <c>{PathBase}/api/*</c>。
    /// </summary>
    /// <param name="endpoints">宿主的路由构建器，<see cref="WebApplication"/> 满足。</param>
    /// <param name="pathBase">覆盖 <see cref="QuartzBoxOptions.PathBase"/> 的挂载前缀；为空时用配置值。</param>
    /// <returns>同一个 <paramref name="endpoints"/>，便于链式调用。</returns>
    public static IEndpointRouteBuilder MapQuartzBox(
        this IEndpointRouteBuilder endpoints,
        string? pathBase = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = endpoints.ServiceProvider.GetRequiredService<QuartzBoxOptions>();
        var prefix = string.IsNullOrWhiteSpace(pathBase)
            ? options.PathBase
            : new QuartzBoxOptions { PathBase = pathBase }.PathBase;

        var normalized = prefix == "/" ? string.Empty : prefix;

        var page = endpoints.MapGroup(normalized).WithTags("QuartzBox.Page");
        QuartzBoxPageEndpoints.Map(page, normalized);

        var api = endpoints.MapGroup(normalized + "/api").WithTags("QuartzBox.Api");
        ApplyAuthorizationPolicy(api, options);
        QuartzBoxMetaEndpoints.Map(api);
        QuartzBoxOverviewEndpoints.Map(api);
        QuartzBoxJobEndpoints.Map(api);
        QuartzBoxTriggerEndpoints.Map(api);
        QuartzBoxCalendarEndpoints.Map(api);
        QuartzBoxCalendarMutationEndpoints.Map(api);
        QuartzBoxExecutionEndpoints.Map(api);
        QuartzBoxUtilityEndpoints.Map(api);
        QuartzBoxJobMutationEndpoints.Map(api);
        QuartzBoxTriggerMutationEndpoints.Map(api);
        QuartzBoxSchedulerEndpoints.Map(api);
        QuartzBoxDiagnosticsEndpoints.Map(api);
        QuartzBoxAgendaEndpoints.Map(api);
        QuartzBoxJobTypeEndpoints.Map(api);
        QuartzBoxJobCreateEndpoints.Map(api);
        QuartzBoxStatsEndpoints.Map(api);

        return endpoints;
    }

    /// <summary>宿主配置了授权策略时，要求整组端点通过该策略。</summary>
    private static void ApplyAuthorizationPolicy(IEndpointRouteBuilder api, QuartzBoxOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.AuthorizationPolicy))
        {
            return;
        }

        if (api is RouteGroupBuilder group)
        {
            group.RequireAuthorization(options.AuthorizationPolicy);
        }
    }
}
