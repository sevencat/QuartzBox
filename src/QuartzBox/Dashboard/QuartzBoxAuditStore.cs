namespace QuartzBox;

/// <summary>一条操作审计记录。时间为 UTC。</summary>
/// <param name="TimestampUtc">发生时间。</param>
/// <param name="User">操作人；未认证时为 <c>(anonymous)</c>。</param>
/// <param name="Action">动作名，例如 <c>job.pause</c>。</param>
/// <param name="Target">目标，例如 <c>job:reports.nightly</c>。</param>
/// <param name="Succeeded">是否成功。</param>
/// <param name="Message">补充信息或错误原因。</param>
public sealed record QuartzBoxAuditEntry(
    DateTimeOffset TimestampUtc,
    string User,
    string Action,
    string Target,
    bool Succeeded,
    string? Message = null);

/// <summary>
/// Dashboard 写操作的审计日志。默认实现是进程内环形缓冲，重启即清空；
/// 需要长期留存时实现本接口并注册到容器即可替换。
/// </summary>
public interface IQuartzBoxAuditStore
{
    /// <summary>追加一条记录。</summary>
    /// <param name="entry">记录。</param>
    void Append(QuartzBoxAuditEntry entry);

    /// <summary>按时间倒序返回最近的至多 <paramref name="count"/> 条记录。</summary>
    /// <param name="count">条数上限。</param>
    IReadOnlyList<QuartzBoxAuditEntry> Recent(int count = 100);
}

/// <summary>
/// 暂停原因。Quartz 3 没有「带原因暂停」的 API，也无法就地修改已存触发器，
/// 因此原因单独保存在这里（与 Quartz 4 的 pause reason 语义一致）。
/// </summary>
public interface IQuartzBoxPauseReasonStore
{
    /// <summary>记录一次暂停。</summary>
    /// <param name="target">目标（<c>trigger:group.name</c> 或 <c>group:name</c>）。</param>
    /// <param name="reason">原因；为空表示只记录操作人和时间。</param>
    /// <param name="user">操作人。</param>
    /// <param name="timestampUtc">时间。</param>
    void Set(string target, string? reason, string user, DateTimeOffset timestampUtc);

    /// <summary>清除暂停原因（恢复时调用）。</summary>
    /// <param name="target">目标。</param>
    void Clear(string target);

    /// <summary>查询暂停原因；没有记录时返回 <see langword="null"/>。</summary>
    /// <param name="target">目标。</param>
    PauseReason? Find(string target);
}

/// <summary>一次暂停的说明。</summary>
/// <param name="Reason">原因。</param>
/// <param name="User">操作人。</param>
/// <param name="TimestampUtc">时间。</param>
public sealed record PauseReason(string? Reason, string User, DateTimeOffset TimestampUtc);

/// <summary>进程内实现：审计环形缓冲 + 暂停原因表。</summary>
internal sealed class InMemoryQuartzBoxAuditStore : IQuartzBoxAuditStore
{
    private const int Capacity = 250;

    private readonly object gate = new();
    private readonly Queue<QuartzBoxAuditEntry> entries = new(Capacity);

    public void Append(QuartzBoxAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (gate)
        {
            if (entries.Count == Capacity)
            {
                entries.Dequeue();
            }

            entries.Enqueue(entry);
        }
    }

    public IReadOnlyList<QuartzBoxAuditEntry> Recent(int count = 100)
    {
        if (count < 1)
        {
            return Array.Empty<QuartzBoxAuditEntry>();
        }

        lock (gate)
        {
            var all = entries.ToArray();
            var take = Math.Min(count, all.Length);
            var result = new QuartzBoxAuditEntry[take];

            for (var i = 0; i < take; i++)
            {
                result[i] = all[all.Length - 1 - i];
            }

            return result;
        }
    }
}

/// <summary>进程内实现的暂停原因表。</summary>
internal sealed class InMemoryQuartzBoxPauseReasonStore : IQuartzBoxPauseReasonStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, PauseReason> reasons = new(StringComparer.Ordinal);

    public void Set(string target, string? reason, string user, DateTimeOffset timestampUtc)
    {
        ArgumentNullException.ThrowIfNull(target);

        lock (gate)
        {
            reasons[target] = new PauseReason(reason, user, timestampUtc);
        }
    }

    public void Clear(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        lock (gate)
        {
            reasons.Remove(target);
        }
    }

    public PauseReason? Find(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        lock (gate)
        {
            return reasons.TryGetValue(target, out var reason) ? reason : null;
        }
    }
}
