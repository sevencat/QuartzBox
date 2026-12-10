#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;

using Microsoft.Extensions.DependencyInjection;

using Quartz.Simpl;
using Quartz.Spi;

namespace Quartz;

public interface IServiceCollectionQuartzConfigurator : IPropertyConfigurer, IPropertyConfigurationRoot
{
    internal IServiceCollection Services { get; }

    internal string OptionsName { get; }

    void UseTypeLoader<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>() where T : ITypeLoadHelper;

    void UseSimpleTypeLoader();

    /// <inheritdoc cref="SchedulerBuilder.SchedulerId"/>
    string SchedulerId { set; }

    /// <inheritdoc cref="SchedulerBuilder.SchedulerName"/>
    string SchedulerName { set; }

    /// <inheritdoc cref="SchedulerBuilder.MisfireThreshold"/>
    TimeSpan MisfireThreshold { set; }

    /// <inheritdoc cref="SchedulerBuilder.InterruptJobsOnShutdown"/>
    bool InterruptJobsOnShutdown { set; }

    /// <inheritdoc cref="SchedulerBuilder.InterruptJobsOnShutdownWithWait"/>
    bool InterruptJobsOnShutdownWithWait { set; }

    /// <inheritdoc cref="SchedulerBuilder.MaxBatchSize"/>
    int MaxBatchSize { set; }

    /// <inheritdoc cref="SchedulerBuilder.BatchTriggerAcquisitionFireAheadTimeWindow"/>
    TimeSpan BatchTriggerAcquisitionFireAheadTimeWindow { set; }

    /// <inheritdoc cref="SchedulerBuilder.CheckConfiguration"/>
    bool CheckConfiguration { set; }

    /// <summary>
    /// Configure custom job factory.
    /// </summary>
    void UseJobFactory<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Action<JobFactoryOptions>? configure = null) where T : class, IJobFactory;

    /// <summary>
    /// Use <see cref="MicrosoftDependencyInjectionJobFactory"/> to produce Quartz jobs.
    /// </summary>
    [Obsolete("MicrosoftDependencyInjectionJobFactory is the default for DI configuration, this method will be removed later on")]
    void UseMicrosoftDependencyInjectionJobFactory(Action<JobFactoryOptions>? configure = null);

    void UseInMemoryStore(Action<SchedulerBuilder.InMemoryStoreOptions>? configure = null);
    void UsePersistentStore(Action<SchedulerBuilder.PersistentStoreOptions> configure);
    void UsePersistentStore<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Action<SchedulerBuilder.PersistentStoreOptions> configure) where T : class, IJobStore;

    void UseThreadPool<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Action<SchedulerBuilder.ThreadPoolOptions>? configure = null) where T : class, IThreadPool;
    void UseDefaultThreadPool(int maxConcurrency, Action<SchedulerBuilder.ThreadPoolOptions>? configure = null);
    void UseDefaultThreadPool(Action<SchedulerBuilder.ThreadPoolOptions>? configure = null);
    void UseZeroSizeThreadPool(Action<SchedulerBuilder.ThreadPoolOptions>? configure = null);
    void UseDedicatedThreadPool(int maxConcurrency, Action<SchedulerBuilder.ThreadPoolOptions>? configure = null);
    void UseDedicatedThreadPool(Action<SchedulerBuilder.ThreadPoolOptions>? configure = null);

    void AddSchedulerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>() where T : class, ISchedulerListener;
    void AddSchedulerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(T implementationInstance) where T : class, ISchedulerListener;
    void AddSchedulerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Func<IServiceProvider, T> implementationFactory) where T : class, ISchedulerListener;

    void AddJobListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(params IMatcher<JobKey>[] matchers) where T : class, IJobListener;
    void AddJobListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(T implementationInstance, params IMatcher<JobKey>[] matchers) where T : class, IJobListener;
    void AddJobListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Func<IServiceProvider, T> implementationFactory, params IMatcher<JobKey>[] matchers) where T : class, IJobListener;

    void AddTriggerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(params IMatcher<TriggerKey>[] matchers) where T : class, ITriggerListener;
    void AddTriggerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(T implementationInstance, params IMatcher<TriggerKey>[] matchers) where T : class, ITriggerListener;
    void AddTriggerListener<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]
        T>(Func<IServiceProvider, T> implementationFactory, params IMatcher<TriggerKey>[] matchers) where T : class, ITriggerListener;
}
