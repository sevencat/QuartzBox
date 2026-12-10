namespace QuartzBox;

using Microsoft.AspNetCore.Http;

/// <summary>一次请求的访问级别。</summary>
/// <param name="CanView">是否允许查看 Dashboard 与读取 API。</param>
/// <param name="CanWrite">是否允许执行写操作。</param>
public readonly record struct QuartzBoxAccess(bool CanView, bool CanWrite)
{
    /// <summary>完全拒绝。</summary>
    public static QuartzBoxAccess Denied => new(false, false);

    /// <summary>只读。</summary>
    public static QuartzBoxAccess ReadOnly => new(true, false);

    /// <summary>可读可写。</summary>
    public static QuartzBoxAccess Full => new(true, true);
}

/// <summary>
/// Dashboard 的访问控制。默认实现只放行本机请求，配置了 token 后允许携带 token 的远程请求。
/// 需要对接宿主自己的认证体系时替换本实现，或改用
/// <see cref="QuartzBoxOptions.AuthorizationPolicy"/> 交给 ASP.NET Core 授权。
/// </summary>
public interface IQuartzBoxAuthorizer
{
    /// <summary>判定本次请求的访问级别。返回 <see cref="QuartzBoxAccess.Denied"/> 时响应 401。</summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask<QuartzBoxAccess> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default);
}
