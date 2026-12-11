namespace QuartzBox;

/// <summary>
/// 任务日志的存储契约。默认实现是进程内内存
/// （<see cref="InMemoryJobLogStore"/>）；接数据库时实现本接口即可，Dashboard 不用改。
/// </summary>
/// <remarks>
/// <para>
/// 与执行历史一样，实现必须是线程安全的，并且异常会被调用方吞掉——写日志失败不能影响任务执行。
/// </para>
/// <para>
/// 日志量比执行记录大一个量级，实现应当按 <see cref="JobLogEntry.FireInstanceId"/> 建索引，
/// 并按 <see cref="JobLogEntry.TimestampUtc"/> 排序返回。
/// </para>
/// </remarks>
public interface IJobLogStore
{
    /// <summary>追加一条日志。实现不需要按主键去重。</summary>
    /// <param name="entry">日志。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask AppendAsync(JobLogEntry entry, CancellationToken cancellationToken = default);

    /// <summary>读取某次执行的日志，按时间正序（最早的在前）。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    /// <param name="limit">最多返回条数；实现必须按此封顶，避免一次拉出百万行。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask<IReadOnlyList<JobLogEntry>> ReadAsync(
        string fireInstanceId,
        int limit = JobLogQuery.DefaultLimit,
        CancellationToken cancellationToken = default);
}

/// <summary>日志查询的默认上限。</summary>
public static class JobLogQuery
{
    /// <summary>默认返回条数。</summary>
    public const int DefaultLimit = 200;

    /// <summary>单次返回条数上限。</summary>
    public const int MaxLimit = 2000;

    /// <summary>把上限修正到合法区间。</summary>
    /// <param name="limit">请求的条数。</param>
    public static int Normalize(int limit) => Math.Clamp(limit, 1, MaxLimit);
}

/// <summary>
/// 可选的日志清理能力。实现后由内部服务按期删除过期日志；
/// 不实现表示由存储自行管理生命周期。
/// </summary>
public interface IJobLogRetentionStore
{
    /// <summary>删除早于给定时间的日志。</summary>
    /// <param name="olderThanUtc">截止时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>被删除的条数。</returns>
    ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default);
}
