using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Quartz;
using Quartz.Simpl;
using Quartz.Spi;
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

        // 任务类型目录：宿主在配置委托里登记，这里按配置期实例注册（之后再登记也不会生效）。
        services.TryAddSingleton(options.JobCatalog);

        // Dashboard 的授权与内嵌资源：宿主可以注册自己的 IQuartzBoxAuthorizer 覆盖默认实现。
        services.TryAddSingleton<IQuartzBoxAuthorizer, LoopbackOrTokenAuthorizer>();
        services.TryAddSingleton<IWebUiAsset, EmbeddedWebUiAsset>();

        // 写操作的审计与暂停原因：默认进程内实现，可被宿主替换成数据库版本。
        services.TryAddSingleton<IQuartzBoxAuditStore, InMemoryQuartzBoxAuditStore>();
        services.TryAddSingleton<IQuartzBoxPauseReasonStore, InMemoryQuartzBoxPauseReasonStore>();

        var historyEnabled = options.EnableExecutionHistory;

        if (historyEnabled)
        {
            services.TryAddSingleton(options);
            services.TryAddSingleton<IJobExecutionStore>(static provider =>
            {
                var configured = provider.GetRequiredService<QuartzBoxOptions>();
                return new InMemoryJobExecutionStore(configured.HistoryCapacity, configured.HistoryRetention);
            });
            services.TryAddSingleton(static provider =>
            {
                var metrics = new QuartzBoxHistoryMetrics
                {
                    BufferCapacity = provider.GetRequiredService<QuartzBoxOptions>().HistoryBufferCapacity,
                };
                return metrics;
            });
            services.TryAddSingleton<JobExecutionWriter>();
            services.TryAddSingleton<QuartzBoxExecutionListener>();

            // 注意顺序：这两个托管服务必须在 QuartzHostedService 之前注册。
            // 宿主关停时按注册的逆序停止，于是 Quartz 先停（等待运行中的任务结束），
            // 写入与裁剪后停（把剩余记录落库）。
            services.AddHostedService(static provider => new JobExecutionFlushService(
                provider.GetRequiredService<JobExecutionWriter>(),
                provider.GetRequiredService<IJobExecutionStore>(),
                provider.GetRequiredService<QuartzBoxHistoryMetrics>(),
                provider.GetRequiredService<QuartzBoxOptions>(),
                provider.GetRequiredService<ILogger<JobExecutionFlushService>>()));

            services.AddHostedService(static provider => new JobExecutionRetentionService(
                provider.GetRequiredService<IJobExecutionStore>(),
                provider.GetRequiredService<QuartzBoxOptions>(),
                provider.GetRequiredService<ILogger<JobExecutionRetentionService>>()));
        }

        // 任务日志：IJobLogger 与 ILogger 旁路。日志挂在执行记录上展示，
        // 所以关掉执行历史时一起关掉，避免出现「有日志但没有执行记录可查」。
        var logsEnabled = historyEnabled && options.EnableJobLogs;

        if (logsEnabled)
        {
            services.TryAddSingleton<IJobLogStore>(static provider =>
            {
                var configured = provider.GetRequiredService<QuartzBoxOptions>();
                return new InMemoryJobLogStore(
                    configured.LogCapacityPerFiring,
                    configured.LogFiringCapacity,
                    configured.LogRetention);
            });

            services.TryAddSingleton<JobLogWriter>();

            // 实时日志的扇出中心：任务线程写入，SSE 端点订阅。
            // 宿主可以自己注册 IJobLogSink 覆盖（例如转发到自己的消息总线），
            // 覆盖后 /stream 端点会退化为「没有实时源」。
            services.TryAddSingleton<JobLogStreamHub>();
            services.TryAddSingleton<IJobLogSink>(static provider =>
                provider.GetRequiredService<JobLogStreamHub>());

            services.TryAddSingleton(static provider => new JobLogRecorder(
                provider.GetRequiredService<JobLogWriter>(),
                // IJobLogSink 是可选的：没注册时实时推送静默跳过。
                provider.GetService<IJobLogSink>()));
            services.TryAddSingleton<IJobLogger, JobLogger>();

            // 旁路 provider：注册成 ILoggerProvider 就会被默认的 LoggerFactory 收进管道。
            // TryAddEnumerable 保证重复调用 AddQuartzBox 不会挂两个。
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, JobLoggingProvider>());

            // 与执行历史同理：写队列与清理必须在 QuartzHostedService 之前注册，
            // 才能保证关停时 Quartz 先停、队列后停。
            services.AddHostedService(static provider => new JobLogFlushService(
                provider.GetRequiredService<JobLogWriter>(),
                provider.GetRequiredService<IJobLogStore>(),
                provider.GetRequiredService<QuartzBoxOptions>(),
                provider.GetRequiredService<ILogger<JobLogFlushService>>()));

            services.AddHostedService(static provider => new JobLogRetentionService(
                provider.GetRequiredService<IJobLogStore>(),
                provider.GetRequiredService<QuartzBoxOptions>(),
                provider.GetRequiredService<ILogger<JobLogRetentionService>>()));
        }

        // 任务进度：独立于日志与执行历史。进度只存在于运行期间，不落库，
        // 「运行中」页面本来就直接读 Quartz 的当前执行，没有历史也能展示。
        var progressEnabled = options.EnableJobProgress;

        if (progressEnabled)
        {
            services.TryAddSingleton<IJobProgressStore>(static provider =>
                new InMemoryJobProgressStore(provider.GetRequiredService<QuartzBoxOptions>().ProgressCapacity));

            services.TryAddSingleton<IJobProgress, JobProgressReporter>();
        }

        var instrumented = logsEnabled || progressEnabled;

        // 第二次调用 AddQuartz 只是追加配置，Quartz 的核心服务用 TryAdd 保护，不会重复注册。
        services.AddQuartz(quartz =>
        {
            options.ConfigureQuartz?.Invoke(quartz);

            // 通过工厂注册，监听器实例由容器解析（可注入 ILogger / 事件日志等）。
            quartz.AddSchedulerListener<QuartzBoxSchedulerListener>(
                static provider => provider.GetRequiredService<QuartzBoxSchedulerListener>());

            if (historyEnabled)
            {
                // 同一个单例同时挂到 job 监听器与 trigger 监听器上。
                quartz.AddJobListener<QuartzBoxExecutionListener>(
                    static provider => provider.GetRequiredService<QuartzBoxExecutionListener>());
                quartz.AddTriggerListener<QuartzBoxExecutionListener>(
                    static provider => provider.GetRequiredService<QuartzBoxExecutionListener>());
            }
        });

        if (instrumented)
        {
            // 作业工厂包一层，在 Execute 前后维护 firing 归属（AsyncLocal 只能向下传递，
            // 在监听器里设置传不进任务体，见 JobLoggingJobFactory 的说明）；
            // 执行结束时顺带清掉该 firing 的进度快照。
            // 只在宿主没换过自定义工厂时替换：换了的话我们不硬抢，旁路日志退化为无归属。
            var existing = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IJobFactory));

            if (existing is null || existing.ImplementationType == typeof(MicrosoftDependencyInjectionJobFactory))
            {
                services.Replace(ServiceDescriptor.Singleton<IJobFactory>(static provider =>
                    new JobLoggingJobFactory(
                        provider,
                        provider.GetRequiredService<IOptions<QuartzOptions>>(),
                        provider.GetService<IJobProgressStore>())));
            }
        }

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
