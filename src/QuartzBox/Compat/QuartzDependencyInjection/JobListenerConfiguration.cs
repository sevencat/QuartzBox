#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;

namespace Quartz;

internal sealed class JobListenerConfiguration
{
    public JobListenerConfiguration(
        Type listenerType,
        IMatcher<JobKey>[] matchers,
        string? optionsName = null,
        Func<IServiceProvider, IJobListener>? listenerFactory = null,
        IJobListener? listenerInstance = null)
    {
        ListenerType = listenerType;
        Matchers = matchers;
        OptionsName = optionsName ?? "";
        ListenerFactory = listenerFactory;
        ListenerInstance = listenerInstance;
    }

    public Type ListenerType { get; }
    public IMatcher<JobKey>[] Matchers { get; }
    public string OptionsName { get; }
    public Func<IServiceProvider, IJobListener>? ListenerFactory { get; }
    public IJobListener? ListenerInstance { get; }
}
