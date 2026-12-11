using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace QuartzBox.Tests;
/// <summary>只为「SQLite 存储接进 Dashboard」这条测试服务的最小宿主。</summary>
internal sealed class SqliteApiServer : IAsyncDisposable
{
    private readonly WebApplication app;

    private SqliteApiServer(WebApplication app, HttpClient client)
    {
        this.app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    public static async Task<SqliteApiServer> StartAsync(IJobExecutionStore store)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(NullLoggerProvider.Instance);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // 注意注册顺序：宿主先注册自己的存储，AddQuartzBox 用的是 TryAddSingleton，
        // 因此不会被默认的内存实现覆盖。
        builder.Services.AddSingleton(store);

        builder.Services.AddQuartzBox(options =>
        {
            options.RegisterHostedService = false;
            options.ConfigureQuartz = quartz =>
                quartz.SetProperty("quartz.scheduler.instanceName", "qb-sqlite-" + Guid.NewGuid().ToString("N"));
        });

        var app = builder.Build();
        app.MapQuartzBox();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .First();

        return new SqliteApiServer(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
