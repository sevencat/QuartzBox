#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Quartz.Spi;
using Quartz.Xml;

namespace Quartz;

/// <summary>
/// Reuse logic for adding and removing items by using XMLSchedulingDataProcessor.
/// </summary>
internal sealed class ContainerConfigurationProcessor : XMLSchedulingDataProcessor
{
    private readonly IOptions<QuartzOptions> options;
    private readonly ILogger<ContainerConfigurationProcessor> logger;

    public ContainerConfigurationProcessor(
        ITypeLoadHelper typeLoadHelper,
        IOptions<QuartzOptions> options,
        ILogger<ContainerConfigurationProcessor> logger)
        : base(typeLoadHelper)
    {
        this.options = options;
        this.logger = logger;
    }

    public override bool OverWriteExistingData => options.Value.Scheduling.OverWriteExistingData;
    public override bool IgnoreDuplicates => options.Value.Scheduling.IgnoreDuplicates;
    public override bool ScheduleTriggerRelativeToReplacedTrigger => options.Value.Scheduling.ScheduleTriggerRelativeToReplacedTrigger;

    protected override IReadOnlyList<IJobDetail> LoadedJobs => options.Value.JobDetails;
    protected override IReadOnlyList<ITrigger> LoadedTriggers => options.Value.Triggers;

    /// <summary>
    /// Schedules the registered jobs and triggers, then warns once for each registration whose job or
    /// trigger was stored under a generated key, when the store keeps it.
    /// </summary>
    /// <remarks>
    /// A generated key is new on every start, so a persistent store finds nothing to replace and keeps
    /// another copy each time, and every copy of a trigger fires. The in-memory store starts empty, which
    /// makes the same key harmless there.
    /// </remarks>
    public override async Task ScheduleJobs(IScheduler sched, CancellationToken cancellationToken = default)
    {
        await base.ScheduleJobs(sched, cancellationToken).ConfigureAwait(false);

        List<GeneratedIdentity> generatedIdentities = options.Value.generatedIdentities;
        if (generatedIdentities.Count == 0)
        {
            return;
        }

        SchedulerMetaData metaData = await sched.GetMetaData(cancellationToken).ConfigureAwait(false);
        if (!metaData.JobStoreSupportsPersistence)
        {
            return;
        }

        // 原实现用 Quartz 内部的 ILog/LogProvider 取 logger；改用容器里的 ILogger，语义一致。
        foreach (GeneratedIdentity identity in generatedIdentities)
        {
            logger.LogWarning(
                "{Registration} gave its {Kind} no identity, so it was stored under the generated key "
                + "'{Key}'. A persistent store keeps it, so each start adds another copy, and every copy of a "
                + "trigger fires. Give it a stable key with WithIdentity(...)",
                identity.Registration,
                identity.Kind,
                identity.Key);
        }
    }
}
