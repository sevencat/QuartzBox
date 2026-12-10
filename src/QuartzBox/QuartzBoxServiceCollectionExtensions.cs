using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quartz;
using QuartzBox.Hosting;

namespace QuartzBox;

/// <summary>
/// QuartzBox 的注册入口。宿主可以自己先调用 <c>AddQuartz</c> 配置调度器，再调用
/// <see cref="AddQuartzBox"/> 接入控制台与执行历史；没有调用 <c>AddQuartz</c> 时由本方法补上默认配置。
/// </summary>
public static class QuartzBoxServiceCollectionExtensions
{
    /// <summary>
    /// 注册 QuartzBox：补全 Quartz 配置、注册调度器监听器，并在需要时注册 Quartz 托管服务。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 配置委托在这里立即执行一次，之后修改 <see cref="QuartzBoxOptions"/> 不会再生效。
    /// </para>
    /// <para>
    /// 重复调用是安全的：核心服务与监听器只会注册一次。
    /// </para>
    /// </remarks>
    /// <param name="services">宿主服务集合。</param>
    /// <param name="configure">配置委托。</param>
    /// <returns>同一个 <paramref name="services"/>，便于链式调用。</returns>
    public static IServiceCollection AddQuartzBox(
        this IServiceCollection services,
        Action<QuartzBoxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // 配置在注册期就要读（AddQuartz 的配置委托是立即执行的），所以不用 IOptions 延后绑定。
        var options = new QuartzBoxOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(options);

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(QuartzBoxBootstrapper)))
        {
            return services;
        }

        services.AddSingleton<QuartzBoxBootstrapper>();
        services.TryAddSingleton<IQuartzBoxEventLog>(static _ => new QuartzBoxEventLog());
        services.TryAddSingleton<QuartzBoxSchedulerListener>();

        // 第二次调用 AddQuartz 只是追加配置，Quartz 的核心服务用 TryAdd 保护，不会重复注册。
        services.AddQuartz(quartz =>
        {
            options.ConfigureQuartz?.Invoke(quartz);

            // 通过工厂注册，监听器实例由容器解析（可注入 ILogger / 事件日志等）。
            quartz.AddSchedulerListener<QuartzBoxSchedulerListener>(
                static provider => provider.GetRequiredService<QuartzBoxSchedulerListener>());
        });

        // XMLSchedulingDataProcessor 的构造函数会立刻从 Quartz 的静态 LogProvider 取 logger。
        // 若此时静态 provider 还指向上一个（可能已释放的）ILoggerFactory，就会抛 ObjectDisposedException。
        // 这里让处理器创建前先完成日志接线，保证进程内多次建容器也安全。
        services.RemoveAll<ContainerConfigurationProcessor>();
        services.AddSingleton(static provider =>
        {
            provider.GetRequiredService<QuartzLoggingInitializer>();
            return ActivatorUtilities.CreateInstance<ContainerConfigurationProcessor>(provider);
        });

        if (options.RegisterHostedService)
        {
            // 必须在 AddQuartz 之后：QuartzHostedService 依赖 ISchedulerFactory。
            services.AddQuartzHostedService(hosted =>
            {
                hosted.WaitForJobsToComplete = options.WaitForJobsToComplete;
                hosted.StartDelay = options.StartDelay;
                hosted.AwaitApplicationStarted = true;
            });
        }

        return services;
    }
}

/// <summary>防重复初始化的内部标记。</summary>
internal sealed class QuartzBoxBootstrapper
{
}
