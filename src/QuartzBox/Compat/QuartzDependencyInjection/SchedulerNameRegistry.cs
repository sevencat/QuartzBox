#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;
using System.Collections.Generic;

namespace Quartz;

internal sealed class SchedulerNameRegistry
{
    private readonly List<string> names = new();

    public IReadOnlyList<string> Names => names;

    public void Add(string name)
    {
        if (names.Contains(name))
        {
            throw new ArgumentException($"A scheduler with name '{name}' has already been registered.", nameof(name));
        }

        names.Add(name);
    }
}
