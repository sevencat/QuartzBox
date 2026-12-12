using FreeSql;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// 延迟取 <see cref="IFreeSql"/> 的注册方式：注册期不碰数据库，建表推迟到宿主启动，
/// 但必须仍然早于调度器启动。
/// </summary>
public sealed class DeferredFreeSqlRegistrationTests : IDisposable
{
    private readonly TemporaryDatabase database = new();

    public void Dispose() => database.Dispose();

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private static ServiceCollection NewServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        return services;
    }

    /// <summary>探测某张表是否存在（不依赖 Quartz，直接问 FreeSql）。</summary>
    private static async Task<bool> TableExistsAsync(IFreeSql fsql, string table)
    {
        var rows = await fsql.Ado.QueryAsync<int>(
            "select count(*) from sqlite_master where type = 'table' and lower(name) = lower(@name)",
            new { name = table });

        return rows.FirstOrDefault() > 0;
    }

    [Fact]
    public void FactoryOverload_DoesNotTouchDatabaseDuringRegistration()
    {
        var services = NewServices();
        var created = 0;

        services.AddQuartzBoxFreeSql(
            _ =>
            {
                created++;
                return database.Fsql;
            },
            options => options.RegisterHostedService = false);

        // 注册完成，但工厂一次都还没被调用。
        Assert.Equal(0, created);

        using var provider = services.BuildServiceProvider();

        // 仍然没调用：只有真正解析存储时才建实例。
        Assert.Equal(0, created);

        _ = provider.GetRequiredService<IJobExecutionStore>();

        Assert.Equal(1, created);

        // 单例语义：再解析一次不会多建。
        _ = provider.GetRequiredService<IFreeSql>();
        Assert.Equal(1, created);
    }

    [Fact]
    public void FactoryOverload_DoesNotOverrideHostRegisteredInstance()
    {
        var services = NewServices();

        // 宿主自己先注册了 IFreeSql，我们的工厂不该覆盖它。
        services.AddSingleton(database.Fsql);
        services.AddQuartzBoxFreeSql(_ => throw new InvalidOperationException("不应被调用"),
            options => options.RegisterHostedService = false);

        using var provider = services.BuildServiceProvider();

        Assert.Same(database.Fsql, provider.GetRequiredService<IFreeSql>());
        Assert.IsType<FreeSqlJobExecutionStore>(provider.GetRequiredService<IJobExecutionStore>());
    }

    [Fact]
    public void ContainerOverload_DoesNotShadowInstanceRegisteredLater()
    {
        var services = NewServices();

        // 宿主框架（如 SharpBoot 的 [Bean] 扫描）在 AddQuartzBoxFreeSql 之后才注册 IFreeSql。
        // 这里不能有「自引用工厂」占位，否则容器解析 IFreeSql 时就只会解析它自己。
        services.AddQuartzBoxFreeSql(ensureQuartzSchema: false, options => options.RegisterHostedService = false);
        services.AddSingleton(database.Fsql);

        using var provider = services.BuildServiceProvider();

        Assert.Same(database.Fsql, provider.GetRequiredService<IFreeSql>());
        Assert.IsType<FreeSqlJobExecutionStore>(provider.GetRequiredService<IJobExecutionStore>());
    }

    [Fact]
    public async Task ContainerOverload_CreatesQuartzSchemaAtStartup()
    {
        var services = NewServices();
        services.AddSingleton(database.Fsql);

        // 不传实例：注册期不能连库，否则这里就已经建好表了。
        services.AddQuartzBoxFreeSql(ensureQuartzSchema: true, options => options.RegisterHostedService = false);

        using var provider = services.BuildServiceProvider();

        // 还没启动：QRTZ 表必须还没建。
        Assert.False(await TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));

        // 手动触发启动阶段（等价于宿主 StartAsync）。
        var hostedServices = provider.GetServices<IHostedService>().ToArray();

        foreach (var hosted in hostedServices)
        {
            await hosted.StartAsync(CancellationToken.None);
        }

        Assert.True(await TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));
        Assert.True(await TableExistsAsync(database.Fsql, "quartz_box_execution"));

        foreach (var hosted in hostedServices.Reverse())
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SchemaStartupService_RunsBeforeSchedulerHostedService()
    {
        var services = NewServices();
        services.AddSingleton(database.Fsql);

        // 打开默认托管服务，QuartzHostedService 会被 AddQuartzBox 追加在最后。
        services.AddQuartzBoxFreeSql(ensureQuartzSchema: true, options =>
        {
            options.HistoryFlushInterval = TimeSpan.FromMilliseconds(50);
            options.ConfigureQuartz = quartz =>
                quartz.SetProperty("quartz.scheduler.instanceName", "qb-deferred-" + Guid.NewGuid().ToString("N"));
        });

        using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToArray();
        var schema = hosted.Single(static service =>
            service.GetType().Name.Contains("FreeSqlSchemaStartupService", StringComparison.Ordinal));
        var schemaIndex = Array.IndexOf(hosted, schema);
        var quartzIndex = Array.FindIndex(hosted, static service => service is QuartzHostedService);

        Assert.True(quartzIndex >= 0, "QuartzHostedService 没有注册");

        // 顺序决定「表先建好、调度器再启动」；反过来启动调度器会因为表不存在而失败。
        Assert.True(schemaIndex < quartzIndex, $"建表服务应在 Quartz 之前启动（{schemaIndex} < {quartzIndex}）");

        // 只启动建表服务：QuartzHostedService 会等 IHostApplicationLifetime.ApplicationStarted，
        // 在单元测试里那个信号永远不会来，启动它会直接把测试挂死。
        await schema.StartAsync(CancellationToken.None);

        Assert.True(await TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));

        await schema.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void HistoryOverload_AcceptsFactory()
    {
        var services = NewServices();
        services.AddQuartzBoxFreeSqlHistory(_ => database.Fsql);

        using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<IJobExecutionStore>();

        Assert.IsType<FreeSqlJobExecutionStore>(store);
        Assert.Same(database.Fsql, provider.GetRequiredService<IFreeSql>());
    }

    [Fact]
    public void InstanceOverload_StillCreatesSchemaSynchronously()
    {
        var services = NewServices();

        services.AddQuartzBoxFreeSql(database.Fsql, ensureQuartzSchema: true, options => options.RegisterHostedService = false);

        // 传实例的路径保持原有语义：注册期就把表建好。
        Assert.True(
            database.Fsql.DbFirst.ExistsTable("QRTZ_JOB_DETAILS"),
            "传实例时应在注册期建好 QRTZ 表");
    }
}
