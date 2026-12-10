namespace QuartzBox;

/// <summary>
/// 执行历史的存储契约。默认实现是进程内内存，外部接入数据库时实现本接口即可，
/// Dashboard 与监听器都不需要改动。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SaveAsync"/> 是 <b>upsert</b> 语义：监听器先写一条 <see cref="JobExecutionStatus.Running"/>，
/// 执行结束后用同一个 <see cref="JobExecutionRecord.Id"/> 再写一条终态，数据库实现应按主键覆盖
/// （<c>INSERT ... ON CONFLICT DO UPDATE</c> / <c>MERGE</c>）。
/// </para>
/// <para>
/// 实现必须是线程安全的，并且允许被并发调用。实现抛出的异常会被调用方吞掉并写日志，不会影响任务执行。
/// </para>
/// </remarks>
public interface IJobExecutionStore
{
    /// <summary>写入或更新一条记录。</summary>
    /// <param name="record">记录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default);

    /// <summary>按主键查找；不存在时返回 <see langword="null"/>。</summary>
    /// <param name="id">记录主键（FireInstanceId）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>分页查询。</summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(JobExecutionQuery query, CancellationToken cancellationToken = default);
}

/// <summary>
/// 可选的统计能力。外部存储不实现时，Dashboard 隐藏统计卡片而其余功能照常。
/// </summary>
public interface IJobExecutionStatisticsStore
{
    /// <summary>按任务与时间范围统计。</summary>
    /// <param name="query">筛选条件；分页字段会被忽略。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    ValueTask<JobExecutionStatistics> GetStatisticsAsync(JobExecutionQuery query, CancellationToken cancellationToken = default);
}

/// <summary>执行统计。耗时为已结束记录的耗时。</summary>
/// <param name="Total">总执行次数。</param>
/// <param name="Succeeded">成功次数。</param>
/// <param name="Failed">失败次数。</param>
/// <param name="Cancelled">取消次数。</param>
/// <param name="Running">仍在运行的数量。</param>
/// <param name="AverageDuration">平均耗时；没有已结束记录时为 <see langword="null"/>。</param>
/// <param name="P95Duration">P95 耗时；没有已结束记录时为 <see langword="null"/>。</param>
/// <param name="LastSucceededAtUtc">最近一次成功时间。</param>
/// <param name="LastFailedAtUtc">最近一次失败时间。</param>
/// <param name="ConsecutiveFailures">按时间倒序连续失败的次数。</param>
public sealed record JobExecutionStatistics(
    int Total,
    int Succeeded,
    int Failed,
    int Cancelled,
    int Running,
    TimeSpan? AverageDuration,
    TimeSpan? P95Duration,
    DateTimeOffset? LastSucceededAtUtc,
    DateTimeOffset? LastFailedAtUtc,
    int ConsecutiveFailures);

/// <summary>
/// 可选的历史清理能力。实现后由内部的保留策略服务周期调用；不实现表示由存储自行管理生命周期。
/// </summary>
public interface IJobExecutionRetentionStore
{
    /// <summary>删除早于给定时间的记录。</summary>
    /// <param name="olderThanUtc">截止时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>被删除的条数。</returns>
    ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default);
}
