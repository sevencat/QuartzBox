namespace QuartzBox;

using System.Threading.Channels;

/// <summary>
/// 把任务日志按 firing 分发给正在看的浏览器。
/// </summary>
/// <remarks>
/// <para>
/// 这是 <see cref="IJobLogSink"/> 的默认实现，被 <see cref="JobLogRecorder"/> 在每次记录日志时调用
/// （入库之前，所以标记 <see cref="JobLogPersist.Transient"/> 的日志也能实时看到）。
/// </para>
/// <para>
/// <b>写入方是任务线程</b>，因此 <see cref="Write"/> 必须是非阻塞的：每个订阅者一个有界队列，
/// 满了就丢最旧的。慢的浏览器只会丢掉自己的一部分实时日志，绝不会拖慢任务。
/// </para>
/// <para>
/// 订阅的生命周期由调用方负责：SSE 请求结束时必须 <c>Dispose</c>，否则队列会一直留着。
/// </para>
/// </remarks>
internal sealed class JobLogStreamHub : IJobLogSink
{
    /// <summary>每个订阅者最多缓冲多少条。前端消费不过来时丢最旧的。</summary>
    private const int PerSubscriberCapacity = 512;

    /// <summary>同一次 firing 最多允许多少个订阅者（防止异常客户端把内存撑爆）。</summary>
    internal const int MaxSubscribersPerFiring = 32;

    private readonly object gate = new();
    private readonly Dictionary<string, List<Subscriber>> byFiring = new(StringComparer.Ordinal);
    private long dropped;

    /// <summary>累计因为某个订阅者的队列满而丢掉的条数。</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>当前订阅总数（诊断用）。</summary>
    public int SubscriberCount
    {
        get
        {
            lock (gate)
            {
                var total = 0;

                foreach (var list in byFiring.Values)
                {
                    total += list.Count;
                }

                return total;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 没有订阅者时几乎零开销（一次字典查找）。<see cref="JobLogRecorder"/> 已经用 try/catch 包住，
    /// 这里的任何异常都不会回到任务体。
    /// </remarks>
    public void Write(JobLogEntry entry)
    {
        var id = entry.FireInstanceId;

        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        Subscriber[] targets;

        lock (gate)
        {
            // 绝大多数执行没有人盯着，这里直接返回，不分配任何东西。
            if (!byFiring.TryGetValue(id, out var list) || list.Count == 0)
            {
                return;
            }

            targets = [.. list];
        }

        foreach (var target in targets)
        {
            // 非阻塞：队列满时由 Channel 丢掉最旧的。
            target.TryWrite(entry);
        }
    }

    /// <summary>订阅某次执行的日志。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    /// <returns>订阅令牌；<c>Dispose</c> 后不再收到日志。</returns>
    /// <exception cref="InvalidOperationException">同一次执行的订阅数已达上限。</exception>
    public Subscriber Subscribe(string fireInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fireInstanceId);

        lock (gate)
        {
            if (!byFiring.TryGetValue(fireInstanceId, out var list))
            {
                list = [];
                byFiring[fireInstanceId] = list;
            }

            if (list.Count >= MaxSubscribersPerFiring)
            {
                throw new InvalidOperationException(
                    $"Too many live log subscribers for firing '{fireInstanceId}' (max {MaxSubscribersPerFiring}).");
            }

            var subscriber = new Subscriber(this, fireInstanceId);
            list.Add(subscriber);

            return subscriber;
        }
    }

    /// <summary>累加一次「因为订阅者消费不过来而丢掉的日志」。</summary>
    internal void OnDropped() => Interlocked.Increment(ref dropped);

    private void Remove(Subscriber subscriber)
    {        lock (gate)
        {
            if (!byFiring.TryGetValue(subscriber.FireInstanceId, out var list))
            {
                return;
            }

            list.Remove(subscriber);

            // 最后一个观众走了就把 key 也删掉，字典不随执行次数增长。
            if (list.Count == 0)
            {
                byFiring.Remove(subscriber.FireInstanceId);
            }
        }
    }

    /// <summary>一个订阅：一个有界队列加移除自身的逻辑。</summary>
    internal sealed class Subscriber : IDisposable
    {
        private readonly JobLogStreamHub owner;
        private readonly Channel<JobLogEntry> channel;
        private int disposed;

        internal Subscriber(JobLogStreamHub owner, string fireInstanceId)
        {
            this.owner = owner;

            FireInstanceId = fireInstanceId;

            channel = Channel.CreateBounded<JobLogEntry>(new BoundedChannelOptions(PerSubscriberCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        }

        /// <summary>所属的 firing。</summary>
        public string FireInstanceId { get; }

        /// <summary>日志流。</summary>
        public ChannelReader<JobLogEntry> Reader => channel.Reader;

        /// <remarks>
        /// <b>不能在返回值上判断是否丢包</b>：<see cref="BoundedChannelFullMode.DropOldest"/> 下
        /// <c>TryWrite</c> 总是返回 <see langword="true"/>，它是先丢最旧的再写入新值。
        /// 这里用队列长度做近似计数——并发写入时可能少算几条，只用于诊断提示，不影响正确性。
        /// </remarks>
        internal bool TryWrite(JobLogEntry entry)
        {
            if (Reader.CanCount && Reader.Count >= PerSubscriberCapacity)
            {
                owner.OnDropped();
            }

            return channel.Writer.TryWrite(entry);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            // 先结束写入端，让还在 WaitToReadAsync 的读取方拿到 false 而不是无限等。
            channel.Writer.TryComplete();
            owner.Remove(this);
        }
    }
}
