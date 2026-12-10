namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// 内置 Dashboard 页面：<c>GET {prefix}</c> 重定向到 <c>{prefix}/</c>，后者返回单文件页面。
/// </summary>
/// <remarks>
/// <para>
/// 页面以预压缩资源形式内嵌在程序集里：客户端支持 gzip 时直接发压缩体，
/// 不支持时回退到解压后的明文，因此 curl、HTTP/1.0、旧内核浏览器也能打开。
/// </para>
/// <para>
/// 支持 <c>ETag</c> + <c>If-None-Match</c>：重复打开页面只回 304。
/// 不占用宿主的 <c>/</c>，也不与宿主自己的路由冲突。
/// </para>
/// </remarks>
internal static class QuartzBoxPageEndpoints
{
    private const string ContentType = "text/html; charset=utf-8";
    private const string FileName = "index.html";

    /// <summary>把页面端点挂到前缀下。</summary>
    /// <param name="group">以 <c>{prefix}</c> 为前缀的路由组。</param>
    /// <param name="prefix">挂载前缀，用于拼重定向目标。</param>
    public static void Map(IEndpointRouteBuilder group, string prefix)
    {
        ArgumentNullException.ThrowIfNull(group);

        var root = (string.IsNullOrEmpty(prefix) ? string.Empty : prefix) + "/";

        // 路由不区分尾部斜杠，所以「带斜杠」与「不带斜杠」只能是同一个端点；
        // 在处理器里判断，不带斜杠时重定向，保证前端相对路径（api/...）解析正确。
        group.MapGet(string.Empty, (HttpContext context) =>
            (context.Request.Path.Value ?? string.Empty).EndsWith('/')
                ? ServeAsync(context)
                : RedirectAsync(context, root)).ExcludeFromDescription();

        group.MapGet("/" + FileName, (HttpContext context) => ServeAsync(context)).ExcludeFromDescription();
    }

    private static Task RedirectAsync(HttpContext context, string root)
    {
        context.Response.StatusCode = StatusCodes.Status302Found;
        context.Response.Headers.Location = root + (context.Request.QueryString.HasValue ? context.Request.QueryString.Value : string.Empty);
        return Task.CompletedTask;
    }

    private static async Task ServeAsync(HttpContext context)
    {
        var authorizer = context.RequestServices.GetRequiredService<IQuartzBoxAuthorizer>();
        var access = await authorizer.AuthorizeAsync(context, context.RequestAborted).ConfigureAwait(false);

        if (!access.CanView)
        {
            await WriteTokenFormAsync(context).ConfigureAwait(false);
            return;
        }

        var asset = context.RequestServices.GetRequiredService<IWebUiAsset>();

        if (!asset.Exists)
        {
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("QuartzBox.Dashboard");
            logger?.LogWarning(
                "The dashboard resource '{Resource}' is missing from the assembly. Run 'npm run build' in web/ and rebuild.",
                EmbeddedWebUiAsset.ResourceName);

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response
                .WriteAsync(
                    "Dashboard page resource is missing. Run 'npm run build' in the web/ directory "
                    + "(it writes src/QuartzBox/WebUI/index.html.gz) and rebuild the assembly.",
                    context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        var acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
        var useGzip = Accepts(acceptEncoding, "gzip");
        var encoding = useGzip ? "gzip" : "identity";
        var payload = useGzip ? asset.Gzip : asset.Plain;

        var etag = $"\"{encoding}-{payload.Length:x}-{asset.Version}\"";

        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Vary = "Accept-Encoding";

        if (IsNotModified(context, etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = ContentType;

        if (useGzip)
        {
            context.Response.Headers.ContentEncoding = "gzip";
        }

        await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>未授权的极简表单：提交后带 <c>?token=</c> 重新进入，由授权器校验并写 cookie。</summary>
    private static async Task WriteTokenFormAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = ContentType;
        context.Response.Headers.CacheControl = "no-store";

        var action = (context.Request.PathBase.Value ?? string.Empty) + context.Request.Path;

        await context.Response
            .WriteAsync(
                "<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\">"
                + "<title>QuartzBox</title>"
                + $"<form method=\"get\" action=\"{action}\" style=\"margin:3em auto;max-width:22em;font:16px system-ui,sans-serif\">"
                + "<h2 style=\"font-size:1.1em\">QuartzBox</h2>"
                + "<p style=\"color:#666\">远端访问需要访问令牌。</p>"
                + "<label>访问令牌 <input name=\"token\" type=\"password\" autofocus required "
                + "style=\"display:block;width:100%;margin:.5em 0 1em;padding:.5em;box-sizing:border-box\"></label>"
                + "<button style=\"padding:.5em 1.5em\">进入</button>"
                + "</form>",
                context.RequestAborted)
            .ConfigureAwait(false);
    }

    /// <summary>判断客户端是否接受某个编码：<c>q=0</c> 视为拒绝，<c>*</c> 视为接受。</summary>
    internal static bool Accepts(string header, string coding)
    {
        var wildcard = false;

        foreach (var item in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = item.IndexOf(';');
            var name = separator < 0 ? item : item[..separator].Trim();
            var rejected = separator >= 0 && item[separator..].Contains("q=0", StringComparison.OrdinalIgnoreCase);

            if (string.Equals(name, coding, StringComparison.OrdinalIgnoreCase))
            {
                return !rejected;
            }

            if (name == "*" && !rejected)
            {
                wildcard = true;
            }
        }

        return wildcard;
    }

    private static bool IsNotModified(HttpContext context, string etag)
    {
        var header = context.Request.Headers.IfNoneMatch.ToString();
        if (header.Length == 0)
        {
            return false;
        }

        foreach (var item in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (item == "*" || string.Equals(item, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
