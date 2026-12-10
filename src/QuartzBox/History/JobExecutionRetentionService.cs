namespace QuartzBox;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 周期性按时间裁剪执行历史。只在存储实现了 <see cref="IJobExecutionRetentionStore"/>
/// 且配置了 <see cref="QuartzBoxOptions.HistoryRetention"/> 时才有实际动作。
/// </summary>
internal sealed class JobExecutionRetentionService : BackgroundService
{
    private readonly IJobExecutionStore store;
    private readonly QuartzBoxOptions options;
    private readonly ILogger<JobExecutionRetentionService> logger;

    public JobExecutionRetentionService(
        IJobExecutionStore store,
        QuartzBoxOptions options,
        ILogger<JobExecutionRetentionService> logger)
    {
        this.store = store;
        this.options = options;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.HistoryRetention is not { } retention || store is not IJobExecutionRetentionStore retentionStore)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.HistorySweepInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var removed = await retentionStore
                    .DeleteOlderThanAsync(DateTimeOffset.UtcNow - retention, stoppingToken)
                    .ConfigureAwait(false);

                if (removed > 0)
                {
                    logger.LogDebug("Removed {Count} execution history entries older than {Retention}.", removed, retention);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to trim execution history.");
            }
        }
    }
}
