using System.Net;

using Microsoft.AspNetCore.Http;

using Xunit;

namespace QuartzBox.Tests;

public sealed class AuthorizerTests
{
    private static DefaultHttpContext CreateContext(string? remoteIp = null)
    {
        var context = new DefaultHttpContext();

        if (remoteIp is not null)
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        }

        return context;
    }

    [Fact]
    public async Task Loopback_IsAllowedWithoutToken()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions());

        var access = await authorizer.AuthorizeAsync(CreateContext("127.0.0.1"));

        Assert.True(access.CanView);
        Assert.True(access.CanWrite);
    }

    [Fact]
    public async Task RemoteRequest_IsDeniedWithoutToken()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions());

        var access = await authorizer.AuthorizeAsync(CreateContext("203.0.113.7"));

        Assert.False(access.CanView);
        Assert.False(access.CanWrite);
    }

    [Fact]
    public async Task RemoteRequest_IsAllowedWithQueryToken()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions { DashboardToken = "s3cret" });
        var context = CreateContext("203.0.113.7");
        context.Request.QueryString = new QueryString("?token=s3cret");

        var access = await authorizer.AuthorizeAsync(context);

        Assert.True(access.CanView);
        Assert.True(access.CanWrite);
        Assert.Contains(context.Response.Headers.SetCookie, value => value!.Contains("quartzbox_token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemoteRequest_IsAllowedWithHeaderToken()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions { DashboardToken = "s3cret" });
        var context = CreateContext("203.0.113.7");
        context.Request.Headers[LoopbackOrTokenAuthorizer.HeaderName] = "s3cret";

        var access = await authorizer.AuthorizeAsync(context);

        Assert.True(access.CanView);
    }

    [Fact]
    public async Task RemoteRequest_WithWrongToken_IsDenied()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions { DashboardToken = "s3cret" });
        var context = CreateContext("203.0.113.7");
        context.Request.QueryString = new QueryString("?token=wrong");

        var access = await authorizer.AuthorizeAsync(context);

        Assert.False(access.CanView);
    }

    [Fact]
    public async Task ReadOnlyMode_KeepsViewButDeniesWrite()
    {
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions { ReadOnly = true });

        var access = await authorizer.AuthorizeAsync(CreateContext("127.0.0.1"));

        Assert.True(access.CanView);
        Assert.False(access.CanWrite);
    }

    [Fact]
    public async Task MissingRemoteAddress_IsTreatedAsLocal()
    {
        // 测试用的 in-memory 传输没有 IP；真实部署一定有。
        var authorizer = new LoopbackOrTokenAuthorizer(new QuartzBoxOptions());

        var access = await authorizer.AuthorizeAsync(CreateContext());

        Assert.True(access.CanView);
    }
}
