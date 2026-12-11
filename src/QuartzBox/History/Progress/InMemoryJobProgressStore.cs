namespace QuartzBox;

/// <summary>
/// 进程内进度存储：每个 firing 只保留最新一条快照，并按容量淘汰最久未更新的。
/// </summary>
/// <remarks>
/// <para>
/// 正常情况下字典里只有「正在运行」的 firing，数量受并发度限制；
/// 容量上限是兜底：万一某次执行的收尾清理没跑到（例如进程被强杀前的外部实现异常），
/// 也不会无限增长。
/// </para>
/// <para>
/// 进程重启即清空。这符合进度的语义——重启之后那次执行已经不存在了。
/// </para>
/// </remarks>
public sealed class InMemoryJobProgressStore : IJobProgressStore
{
    private readonly int capacity;
    private readonly object gate = new();

    /// <summary>firing → 链表节点，用于 O(1) 更新与淘汰。</summary>
    private readonly Dictionary<string, LinkedListNode<JobProgressSnapshot>> byFiring = new(StringComparer.Ordinal);

    /// <summary>按最后更新时间排序；尾部是最新。</summary>
    private readonly LinkedList<JobProgressSnapshot> order = new();

    private long updated;
    private long evicted;

    /// <summary>创建内存进度存储。</summary>
    /// <param name="capacity">同时跟踪的 firing 上限；超出时淘汰最久未更新的。</param>
    public InMemoryJobProgressStore(int capacity = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        this.capacity = capacity;
    }

    /// <summary>累计写入次数（含覆盖）。</summary>
    public long Updated => Interlocked.Read(ref updated);

    /// <summary>因容量超限被淘汰的 firing 数。</summary>
    public long Evicted => Interlocked.Read(ref evicted);

    /// <summary>当前跟踪的 firing 数。</summary>
    public int Count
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
    public void Write(JobProgressSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var id = snapshot.FireInstanceId;

        if (string.IsNullOrEmpty(id))
        {
            // 没有 firing 归属的进度无法关联到执行记录，直接忽略。
            return;
        }

        lock (gate)
        {
            if (byFiring.TryGetValue(id, out var node))
            {
                // 覆盖内容，并把它挪到「最近更新」的一端。
                node.Value = snapshot;
                order.Remove(node);
                order.AddLast(node);
            }
            else
            {
                node = order.AddLast(snapshot);
                byFiring[id] = node;

                while (order.Count > capacity)
                {
                    var oldest = order.First;

                    if (oldest is null)
                    {
                        break;
                    }

                    order.RemoveFirst();
                    byFiring.Remove(oldest.Value.FireInstanceId);
                    Interlocked.Increment(ref evicted);
                }
            }

            Interlocked.Increment(ref updated);
        }
    }

    /// <inheritdoc />
    public JobProgressSnapshot? Read(string fireInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fireInstanceId);

        lock (gate)
        {
            return byFiring.TryGetValue(fireInstanceId, out var node) ? node.Value : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, JobProgressSnapshot> ReadMany(IEnumerable<string> fireInstanceIds)
    {
        ArgumentNullException.ThrowIfNull(fireInstanceIds);

        var result = new Dictionary<string, JobProgressSnapshot>(StringComparer.Ordinal);

        lock (gate)
        {
            foreach (var id in fireInstanceIds)
            {
                if (!string.IsNullOrEmpty(id) && byFiring.TryGetValue(id, out var node))
                {
                    result[id] = node.Value;
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    public void Remove(string fireInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fireInstanceId);

        lock (gate)
        {
            if (byFiring.Remove(fireInstanceId, out var node))
            {
                order.Remove(node);
            }
        }
    }
}
