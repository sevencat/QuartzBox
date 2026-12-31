namespace QuartzBox.Freesql;

using FreeSql;

using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>
/// 把 Quartz 的任务存储切换到 <see cref="FreeSqlJobStore"/> 的注册扩展。
/// </summary>
public static class FreeSqlJobStoreServiceCollectionExtensions
{
    /// <summary>
    /// 让 Quartz 使用 FreeSql 持久化任务与触发器（替代默认的内存存储与 AdoJobStore）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 在 <c>ConfigureQuartz</c> 中调用即可，例如：
    /// </para>
    /// <code>
    /// builder.Services.AddQuartzBoxFreeSql(fsql, ensureQuartzSchema: true, options =>
    /// {
    ///     options.ConfigureQuartz = quartz =&gt; quartz.UseFreeSqlJobStore();
    /// });
    /// </code>
    /// <para>
    /// 存储通过依赖注入创建，需要容器里能解析到 <see cref="IFreeSql"/>：
    /// <c>AddQuartzBoxFreeSql(fsql)</c> 与工厂/容器重载都会注册它，宿主自己注册过也不会被覆盖。
    /// <c>QRTZ_*</c> 表会在调度器初始化时自动确保存在（只建不删）。
    /// </para>
    /// </remarks>
    /// <param name="quartz">Quartz 配置器。</param>
    /// <param name="configure">FreeSql 任务存储配置。</param>
    public static void UseFreeSqlJobStore(
        this IServiceCollectionQuartzConfigurator quartz,
        Action<FreeSqlJobStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(quartz);

        var options = new FreeSqlJobStoreOptions();
        configure?.Invoke(options);

        quartz.Services.AddSingleton(options);

        quartz.UsePersistentStore<FreeSqlJobStore>(store =>
        {
            store.UseProperties = false;
            store.PerformSchemaValidation = false;
            store.UseSystemTextJsonSerializer();
        });
    }
}
