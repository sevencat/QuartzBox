#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;

namespace Quartz;

internal sealed class SchedulerListenerConfiguration
{
    public SchedulerListenerConfiguration(
        Type listenerType,
        string? optionsName = null,
        Func<IServiceProvider, ISchedulerListener>? listenerFactory = null,
        ISchedulerListener? listenerInstance = null)
    {
        ListenerType = listenerType;
        OptionsName = optionsName ?? "";
        ListenerFactory = listenerFactory;
        ListenerInstance = listenerInstance;
    }

    public Type ListenerType { get; }
    public string OptionsName { get; }
    public Func<IServiceProvider, ISchedulerListener>? ListenerFactory { get; }
    public ISchedulerListener? ListenerInstance { get; }
}
