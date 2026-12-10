#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using Quartz.Impl.AdoJobStore.Common;

namespace Quartz;

public static class AdoProviderOptionsExtensions
{
#if NET8_0_OR_GREATER
    /// <summary>
    /// Use a <see cref="DataSourceDbProvider"/>. Requires <see cref="ServiceCollectionExtensions.AddDataSourceProvider"/> to have been called.
    /// </summary>
    public static void UseDataSourceConnectionProvider(this SchedulerBuilder.AdoProviderOptions options)
    {
        options.UseConnectionProvider<DataSourceDbProvider>();
    }
#endif
}