namespace QuartzBox;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 把日志队列里的条目写入 <see cref="IJobLogStore"/>。
/// </summary>
/// <remarks>
/// <para>
/// 与执行历史的写队列一样，本服务必须注册在 <c>QuartzHostedService</c> <b>之前</b>：
/// 关停时按逆序停止，于是 Quartz 先停（任务跑完并写完日志），本服务后停（把剩余日志落库）。
/// </para>
/// <para>
/// 存储抛出的异常在这里吞掉并记日志：日志是附加功能，不能让宿主关停失败。
/// </para>
/// </remarks>
internal sealed class JobLogFlushService : BackgroundService
{
    private readonly JobLogWriter writer;
    private readonly IJobLogStore store;
    private readonly ILogger<JobLogFlushService> logger;
    private readonly TimeSpan interval;
    private long lastReportedDropped;

    public JobLogFlushService(
        JobLogWriter writer,
        IJobLogStore store,
        QuartzBoxOptions options,
        ILogger<JobLogFlushService> logger)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        this.writer = writer;
        this.store = store;
        this.logger = logger;
        interval = options.LogFlushInterval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await DrainAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // 关停前把队列清空；Quartz 已在此之前停止并等待运行中的任务结束。
        await DrainAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        // 队列满时 Channel 会静默丢最旧的；这里在落库间隙把丢包数报到宿主日志里，
        // 让「日志怎么少了几条」有据可查。不用每次判断，只在与上次不同时提示。
        if (writer.Dropped > lastReportedDropped)
        {
            lastReportedDropped = writer.Dropped;
            logger.LogWarning(
                "Job log buffer dropped {Dropped} entries so far (capacity {Capacity}). "
                + "Raise QuartzBoxOptions.LogBufferCapacity or lower the log volume.",
                lastReportedDropped,
                writer.Capacity);
        }

        while (writer.Reader.TryRead(out var entry))
        {
            try
            {
                await store.AppendAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Failed to persist job log for firing {FireInstanceId}.",
                    entry.FireInstanceId);
            }
        }
    }
}

/// <summary>
/// 周期清理过期日志。只在存储实现了 <see cref="IJobLogRetentionStore"/>
/// 且配置了 <see cref="QuartzBoxOptions.LogRetention"/> 时才有实际动作。
/// </summary>
internal sealed class JobLogRetentionService : BackgroundService
{
    private readonly IJobLogStore store;
    private readonly QuartzBoxOptions options;
    private readonly ILogger<JobLogRetentionService> logger;

    public JobLogRetentionService(
        IJobLogStore store,
        QuartzBoxOptions options,
        ILogger<JobLogRetentionService> logger)
    {
        this.store = store;
        this.options = options;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.LogRetention is not { } retention || store is not IJobLogRetentionStore retentionStore)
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
                    logger.LogDebug("Removed {Count} job log entries older than {Retention}.", removed, retention);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to trim job logs.");
            }
        }
    }
}
