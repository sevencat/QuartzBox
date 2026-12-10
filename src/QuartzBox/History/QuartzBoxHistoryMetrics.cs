namespace QuartzBox;

/// <summary>
/// 执行历史的运行时计数，供 Dashboard 的 meta 接口展示。
/// 计数器只增不减，进程重启归零。
/// </summary>
public sealed class QuartzBoxHistoryMetrics
{
    private long enqueued;
    private long dropped;
    private long flushed;
    private long failed;

    /// <summary>写队列容量。</summary>
    public int BufferCapacity { get; internal set; }

    /// <summary>已入队条数。</summary>
    public long Enqueued => Interlocked.Read(ref enqueued);

    /// <summary>因队列满而丢弃的条数。</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>已成功落库的条数。</summary>
    public long Flushed => Interlocked.Read(ref flushed);

    /// <summary>落库失败的次数。</summary>
    public long Failed => Interlocked.Read(ref failed);

    internal void OnEnqueued() => Interlocked.Increment(ref enqueued);

    internal void OnDropped() => Interlocked.Increment(ref dropped);

    internal void OnFailed() => Interlocked.Increment(ref failed);

    internal void OnFlushed(int count) => Interlocked.Add(ref flushed, count);
}
