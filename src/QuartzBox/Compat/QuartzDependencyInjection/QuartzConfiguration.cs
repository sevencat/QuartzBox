#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using Microsoft.Extensions.Options;

namespace Quartz;

/// <summary>
/// This class is responsible for ensuring that configuration is valid.
/// </summary>
internal sealed class QuartzConfiguration : IPostConfigureOptions<QuartzOptions>
{
    public void PostConfigure(string? name, QuartzOptions options)
    {
    }
}
