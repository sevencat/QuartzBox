#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;

namespace Quartz;

internal sealed class TriggerListenerConfiguration
{
    public TriggerListenerConfiguration(
        Type listenerType,
        IMatcher<TriggerKey>[] matchers,
        string? optionsName = null,
        Func<IServiceProvider, ITriggerListener>? listenerFactory = null,
        ITriggerListener? listenerInstance = null)
    {
        ListenerType = listenerType;
        Matchers = matchers;
        OptionsName = optionsName ?? "";
        ListenerFactory = listenerFactory;
        ListenerInstance = listenerInstance;
    }

    public Type ListenerType { get; }
    public IMatcher<TriggerKey>[] Matchers { get; }
    public string OptionsName { get; }
    public Func<IServiceProvider, ITriggerListener>? ListenerFactory { get; }
    public ITriggerListener? ListenerInstance { get; }
}
