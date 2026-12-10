namespace QuartzBox;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 把执行历史队列里的记录批量写入 <see cref="IJobExecutionStore"/>。
/// </summary>
/// <remarks>
/// <para>
/// 注册顺序很重要：本服务必须<b>先</b>于 <c>QuartzHostedService</c> 注册，
/// 这样关停顺序是 Quartz 先停（等运行中的任务结束）、本服务后停（把剩余记录写完）。
/// </para>
/// <para>
/// 存储抛出的异常在这里被吞掉并记日志：历史是附加功能，不能影响调度。
/// </para>
/// </remarks>
internal sealed class JobExecutionFlushService : BackgroundService
{
    private readonly JobExecutionWriter writer;
    private readonly IJobExecutionStore store;
    private readonly QuartzBoxHistoryMetrics metrics;
    private readonly ILogger<JobExecutionFlushService> logger;
    private readonly TimeSpan interval;

    public JobExecutionFlushService(
        JobExecutionWriter writer,
        IJobExecutionStore store,
        QuartzBoxHistoryMetrics metrics,
        QuartzBoxOptions options,
        ILogger<JobExecutionFlushService> logger)
    {
        this.writer = writer;
        this.store = store;
        this.metrics = metrics;
        this.logger = logger;
        interval = options.HistoryFlushInterval;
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
        var written = 0;

        while (writer.Reader.TryRead(out var record))
        {
            try
            {
                await store.SaveAsync(record, cancellationToken).ConfigureAwait(false);
                written++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                metrics.OnFailed();
                logger.LogWarning(
                    exception,
                    "Failed to persist execution history for job {JobGroup}.{JobName}.",
                    record.JobGroup,
                    record.JobName);
            }
        }

        if (written > 0)
        {
            writer.OnFlushed(written);
        }
    }
}
