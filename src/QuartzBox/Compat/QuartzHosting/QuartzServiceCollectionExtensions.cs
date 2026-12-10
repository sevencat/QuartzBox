#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Quartz;

public static class QuartzServiceCollectionExtensions
{
    public static IServiceCollection AddQuartzHostedService(
        this IServiceCollection services,
        Action<QuartzHostedServiceOptions>? configure = null)
    {
        if (configure != null)
        {
            services.Configure(configure);
        }

        // Only register the default QuartzHostedService if a default ISchedulerFactory was registered
        // (i.e., user called the unnamed AddQuartz() overload). We cannot register it unconditionally
        // because QuartzHostedService requires ISchedulerFactory as a constructor dependency --
        // the DI container would fail at host startup when only named schedulers are used.
        // This means AddQuartz() must be called before AddQuartzHostedService() for the default scheduler.
        if (services.Any(d => d.ServiceType == typeof(ISchedulerFactory)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, QuartzHostedService>());
        }

        // 命名调度器（AddQuartz("name", ...)）由 Quartz.Extensions.DependencyInjection 内部类型
        // 支撑，本项目内置版本只覆盖默认调度器；命名调度器的托管启动留待后续版本。
        return services;
    }
}
