namespace QuartzBox;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// 端点过滤器：判定访问级别，并按需拦截写操作。
/// 用端点过滤器而不是中间件，宿主不必改动自己的管道顺序。
/// </summary>
/// <remarks>
/// 这是一个内部的自动化过滤器：写在端点上的 <c>AddEndpointFilter</c> 只影响该端点。
/// </remarks>
internal sealed class QuartzBoxAuthorizeFilter : IEndpointFilter
{
    /// <summary><see cref="HttpContext.Items"/> 中存放 <see cref="QuartzBoxAccess"/> 的键。</summary>
    internal const string AccessItemKey = "QuartzBox.Access";

    private readonly bool requireWrite;

    public QuartzBoxAuthorizeFilter(bool requireWrite) => this.requireWrite = requireWrite;

    /// <summary>只读端点：要求可查看。</summary>
    public static QuartzBoxAuthorizeFilter Read { get; } = new(requireWrite: false);

    /// <summary>写端点：要求可写，并校验 CSRF 请求头。</summary>
    public static QuartzBoxAuthorizeFilter Write { get; } = new(requireWrite: true);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var authorizer = http.RequestServices.GetRequiredService<IQuartzBoxAuthorizer>();
        var access = await authorizer.AuthorizeAsync(http, http.RequestAborted).ConfigureAwait(false);

        if (!access.CanView)
        {
            return QuartzBoxApiConventions.Unauthorized(
                "The QuartzBox dashboard is restricted to local requests. Configure QuartzBoxOptions.DashboardToken to allow remote access.");
        }

        if (requireWrite)
        {
            if (!access.CanWrite)
            {
                return QuartzBoxApiConventions.Forbidden("The dashboard is in read-only mode.");
            }

            // cookie 认证下的跨站请求不会带自定义头，以此挡掉 CSRF。
            if (!http.Request.Headers.ContainsKey(QuartzBoxApiConventions.RequestHeader))
            {
                return QuartzBoxApiConventions.Forbidden(
                    $"Write operations require the '{QuartzBoxApiConventions.RequestHeader}' header.");
            }
        }

        http.Items[AccessItemKey] = access;
        return await next(context).ConfigureAwait(false);
    }

    /// <summary>读取本次请求已判定的访问级别。</summary>
    internal static QuartzBoxAccess GetAccess(HttpContext context) =>
        context.Items.TryGetValue(AccessItemKey, out var value) && value is QuartzBoxAccess access
            ? access
            : QuartzBoxAccess.Denied;
}
