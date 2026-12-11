namespace QuartzBox;

using System.Collections.Concurrent;

/// <summary>
/// 进程内日志存储：按 firing 分组，每组保留最近 N 条，并限制最多保留多少个 firing。
/// </summary>
/// <remarks>
/// <para>
/// 两层上限是必要的：只限制总条数会让一个刷屏的任务挤掉其他任务的全部日志；
/// 只限制 firing 数又挡不住单次执行打几万行。
/// </para>
/// <para>
/// 进程重启即清空。需要跨重启保留时换成外部存储实现。
/// </para>
/// </remarks>
public sealed class InMemoryJobLogStore : IJobLogStore, IJobLogRetentionStore
{
    private readonly int perFiringCapacity;
    private readonly int firingCapacity;
    private readonly TimeSpan? retention;

    private readonly object gate = new();
    private readonly Dictionary<string, Queue<JobLogEntry>> byFiring = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();

    private long appended;
    private long dropped;

    /// <summary>创建内存日志存储。</summary>
    /// <param name="perFiringCapacity">每次执行最多保留的条数。</param>
    /// <param name="firingCapacity">最多保留多少次执行的日志；超出时淘汰最久未写入的。</param>
    /// <param name="retention">按时间裁剪；<see langword="null"/> 表示不按时间裁剪。</param>
    public InMemoryJobLogStore(
        int perFiringCapacity = 200,
        int firingCapacity = 500,
        TimeSpan? retention = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(perFiringCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(firingCapacity, 1);

        this.perFiringCapacity = perFiringCapacity;
        this.firingCapacity = firingCapacity;
        this.retention = retention;
    }

    /// <summary>已写入的条数（含被淘汰的）。</summary>
    public long Appended => Interlocked.Read(ref appended);

    /// <summary>因单次执行容量超限而丢弃的条数。</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>当前保留的 firing 数。</summary>
    public int FiringCount
    {
        get
        {
            lock (gate)
            {
                return byFiring.Count;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask AppendAsync(JobLogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var id = entry.FireInstanceId;

        if (string.IsNullOrEmpty(id))
        {
            // 没有 firing 归属的日志无法关联到执行记录，直接丢弃。
            Interlocked.Increment(ref dropped);
            return ValueTask.CompletedTask;
        }

        lock (gate)
        {
            if (!byFiring.TryGetValue(id, out var queue))
            {
                queue = new Queue<JobLogEntry>(Math.Min(perFiringCapacity, 64));
                byFiring[id] = queue;
                order.AddLast(id);

                // 超出 firing 上限：淘汰最久没写入的那次执行。
                while (order.Count > firingCapacity)
                {
                    var oldest = order.First;
                    if (oldest is null)
                    {
                        break;
                    }

                    order.RemoveFirst();
                    byFiring.Remove(oldest.Value);
                }
            }

            if (queue.Count >= perFiringCapacity)
            {
                // 环形：丢掉最旧的，保留最近的（排查问题看的是最后发生了什么）。
                queue.Dequeue();
                Interlocked.Increment(ref dropped);
            }

            queue.Enqueue(entry);
            Interlocked.Increment(ref appended);

            if (retention is { } window)
            {
                TrimExpired(entry.TimestampUtc - window);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<JobLogEntry>> ReadAsync(
        string fireInstanceId,
        int limit = JobLogQuery.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fireInstanceId);

        var take = JobLogQuery.Normalize(limit);

        lock (gate)
        {
            if (!byFiring.TryGetValue(fireInstanceId, out var queue))
            {
                return ValueTask.FromResult<IReadOnlyList<JobLogEntry>>(Array.Empty<JobLogEntry>());
            }

            // Queue 是入队顺序，即时间顺序；超出上限时取最后 take 条。
            var all = queue.ToArray();
            var start = Math.Max(0, all.Length - take);

            return ValueTask.FromResult<IReadOnlyList<JobLogEntry>>(all[start..]);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            return ValueTask.FromResult(TrimExpired(olderThanUtc));
        }
    }

    /// <summary>删掉某次执行的全部日志（执行记录被清理时用）。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    public void RemoveFiring(string fireInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fireInstanceId);

        lock (gate)
        {
            if (byFiring.Remove(fireInstanceId))
            {
                order.Remove(fireInstanceId);
            }
        }
    }

    private int TrimExpired(DateTimeOffset cutoff)
    {
        var removed = 0;
        var node = order.First;

        while (node is not null)
        {
            var next = node.Next;

            if (!byFiring.TryGetValue(node.Value, out var queue))
            {
                order.Remove(node);
                node = next;
                continue;
            }

            while (queue.Count > 0 && queue.Peek().TimestampUtc < cutoff)
            {
                queue.Dequeue();
                removed++;
            }

            if (queue.Count == 0)
            {
                byFiring.Remove(node.Value);
                order.Remove(node);
            }

            node = next;
        }

        return removed;
    }
}
