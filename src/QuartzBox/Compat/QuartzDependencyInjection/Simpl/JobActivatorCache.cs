#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;
using System.Collections.Concurrent;

using Microsoft.Extensions.DependencyInjection;

namespace Quartz.Simpl;

internal sealed class JobActivatorCache
{
    private readonly ConcurrentDictionary<Type, ObjectFactory> activatorCache = new();
    private readonly Func<Type, ObjectFactory> createFactory = type => ActivatorUtilities.CreateFactory(type, Type.EmptyTypes);

    public IJob CreateInstance(IServiceProvider serviceProvider, Type jobType)
    {
        if (serviceProvider is null)
        {
            throw new ArgumentNullException(nameof(serviceProvider));
        }

        if (jobType is null)
        {
            throw new ArgumentNullException(nameof(jobType));
        }

        var factory = activatorCache.GetOrAdd(jobType, createFactory);
        return (IJob)factory(serviceProvider, null);
    }
}
