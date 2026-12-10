namespace QuartzBox;

/// <summary>
/// 进程内环形缓冲的事件日志：只保留最近若干条，写满后覆盖最旧的。
/// </summary>
internal sealed class QuartzBoxEventLog : IQuartzBoxEventLog
{
    /// <summary>默认保留条数。</summary>
    internal const int DefaultCapacity = 250;

    private readonly object gate = new();
    private readonly Queue<QuartzBoxEvent> events;
    private readonly int capacity;

    public QuartzBoxEventLog(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        this.capacity = capacity;
        events = new Queue<QuartzBoxEvent>(capacity);
    }

    public void Append(QuartzBoxEvent boxEvent)
    {
        ArgumentNullException.ThrowIfNull(boxEvent);

        lock (gate)
        {
            if (events.Count == capacity)
            {
                events.Dequeue();
            }

            events.Enqueue(boxEvent);
        }
    }

    public IReadOnlyList<QuartzBoxEvent> Recent(int count = 100)
    {
        if (count < 1)
        {
            return Array.Empty<QuartzBoxEvent>();
        }

        lock (gate)
        {
            var take = Math.Min(count, events.Count);
            var all = events.ToArray();
            var result = new QuartzBoxEvent[take];

            // 最新的在前：Queue 是入队顺序，所以从尾部往前取。
            for (var i = 0; i < take; i++)
            {
                result[i] = all[all.Length - 1 - i];
            }

            return result;
        }
    }
}
