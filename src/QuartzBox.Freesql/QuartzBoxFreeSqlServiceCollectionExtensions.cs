namespace QuartzBox.Freesql;

using FreeSql;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using QuartzBox.Freesql.Schema;

/// <summary>
/// 用 FreeSql 作为执行历史存储的注册入口。
/// </summary>
/// <remarks>
/// <para>
/// 一个方法搞定：注册 <see cref="FreeSqlJobExecutionStore"/>（CodeFirst 自动建历史表）、
/// 按需初始化 Quartz 自己的 <c>QRTZ_*</c> 表、注册 QuartzBox 本体。
/// </para>
/// <code>
/// var fsql = new FreeSqlBuilder()
///     .UseConnectionString(DataType.Sqlite, "Data Source=quartzbox.db")
///     .Build();
///
/// // 用 AdoJobStore 时顺手把 QRTZ_* 表建好（表已存在就跳过，不会动数据）
/// builder.Services.AddQuartzBoxFreeSql(
///     fsql,
///     ensureQuartzSchema: true,
///     options => options.Title = "我的调度面板");
///
/// var app = builder.Build();
/// app.MapQuartzBox();
/// </code>
/// </remarks>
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
}
