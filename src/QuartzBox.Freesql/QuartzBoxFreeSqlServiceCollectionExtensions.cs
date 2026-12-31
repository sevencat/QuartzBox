namespace QuartzBox.Freesql;

using FreeSql;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using QuartzBox.Freesql.Schema;

/// <summary>
/// 用 FreeSql 作为执行历史存储的注册入口。
/// </summary>
/// <remarks>
/// <para>
/// 一个方法搞定：注册 <see cref="FreeSqlJobExecutionStore"/>（CodeFirst 自动建历史表）、
/// 按需初始化 Quartz 自己的 <c>QRTZ_*</c> 表、注册 QuartzBox 本体。
/// </para>
/// <para>
/// <b>两种传参方式</b>，按 <see cref="IFreeSql"/> 什么时候能拿到决定：
/// </para>
/// <list type="bullet">
/// <item>
/// <b>已有实例</b>：直接传 <see cref="IFreeSql"/>。建表在<b>注册期同步执行</b>，连不上库会立刻抛。
/// </item>
/// <item>
/// <b>实例还没建好</b>（例如用 <c>services.AddFreeSql(...)</c> 注册，或者连接串要等配置就绪）：
/// 不传实例，或传一个 <c>Func&lt;IServiceProvider, IFreeSql&gt;</c>。
/// 这时注册期完全不碰数据库，取实例与建表都推迟到宿主启动阶段。
/// </item>
/// </list>
/// <para>
/// 延迟模式下，建表由一个 <c>IHostedService</c> 在<b>调度器启动之前</b>完成：
/// 它会先解析存储（触发历史表的 CodeFirst 同步），再按需建 <c>QRTZ_*</c> 表。
/// 所以失败仍然发生在启动阶段，而不是等到第一个任务跑完。
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // 方式一：实例已就绪
/// var fsql = new FreeSqlBuilder()
///     .UseConnectionString(DataType.Sqlite, "Data Source=quartzbox.db")
///     .Build();
///
/// builder.Services.AddQuartzBoxFreeSql(fsql, ensureQuartzSchema: true, options => options.Title = "我的调度面板");
///
/// // 方式二：实例由容器创建（注册期根本还没有实例）
/// builder.Services.AddSingleton&lt;IFreeSql&gt;(sp => new FreeSqlBuilder()
///     .UseConnectionString(DataType.Sqlite, sp.GetRequiredService&lt;IConfiguration&gt;()["Db"])
///     .Build());
///
/// builder.Services.AddQuartzBoxFreeSql(ensureQuartzSchema: true, options => options.Title = "我的调度面板");
///
/// // 方式三：不想把 IFreeSql 放进容器，但也要延迟构建
/// builder.Services.AddQuartzBoxFreeSql(
///     _ => new FreeSqlBuilder().UseConnectionString(DataType.Sqlite, conn).Build(),
///     ensureQuartzSchema: true);
///
/// var app = builder.Build();
/// app.MapQuartzBox();
/// </code>
/// </example>
public static class QuartzBoxFreeSqlServiceCollectionExtensions
{
    /// <summary>
    /// 注册 QuartzBox 并用 FreeSql 保存执行历史；<b>不碰</b> Quartz 自己的调度表。
    /// </summary>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsql">FreeSql 实例（应为单例；连接串与 provider 由调用方决定）。</param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置（是否自动建表）。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        IFreeSql fsql,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null) =>
        AddQuartzBoxFreeSql(services, fsql, ensureQuartzSchema: false, configure, configureStore);

    /// <summary>
    /// 注册 QuartzBox、用 FreeSql 保存执行历史，并按需确保 Quartz 自己的调度表存在。
    /// </summary>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsql">FreeSql 实例（应为单例；连接串与 provider 由调用方决定）。</param>
    /// <param name="ensureQuartzSchema">
    /// 是否确保 <c>QRTZ_*</c> 表存在。<b>只建不删</b>：表已存在就完全不动，不存在才建。
    /// 用 <c>AdoJobStore</c>（<c>UsePersistentStore</c>）时打开；用内存存储时保持关闭。
    /// </param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    /// <remarks>
    /// 建表在<b>注册期同步执行</b>：连不上库或建表失败会立刻抛出，
    /// 而不是等到调度器启动才报「表不存在」。
    /// 不想在注册期碰数据库就用不传实例的重载，见类型注释。
    /// </remarks>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        IFreeSql fsql,
        bool ensureQuartzSchema,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fsql);

        // UseFreeSqlJobStore 等基于依赖注入的组件需要从容器解析 IFreeSql；
        // 宿主已经注册过 IFreeSql 时保留宿主的实例。
        services.TryAddSingleton<IFreeSql>(fsql);

        // 先确保 Quartz 的调度表：必须在调度器启动之前完成，失败也要早于其他初始化暴露。
        if (ensureQuartzSchema)
        {
            QuartzSchemaInitializer.Ensure(fsql);
        }

        var storeOptions = new QuartzBoxFreeSqlOptions();
        configureStore?.Invoke(storeOptions);

        // 构造时就会按需建历史表；注册期失败能立刻暴露，
        // 而不是等到第一个任务跑完才发现表不存在。
        var store = new FreeSqlJobExecutionStore(fsql, storeOptions);

        // 必须在 AddQuartzBox 之前注册：QuartzBox 内部用 TryAddSingleton，
        // 不会覆盖宿主已经放进去的存储实现。
        services.AddSingleton<IJobExecutionStore>(store);

        return services.AddQuartzBox(configure);
    }

    /// <summary>
    /// 注册 QuartzBox 并用 FreeSql 保存执行历史，<b>从容器里取</b> <see cref="IFreeSql"/>。
    /// </summary>
    /// <remarks>
    /// 用于「注册时实例还没建好」的场景：实例何时创建由容器决定，
    /// 本方法在注册期完全不碰数据库。
    /// <para>
    /// 前提是容器里已经（或即将）注册 <see cref="IFreeSql"/>；
    /// 否则启动阶段会因解析失败而报错。只想自己控制实例、又不想放进容器的话，
    /// 用传 <c>Func&lt;IServiceProvider, IFreeSql&gt;</c> 的重载。
    /// </para>
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置。<b>注意</b>：本重载不建 <c>QRTZ_*</c> 表。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null) =>
        AddQuartzBoxFreeSql(services, ensureQuartzSchema: false, configure, configureStore);

    /// <summary>
    /// 注册 QuartzBox、用 FreeSql 保存执行历史，并按需确保 Quartz 调度表存在；
    /// <see cref="IFreeSql"/> 从容器里取。
    /// </summary>
    /// <remarks>
    /// 本重载<b>不注册</b> <see cref="IFreeSql"/> 本身，只依赖容器里的既有（或之后才加上）注册。
    /// 适用场景：宿主框架在 <c>AddQuartzBoxFreeSql</c> 之后才把实例放进容器
    /// （例如 SharpBoot / Autofac 这类按特性扫描 <c>[Bean]</c> 的容器）。
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="ensureQuartzSchema">
    /// 是否在<b>调度器启动前</b>确保 <c>QRTZ_*</c> 表存在（只建不删）。
    /// </param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        bool ensureQuartzSchema,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // 这里不能走 TryAddSingleton(provider => provider.GetRequiredService<IFreeSql>())：
        // 那是个自引用工厂，会占住 IFreeSql 这个服务类型，把宿主之后注册进来的实例挡掉
        // （SharpBoot 的 [Bean] 就是这样：注册期它还没扫到，结果只能解析到自引用工厂而失败）。
        return AddDeferredStore(services, ensureQuartzSchema, configure, configureStore);
    }

    /// <summary>
    /// 注册 QuartzBox 并用 FreeSql 保存执行历史，<see cref="IFreeSql"/> 由工厂延迟创建。
    /// </summary>
    /// <remarks>
    /// 工厂只在容器第一次需要 <see cref="IFreeSql"/> 时调用一次（存储是单例），
    /// 所以这里的委托里可以放心读配置、拼连接串。
    /// <para>
    /// 若容器里已经注册过 <see cref="IFreeSql"/>，<b>以既有注册为准</b>，本工厂不会覆盖。
    /// </para>
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsqlFactory">创建 <see cref="IFreeSql"/> 的工厂。</param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置。<b>注意</b>：本重载不建 <c>QRTZ_*</c> 表。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        Func<IServiceProvider, IFreeSql> fsqlFactory,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null) =>
        AddQuartzBoxFreeSql(services, fsqlFactory, ensureQuartzSchema: false, configure, configureStore);

    /// <summary>
    /// 注册 QuartzBox、用 FreeSql 保存执行历史，并按需确保 Quartz 调度表存在；
    /// <see cref="IFreeSql"/> 由工厂延迟创建。
    /// </summary>
    /// <remarks>
    /// 与传实例的重载语义一致，区别只在于「什么时候连数据库」：
    /// 建表从注册期推迟到宿主启动阶段，并且早于调度器启动。
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsqlFactory">创建 <see cref="IFreeSql"/> 的工厂。</param>
    /// <param name="ensureQuartzSchema">
    /// 是否在<b>调度器启动前</b>确保 <c>QRTZ_*</c> 表存在（只建不删）。
    /// </param>
    /// <param name="configure">QuartzBox 本体配置。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBoxFreeSql(
        this IServiceCollection services,
        Func<IServiceProvider, IFreeSql> fsqlFactory,
        bool ensureQuartzSchema,
        Action<QuartzBoxOptions>? configure = null,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fsqlFactory);

        // 把工厂挂到容器上，存储与启动初始化共用同一个实例，避免建出两个连接池。
        // TryAdd：宿主自己注册过 IFreeSql 时以宿主的为准。
        services.TryAddSingleton<IFreeSql>(fsqlFactory);

        return AddDeferredStore(services, ensureQuartzSchema, configure, configureStore);
    }

    /// <summary>
    /// 只注册 FreeSql 存储，不碰 QuartzBox 本体。
    /// </summary>
    /// <remarks>
    /// 适用于已经调用过 <c>AddQuartzBox</c>、但想换掉内存存储的场景。
    /// 注意注册顺序：<b>必须在 <c>AddQuartzBox</c> 之前</b>调用，
    /// 否则内存实现已经占位（<c>TryAdd</c> 不会覆盖已有注册）。
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsql">FreeSql 实例。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    public static IServiceCollection AddQuartzBoxFreeSqlHistory(
        this IServiceCollection services,
        IFreeSql fsql,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fsql);

        var storeOptions = new QuartzBoxFreeSqlOptions();
        configureStore?.Invoke(storeOptions);

        services.TryAddSingleton<IJobExecutionStore>(new FreeSqlJobExecutionStore(fsql, storeOptions));

        return services;
    }

    /// <summary>
    /// 只注册 FreeSql 存储，<see cref="IFreeSql"/> 从容器里取。
    /// </summary>
    /// <remarks>
    /// 与传实例的版本一样，<b>必须在 <c>AddQuartzBox</c> 之前</b>调用，
    /// 否则内存实现已经占位。历史表的 CodeFirst 同步发生在存储第一次被解析时。
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    public static IServiceCollection AddQuartzBoxFreeSqlHistory(
        this IServiceCollection services,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null) =>
        AddQuartzBoxFreeSqlHistory(services, static provider => provider.GetRequiredService<IFreeSql>(), configureStore);

    /// <summary>
    /// 只注册 FreeSql 存储，<see cref="IFreeSql"/> 由工厂延迟创建。
    /// </summary>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="fsqlFactory">创建 <see cref="IFreeSql"/> 的工厂。</param>
    /// <param name="configureStore">FreeSql 存储配置。</param>
    public static IServiceCollection AddQuartzBoxFreeSqlHistory(
        this IServiceCollection services,
        Func<IServiceProvider, IFreeSql> fsqlFactory,
        Action<QuartzBoxFreeSqlOptions>? configureStore = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fsqlFactory);

        services.TryAddSingleton<IFreeSql>(fsqlFactory);

        var storeOptions = new QuartzBoxFreeSqlOptions();
        configureStore?.Invoke(storeOptions);

        // 不在注册期解析：容器构建完成前不能 GetRequiredService。
        services.TryAddSingleton<IJobExecutionStore>(provider =>
            new FreeSqlJobExecutionStore(provider.GetRequiredService<IFreeSql>(), storeOptions));

        return services;
    }

    // ---------- 延迟路径的公共装配 ----------

    /// <summary>
    /// 让「不传实例」的几个重载共用的装配逻辑：存储用工厂注册，建表推迟到宿主启动。
    /// </summary>
    private static IServiceCollection AddDeferredStore(
        this IServiceCollection services,
        bool ensureQuartzSchema,
        Action<QuartzBoxOptions>? configure,
        Action<QuartzBoxFreeSqlOptions>? configureStore)
    {
        ArgumentNullException.ThrowIfNull(services);

        var storeOptions = new QuartzBoxFreeSqlOptions();
        configureStore?.Invoke(storeOptions);

        // 用工厂注册：IFreeSql 与历史表都等到容器解析时才落地，注册期不连数据库。
        services.AddSingleton<IJobExecutionStore>(provider =>
            new FreeSqlJobExecutionStore(provider.GetRequiredService<IFreeSql>(), storeOptions));

        // 建表服务必须在 QuartzHostedService 之前注册（AddQuartzBox 内部会在最后注册它），
        // IHostedService 按注册顺序启动，所以这里能保证「表先建好、调度器再启动」。
        services.AddHostedService(provider => new FreeSqlSchemaStartupService(
            provider,
            ensureQuartzSchema,
            provider.GetRequiredService<ILogger<FreeSqlSchemaStartupService>>()));

        return services.AddQuartzBox(configure);
    }

    /// <summary>
    /// 启动时把表建好：先解析存储（触发历史表同步），再按需确保 <c>QRTZ_*</c> 表。
    /// </summary>
    /// <remarks>
    /// 单独做成托管服务而不是注册期同步执行，是因为延迟模式下 IFreeSql 可能还没创建；
    /// 放在启动阶段既能等实例就绪，又仍然早于调度器启动，出错依旧在启动阶段暴露。
    /// </remarks>
    private sealed class FreeSqlSchemaStartupService : IHostedService
    {
        private readonly IServiceProvider provider;
        private readonly bool ensureQuartzSchema;
        private readonly ILogger<FreeSqlSchemaStartupService> logger;

        public FreeSqlSchemaStartupService(
            IServiceProvider provider,
            bool ensureQuartzSchema,
            ILogger<FreeSqlSchemaStartupService> logger)
        {
            this.provider = provider;
            this.ensureQuartzSchema = ensureQuartzSchema;
            this.logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // 解析存储即触发历史表（quartz_box_execution）的 CodeFirst 同步。
            _ = provider.GetRequiredService<IJobExecutionStore>();

            if (ensureQuartzSchema)
            {
                var fsql = provider.GetRequiredService<IFreeSql>();

                QuartzSchemaInitializer.Ensure(fsql);
                logger.LogDebug("Quartz 调度表已确保存在（FreeSql CodeFirst）。");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
