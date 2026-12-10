using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace QuartzBox;

/// <summary>
/// 把 QuartzBox 的管理页面与 API 挂到宿主。只注册端点（Minimal API 路由组），
/// 不插入中间件，因此不会改变宿主既有的管道顺序。
/// </summary>
public static class QuartzBoxEndpointRouteBuilderExtensions
{
    /// <summary>
    /// 挂载 Dashboard 页面与 API：
    /// 页面在 <c>{PathBase}/</c>，API 在 <c>{PathBase}/api/*</c>。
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
        var prefix = string.IsNullOrWhiteSpace(pathBase) ? options.PathBase : new QuartzBoxOptions { PathBase = pathBase }.PathBase;

        // 路由组只是端点注册的容器，不产生中间件。
        _ = endpoints.MapGroup(prefix).WithTags("QuartzBox");

        return endpoints;
    }
}
