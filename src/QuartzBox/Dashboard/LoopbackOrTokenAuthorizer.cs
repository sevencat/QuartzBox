namespace QuartzBox;

using System.Net;
using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.Http;

/// <summary>
/// 默认授权：本机请求直接放行；配置了 <see cref="QuartzBoxOptions.DashboardToken"/> 时，
/// 携带正确 token（查询串 <c>?token=</c>、请求头 <c>X-QuartzBox-Token</c> 或 cookie）的请求也放行。
/// </summary>
/// <remarks>
/// 校验通过后会把 token 写入 HttpOnly cookie，浏览器后续请求不必再带参数。
/// <see cref="QuartzBoxOptions.ReadOnly"/> 为 <see langword="true"/> 时一律只给只读权限。
/// </remarks>
internal sealed class LoopbackOrTokenAuthorizer : IQuartzBoxAuthorizer
{
    /// <summary>请求头中可替代查询参数的 token 字段。</summary>
    internal const string HeaderName = "X-QuartzBox-Token";

    /// <summary>校验通过后写入的 cookie 名。</summary>
    internal const string CookieName = "quartzbox_token";

    private readonly string? token;
    private readonly bool readOnly;

    public LoopbackOrTokenAuthorizer(QuartzBoxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        token = string.IsNullOrEmpty(options.DashboardToken) ? null : options.DashboardToken;
        readOnly = options.ReadOnly;
    }

    public ValueTask<QuartzBoxAccess> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!IsLoopback(context))
        {
            if (token is null)
            {
                return ValueTask.FromResult(QuartzBoxAccess.Denied);
            }

            var candidate = context.Request.Query["token"].ToString();
            if (!Matches(candidate))
            {
                candidate = context.Request.Headers[HeaderName].ToString();
            }

            if (!Matches(candidate) && !Matches(context.Request.Cookies[CookieName]))
            {
                return ValueTask.FromResult(QuartzBoxAccess.Denied);
            }

            RememberToken(context);
        }

        return ValueTask.FromResult(readOnly ? QuartzBoxAccess.ReadOnly : QuartzBoxAccess.Full);
    }

    private static bool IsLoopback(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;

        // 没有地址（测试里的 in-memory 传输）按本机处理，真实部署一定有地址。
        return address is null || IPAddress.IsLoopback(address);
    }

    private void RememberToken(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Cookies.Append(CookieName, token!, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            // 路径限定在 Dashboard 前缀下，不影响宿主的其他 cookie 作用域。
            Path = (context.Request.PathBase.Value ?? string.Empty) + "/",
            MaxAge = TimeSpan.FromDays(7),
            IsEssential = true,
        });
    }

    private bool Matches(string? candidate)
    {
        if (token is null || string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        // 定长比较，避免通过响应时间逐字符猜 token。
        var expected = Encoding.UTF8.GetBytes(token);
        var actual = Encoding.UTF8.GetBytes(candidate);

        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
