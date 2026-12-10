namespace QuartzBox;

/// <summary>
/// 进程内执行历史：只保留最近若干条，超过容量时丢弃最旧的；可选按时间裁剪。
/// 进程重启即清空。需要跨重启保留时替换成外部存储实现。
/// </summary>
public sealed class InMemoryJobExecutionStore : IJobExecutionStore, IJobExecutionStatisticsStore, IJobExecutionRetentionStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, LinkedListNode<JobExecutionRecord>> index;
    private readonly LinkedList<JobExecutionRecord> ordered = new();
    private readonly int capacity;
    private readonly TimeSpan? retention;

    /// <summary>创建内存存储。</summary>
    /// <param name="capacity">最多保留的条数，必须大于 0。</param>
    /// <param name="retention">按时间裁剪；<see langword="null"/> 表示不按时间裁剪。</param>
    public InMemoryJobExecutionStore(int capacity = 10000, TimeSpan? retention = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        this.capacity = capacity;
        this.retention = retention;
        index = new Dictionary<string, LinkedListNode<JobExecutionRecord>>(Math.Min(capacity, 1024), StringComparer.Ordinal);
    }

    /// <summary>当前条数。</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return ordered.Count;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (gate)
        {
            if (index.TryGetValue(record.Id, out var existing))
            {
                // upsert：保持原位置，只替换内容。
                existing.Value = record;
                return ValueTask.CompletedTask;
            }

            if (ordered.Count >= capacity)
            {
                var oldest = ordered.First;
                if (oldest is not null)
                {
                    index.Remove(oldest.Value.Id);
                    ordered.RemoveFirst();
                }
            }

            index[record.Id] = ordered.AddLast(record);

            if (retention is { } window)
            {
                TrimExpired(record.StartedAtUtc - window);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        lock (gate)
        {
            return ValueTask.FromResult(index.TryGetValue(id, out var node) ? node.Value : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (page, pageSize) = query.Normalize();

        lock (gate)
        {
            var matched = new List<JobExecutionRecord>();

            foreach (var record in ordered)
            {
                if (query.Matches(record))
                {
                    matched.Add(record);
                }
            }

            // 默认最新在前。
            if (!query.OldestFirst)
            {
                matched.Reverse();
            }

            var items = matched
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToArray();

            return ValueTask.FromResult(new PagedResult<JobExecutionRecord>(items, matched.Count, page, pageSize));
        }
    }

    /// <inheritdoc />
    public ValueTask<JobExecutionStatistics> GetStatisticsAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        lock (gate)
        {
            var matched = new List<JobExecutionRecord>();
            foreach (var record in ordered)
            {
                if (query.Matches(record))
                {
                    matched.Add(record);
                }
            }

            if (matched.Count == 0)
            {
                return ValueTask.FromResult(new JobExecutionStatistics(0, 0, 0, 0, 0, null, null, null, null, 0));
            }

            var succeeded = 0;
            var failed = 0;
            var cancelled = 0;
            var running = 0;
            var durations = new List<double>(matched.Count);
            DateTimeOffset? lastSucceeded = null;
            DateTimeOffset? lastFailed = null;

            foreach (var record in matched)
            {
                switch (record.Status)
                {
                    case JobExecutionStatus.Succeeded:
                        succeeded++;
                        if (record.FinishedAtUtc is { } finished && (lastSucceeded is null || finished > lastSucceeded))
                        {
                            lastSucceeded = finished;
                        }

                        break;
                    case JobExecutionStatus.Failed:
                        failed++;
                        if (record.FinishedAtUtc is { } failedAt && (lastFailed is null || failedAt > lastFailed))
                        {
                            lastFailed = failedAt;
                        }

                        break;
                    case JobExecutionStatus.Cancelled:
                        cancelled++;
                        break;
                    case JobExecutionStatus.Running:
                        running++;
                        break;
                }

                if (record.Duration is { } duration && record.IsFinished)
                {
                    durations.Add(duration.TotalMilliseconds);
                }
            }

            TimeSpan? average = null;
            TimeSpan? p95 = null;

            if (durations.Count > 0)
            {
                durations.Sort();
                average = TimeSpan.FromMilliseconds(durations.Average());
                var index95 = (int) Math.Ceiling(0.95 * durations.Count) - 1;
                p95 = TimeSpan.FromMilliseconds(durations[Math.Clamp(index95, 0, durations.Count - 1)]);
            }

            // 连续失败：按时间倒序看开头有多少条失败。
            var consecutive = 0;
            for (var i = matched.Count - 1; i >= 0; i--)
            {
                var status = matched[i].Status;
                if (status == JobExecutionStatus.Failed)
                {
                    consecutive++;
                    continue;
                }

                if (status == JobExecutionStatus.Running)
                {
                    continue;
                }

                break;
            }

            return ValueTask.FromResult(new JobExecutionStatistics(
                matched.Count,
                succeeded,
                failed,
                cancelled,
                running,
                average,
                p95,
                lastSucceeded,
                lastFailed,
                consecutive));
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var removed = 0;
            var node = ordered.First;

            while (node is not null)
            {
                var next = node.Next;

                if (node.Value.StartedAtUtc < olderThanUtc)
                {
                    index.Remove(node.Value.Id);
                    ordered.Remove(node);
                    removed++;
                }

                node = next;
            }

            return ValueTask.FromResult(removed);
        }
    }

    private void TrimExpired(DateTimeOffset cutoff)
    {
        var node = ordered.First;

        while (node is not null)
        {
            var next = node.Next;

            if (node.Value.StartedAtUtc < cutoff)
            {
                index.Remove(node.Value.Id);
                ordered.Remove(node);
            }

            node = next;
        }
    }
}
