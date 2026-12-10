namespace QuartzBox;

using System.Threading.Channels;

using Microsoft.Extensions.Logging;

/// <summary>
/// 执行历史的写队列。监听器只负责入队，真正落库由后台的
/// <see cref="JobExecutionFlushService"/> 完成，避免慢存储拖住任务线程。
/// </summary>
internal sealed class JobExecutionWriter
{
    private readonly Channel<JobExecutionRecord> channel;
    private readonly QuartzBoxHistoryMetrics metrics;
    private readonly ILogger<JobExecutionWriter> logger;

    public JobExecutionWriter(QuartzBoxOptions options, QuartzBoxHistoryMetrics metrics, ILogger<JobExecutionWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        this.metrics = metrics;
        this.logger = logger;

        channel = Channel.CreateBounded<JobExecutionRecord>(new BoundedChannelOptions(Math.Max(1, options.HistoryBufferCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    internal ChannelReader<JobExecutionRecord> Reader => channel.Reader;

    /// <summary>尝试入队；队列已满时丢弃并计数，绝不阻塞调用方。</summary>
    public void TryWrite(JobExecutionRecord record)
    {
        if (channel.Writer.TryWrite(record))
        {
            metrics.OnEnqueued();
            return;
        }

        metrics.OnDropped();

        // 丢弃是设计内的降级；只在第一次发生时提示，避免刷屏。
        if (metrics.Dropped == 1)
        {
            logger.LogWarning(
                "Execution history buffer is full ({Capacity}); further records are dropped. "
                + "Raise QuartzBoxOptions.HistoryBufferCapacity or use a faster IJobExecutionStore.",
                metrics.BufferCapacity);
        }
    }

    internal void OnFlushed(int count) => metrics.OnFlushed(count);
}
