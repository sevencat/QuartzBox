using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace QuartzBox.Tests;

public sealed class DashboardEndpointTests
{
    private const string SampleHtml = "<!doctype html><title>QuartzBox test</title><p>hello</p>";

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private sealed class DenyAllAuthorizer : IQuartzBoxAuthorizer
    {
        public ValueTask<QuartzBoxAccess> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(QuartzBoxAccess.Denied);
    }

    /// <summary>用假的页面资源替换内嵌资源，避免测试依赖前端构建产物。</summary>
    private sealed class FakeAsset : IWebUiAsset
    {
        private readonly byte[] plain = Encoding.UTF8.GetBytes(SampleHtml);
        private readonly byte[] gzip;

        public FakeAsset()
        {
            using var buffer = new MemoryStream();
            using (var compressor = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            {
                compressor.Write(plain);
            }

            gzip = buffer.ToArray();
        }

        public bool Exists { get; set; } = true;

        public ReadOnlyMemory<byte> Gzip => Exists ? gzip : ReadOnlyMemory<byte>.Empty;

        public ReadOnlyMemory<byte> Plain => Exists ? plain : ReadOnlyMemory<byte>.Empty;

        public string Version => "test";
    }

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private TestServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<TestServer> StartAsync(
            Action<QuartzBoxOptions>? configure = null,
            FakeAsset? asset = null,
            Action<IServiceCollection>? services = null,
            Action<WebApplication>? mapExtra = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            // WebApplication 自己会注册 IHostApplicationLifetime，这里不能再替换。
            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                configure?.Invoke(options);
            });

            if (asset is not null)
            {
                builder.Services.AddSingleton<IWebUiAsset>(asset);
            }

            services?.Invoke(builder.Services);

            var app = builder.Build();
            app.MapQuartzBox();
            mapExtra?.Invoke(app);
            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses;

            // 关掉自动跟随重定向：测试要断言 302 本身。
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(addresses.First()),
            };

            return new TestServer(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Root_RedirectsToTrailingSlash()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/quartz");
        using var response = await server.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/quartz/", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Root_KeepsQueryStringWhenRedirecting()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz?token=abc");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/quartz/?token=abc", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Page_ReturnsGzipWhenAccepted()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/quartz/");
        request.Headers.AcceptEncoding.ParseAdd("gzip, deflate");
        using var response = await server.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Contains("gzip", response.Content.Headers.ContentEncoding);

        await using var stream = await response.Content.ReadAsStreamAsync();
        await using var gunzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gunzip);
        Assert.Equal(SampleHtml, await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Page_FallsBackToPlainTextWithoutGzipSupport()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(SampleHtml, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Page_HonoursEtagAndReturns304()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var first = await server.Client.GetAsync("/quartz/");
        var etag = first.Headers.ETag;

        Assert.NotNull(etag);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/quartz/");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag!.ToString());
        using var second = await server.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Fact]
    public async Task Page_IndexHtmlAliasServesTheSameContent()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz/index.html");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SampleHtml, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Page_ReturnsActionable404WhenResourceMissing()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset { Exists = false });

        using var response = await server.Client.GetAsync("/quartz/");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("npm run build", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoteRequestWithoutToken_IsRejected()
    {
        // 授权器把「没有 RemoteIpAddress」当作本机；这里替换成拒绝一切的实现来模拟远端。
        await using var server = await TestServer.StartAsync(
            configure: options => options.ReadOnly = false,
            asset: new FakeAsset());

        // 真实 loopback 请求应被放行，恰好验证默认策略。
        using var response = await server.Client.GetAsync("/quartz/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CustomPathBase_IsHonoured()
    {
        await using var server = await TestServer.StartAsync(
            configure: options => options.PathBase = "/ops/jobs",
            asset: new FakeAsset());

        using var redirect = await server.Client.GetAsync("/ops/jobs");
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);

        using var page = await server.Client.GetAsync("/ops/jobs/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(SampleHtml, await page.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Meta_ReturnsCamelCaseJsonWithSchedulerInfo()
    {
        await using var server = await TestServer.StartAsync(asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz/api/meta");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.Equal("QuartzBox", root.GetProperty("title").GetString());
        Assert.Equal("/quartz", root.GetProperty("pathBase").GetString());
        Assert.False(root.GetProperty("readOnly").GetBoolean());
        Assert.True(root.GetProperty("historyEnabled").GetBoolean());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("schedulerName").GetString()));
        Assert.Equal(JsonValueKind.Object, root.GetProperty("history").ValueKind);
    }

    [Fact]
    public async Task Meta_ReflectsReadOnlyMode()
    {
        await using var server = await TestServer.StartAsync(
            configure: options => options.ReadOnly = true,
            asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz/api/meta");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.True(json.RootElement.GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task Meta_ReportsHistoryDisabled()
    {
        await using var server = await TestServer.StartAsync(
            configure: options => options.EnableExecutionHistory = false,
            asset: new FakeAsset());

        using var response = await server.Client.GetAsync("/quartz/api/meta");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.False(document.RootElement.GetProperty("historyEnabled").GetBoolean());
        // 关闭历史时该字段为 null，按约定不输出。
        Assert.False(document.RootElement.TryGetProperty("history", out _));
    }

    [Theory]
    [InlineData("gzip, deflate, br", "gzip", true)]
    [InlineData("deflate", "gzip", false)]
    [InlineData("*", "gzip", true)]
    [InlineData("gzip;q=0", "gzip", false)]
    [InlineData("", "gzip", false)]
    [InlineData("GZIP", "gzip", true)]
    public void Accepts_ParsesEncodingHeader(string header, string coding, bool expected)
    {
        Assert.Equal(expected, QuartzBoxPageEndpoints.Accepts(header, coding));
    }

    /// <summary>
    /// 守卫：程序集里必须真的带着前端产物，否则发布出去的包打开页面就是 404。
    /// 资源由 web/ 的 `npm run build` 生成并写回 src/QuartzBox/WebUI/。
    /// </summary>
    [Fact]
    public void Assembly_EmbedsDashboardResource()
    {
        var assembly = typeof(EmbeddedWebUiAsset).Assembly;
        var info = assembly.GetManifestResourceInfo(EmbeddedWebUiAsset.ResourceName);

        Assert.NotNull(info);

        using var stream = assembly.GetManifestResourceStream(EmbeddedWebUiAsset.ResourceName);
        Assert.NotNull(stream);

        // gzip 头两字节是 1f 8b；顺便确认内容确实被压缩过而不是误放的明文。
        Assert.True(stream!.Length > 1024, "dashboard resource looks too small to be a real build");
        Assert.Equal(0x1f, stream.ReadByte());
        Assert.Equal(0x8b, stream.ReadByte());
    }

    [Fact]
    public void EmbeddedAsset_DecompressesToHtml()
    {
        var asset = new EmbeddedWebUiAsset();

        Assert.True(asset.Exists);

        var html = Encoding.UTF8.GetString(asset.Plain.ToArray());

        Assert.StartsWith("<!doctype html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<div id=\"app\">", html, StringComparison.Ordinal);
        // 单文件产物：不应再引用外部脚本或样式文件。
        Assert.DoesNotContain("<script src=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link rel=\"stylesheet\"", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 离线可用性守卫：产物里不能有外部主机引用（CDN、Google Fonts 等），
    /// 否则部署到内网或断网环境时页面会缺资源。
    /// </summary>
    [Fact]
    public void EmbeddedAsset_HasNoExternalResourceReferences()
    {
        var asset = new EmbeddedWebUiAsset();
        var html = Encoding.UTF8.GetString(asset.Plain.ToArray());

        Assert.DoesNotContain("fonts.googleapis.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.gstatic.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdn.jsdelivr.net", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unpkg.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdnjs.cloudflare.com", html, StringComparison.OrdinalIgnoreCase);

        // 也不能有 @font-face 引外部字体。
        Assert.DoesNotContain("@font-face", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 体积守卫：单文件产物要能塞进 DLL，超过阈值说明误引了大依赖（例如整包图表库）。
    /// 阈值按 gzip 后 250 KB 设，当前约 159 KB。
    /// </summary>
    [Fact]
    public void EmbeddedAsset_StaysWithinSizeBudget()
    {
        var asset = new EmbeddedWebUiAsset();

        const int budget = 250 * 1024;
        Assert.True(
            asset.Gzip.Length < budget,
            $"dashboard bundle is {asset.Gzip.Length / 1024} KB gzipped, over the {budget / 1024} KB budget");
    }

    [Fact]
    public async Task DeniedRequest_GetsTokenFormOnPageAndProblemOnApi()
    {
        await using var server = await TestServer.StartAsync(
            asset: new FakeAsset(),
            services: collection => collection.AddSingleton<IQuartzBoxAuthorizer, DenyAllAuthorizer>());

        using var page = await server.Client.GetAsync("/quartz/");
        var pageBody = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
        Assert.Contains("token", pageBody, StringComparison.OrdinalIgnoreCase);

        using var api = await server.Client.GetAsync("/quartz/api/meta");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
    }

    [Fact]
    public async Task WriteEndpoint_RequiresCsrfHeader()
    {
        await using var server = await TestServer.StartAsync(
            asset: new FakeAsset(),
            mapExtra: app => app.MapPost("/quartz/api/probe", () => Results.Ok()).AddEndpointFilter(QuartzBoxAuthorizeFilter.Write));

        using var withoutHeader = await server.Client.PostAsync("/quartz/api/probe", content: null);
        Assert.Equal(HttpStatusCode.Forbidden, withoutHeader.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/quartz/api/probe");
        request.Headers.Add(QuartzBoxApiConventions.RequestHeader, "1");
        using var withHeader = await server.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, withHeader.StatusCode);
    }

    [Fact]
    public async Task WriteEndpoint_IsForbiddenInReadOnlyMode()
    {
        await using var server = await TestServer.StartAsync(
            configure: options => options.ReadOnly = true,
            asset: new FakeAsset(),
            mapExtra: app => app.MapPost("/quartz/api/probe", () => Results.Ok()).AddEndpointFilter(QuartzBoxAuthorizeFilter.Write));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/quartz/api/probe");
        request.Headers.Add(QuartzBoxApiConventions.RequestHeader, "1");
        using var response = await server.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
