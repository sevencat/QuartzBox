namespace QuartzBox;

using System.Threading.Channels;

/// <summary>
/// 任务日志的写队列：任务线程只入队，落库由 <see cref="JobLogFlushService"/> 批量完成，
/// 避免慢存储拖住任务。
/// </summary>
/// <remarks>
/// <b>本类不能依赖 <see cref="Microsoft.Extensions.Logging.ILogger"/></b>：
/// 它的上游是 <see cref="JobLoggingProvider"/>（注册在 DI 里的 <c>ILoggerProvider</c>），
/// 而 <c>ILoggerFactory</c> 在构造时要解析所有 provider——一旦这里注入 <c>ILogger</c>，
/// 就会形成 ILoggerFactory → ILoggerProvider → 本类 → ILogger → ILoggerFactory 的循环依赖。
/// 丢弃与失败的告警改由 <see cref="JobLogFlushService"/> 输出，它在容器建好之后才解析。
/// </remarks>
internal sealed class JobLogWriter
{
    private readonly Channel<JobLogEntry> channel;
    private readonly int capacity;
    private long enqueued;
    private long dropped;

    public JobLogWriter(QuartzBoxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        capacity = Math.Max(1, options.LogBufferCapacity);

        channel = Channel.CreateBounded<JobLogEntry>(new BoundedChannelOptions(capacity)
        {
            // 日志是可丢的：宁可丢最旧的，也不能阻塞任务。
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public ChannelReader<JobLogEntry> Reader => channel.Reader;

    /// <summary>队列容量。</summary>
    public int Capacity => capacity;

    /// <summary>已入队条数。</summary>
    public long Enqueued => Interlocked.Read(ref enqueued);

    /// <summary>被丢弃的条数（队列满时由 Channel 丢掉最旧的）。</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>尝试入队；队列满时由 Channel 丢弃最旧的，绝不阻塞调用方。</summary>
    public void TryWrite(JobLogEntry entry)
    {
        if (channel.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref enqueued);
            return;
        }

        Interlocked.Increment(ref dropped);
    }
}
