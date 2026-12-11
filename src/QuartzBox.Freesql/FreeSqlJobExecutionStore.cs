namespace QuartzBox.Freesql;

using FreeSql;

/// <summary>
/// 用 FreeSql 保存执行历史。CodeFirst 自动建表，任何 FreeSql provider 都能用。
/// </summary>
/// <remarks>
/// <para>
/// 只需传入一个构建好的 <see cref="IFreeSql"/>：
/// </para>
/// <code>
/// var fsql = new FreeSqlBuilder()
///     .UseConnectionString(DataType.Sqlite, "Data Source=quartzbox.db")
///     .Build();
/// </code>
/// <para>
/// <see cref="SaveAsync"/> 是 upsert（同一次执行先写 Running、再写终态），
/// 表的唯一键就是 <see cref="JobExecutionEntity.Id"/>。
/// </para>
/// <para>
/// 表名固定为 <c>quartz_box_execution</c>，由实体的 <c>[Table]</c> 特性声明；
/// 索引也声明在同一处的 <c>[Index]</c> 上，随 CodeFirst 一起创建。
/// </para>
/// </remarks>
public sealed class FreeSqlJobExecutionStore :
    IJobExecutionStore,
    IJobExecutionStatisticsStore,
    IJobExecutionRetentionStore
{
    /// <summary>固定的表名，与实体上的 <c>[Table]</c> 特性保持一致。</summary>
    public const string TableName = "quartz_box_execution";

    private readonly IFreeSql fsql;

    /// <summary>创建存储；按需建表与建索引。</summary>
    /// <param name="fsql">FreeSql 实例（应为单例）。</param>
    /// <param name="options">存储配置。</param>
    public FreeSqlJobExecutionStore(IFreeSql fsql, QuartzBoxFreeSqlOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fsql);

        this.fsql = fsql;

        var settings = options ?? new QuartzBoxFreeSqlOptions();

        if (settings.SyncStructure)
        {
            // CodeFirst：表不存在就建，缺列就补；索引由实体上的 [Index] 声明，一并创建。
            // 不会删列、不会删数据。
            fsql.CodeFirst.SyncStructure<JobExecutionEntity>();
        }
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var entity = JobExecutionMapping.ToEntity(record);

        // InsertOrUpdate：主键存在就更新，不存在就插入。
        // 监听器先写 Running、结束后写终态，两次都落到同一行。
        await fsql.InsertOrUpdate<JobExecutionEntity>()
            .SetSource(entity)
            .ExecuteAffrowsAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var entity = await fsql.Select<JobExecutionEntity>()
            .Where(item => item.Id == id)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        return entity is null ? null : JobExecutionMapping.ToRecord(entity);
    }

    /// <inheritdoc />
    public async ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (page, pageSize) = query.Normalize();
        var select = Filter(query);

        var total = Convert.ToInt32(await select.CountAsync(cancellationToken).ConfigureAwait(false));

        var ordered = query.OldestFirst
            ? select.OrderBy(item => item.StartedAtUtc)
            : select.OrderByDescending(item => item.StartedAtUtc);

        var entities = await ordered
            .Page(page, pageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var items = entities.Select(JobExecutionMapping.ToRecord).ToArray();

        return new PagedResult<JobExecutionRecord>(items, total, page, pageSize);
    }

    /// <inheritdoc />
    public async ValueTask<JobExecutionStatistics> GetStatisticsAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var total = Convert.ToInt32(await Filter(query).CountAsync(cancellationToken).ConfigureAwait(false));

        if (total == 0)
        {
            return new JobExecutionStatistics(0, 0, 0, 0, 0, null, null, null, null, 0);
        }

        var succeeded = await CountStatusAsync(query, JobExecutionStatus.Succeeded, cancellationToken).ConfigureAwait(false);
        var failed = await CountStatusAsync(query, JobExecutionStatus.Failed, cancellationToken).ConfigureAwait(false);
        var cancelled = await CountStatusAsync(query, JobExecutionStatus.Cancelled, cancellationToken).ConfigureAwait(false);
        var running = await CountStatusAsync(query, JobExecutionStatus.Running, cancellationToken).ConfigureAwait(false);

        var lastSucceeded = await LastFinishedAsync(query, JobExecutionStatus.Succeeded, cancellationToken).ConfigureAwait(false);
        var lastFailed = await LastFinishedAsync(query, JobExecutionStatus.Failed, cancellationToken).ConfigureAwait(false);

        var (average, p95) = await DurationStatisticsAsync(query, cancellationToken).ConfigureAwait(false);
        var consecutive = await ConsecutiveFailuresAsync(query, cancellationToken).ConfigureAwait(false);

        return new JobExecutionStatistics(
            total,
            succeeded,
            failed,
            cancelled,
            running,
            average,
            p95,
            lastSucceeded,
            lastFailed,
            consecutive);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        var cutoff = JobExecutionMapping.ToMilliseconds(olderThanUtc);

        return await fsql.Delete<JobExecutionEntity>()
            .Where(item => item.StartedAtUtc < cutoff)
            .ExecuteAffrowsAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>按查询条件构造基础 Select（不含排序与分页）。</summary>
    private ISelect<JobExecutionEntity> Filter(JobExecutionQuery query)
    {
        var select = fsql.Select<JobExecutionEntity>();

        if (!string.IsNullOrEmpty(query.JobName))
        {
            select = select.Where(item => item.JobName == query.JobName);
        }

        if (!string.IsNullOrEmpty(query.JobGroup))
        {
            select = select.Where(item => item.JobGroup == query.JobGroup);
        }

        if (!string.IsNullOrEmpty(query.Text))
        {
            var text = query.Text;
            select = select.Where(item =>
                item.JobName.Contains(text)
                || item.JobGroup.Contains(text)
                || (item.JobType != null && item.JobType.Contains(text)));
        }

        if (query.Statuses is { Count: > 0 })
        {
            // 状态列存的是名字，转成字符串数组再比较；FreeSql 会翻译成 IN (...)。
            var names = query.Statuses.Select(static item => item.ToString()).ToArray();
            select = select.Where(item => names.Contains(item.Status));
        }

        if (query.OnlyFailed)
        {
            var names = new[] { nameof(JobExecutionStatus.Failed), nameof(JobExecutionStatus.Cancelled) };
            select = select.Where(item => names.Contains(item.Status));
        }

        if (query.FromUtc is { } from)
        {
            var value = JobExecutionMapping.ToMilliseconds(from);
            select = select.Where(item => item.StartedAtUtc >= value);
        }

        if (query.ToUtc is { } to)
        {
            var value = JobExecutionMapping.ToMilliseconds(to);
            select = select.Where(item => item.StartedAtUtc <= value);
        }

        return select;
    }

    private async Task<int> CountStatusAsync(
        JobExecutionQuery query,
        JobExecutionStatus status,
        CancellationToken cancellationToken)
    {
        var name = status.ToString();

        return Convert.ToInt32(
            await Filter(query)
                .Where(item => item.Status == name)
                .CountAsync(cancellationToken)
                .ConfigureAwait(false));
    }

    private async Task<DateTimeOffset?> LastFinishedAsync(
        JobExecutionQuery query,
        JobExecutionStatus status,
        CancellationToken cancellationToken)
    {
        var name = status.ToString();

        var entity = await Filter(query)
            .Where(item => item.Status == name && item.FinishedAtUtc != null)
            .OrderByDescending(item => item.FinishedAtUtc)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        return JobExecutionMapping.FromMilliseconds(entity?.FinishedAtUtc);
    }

    /// <summary>
    /// 平均与 P95 耗时。P95 用「排序后按偏移取一条」实现，避免把全部耗时拉进内存。
    /// </summary>
    private async Task<(TimeSpan? Average, TimeSpan? P95)> DurationStatisticsAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken)
    {
        var count = Convert.ToInt32(
            await Filter(query)
                .Where(item => item.DurationMs != null)
                .CountAsync(cancellationToken)
                .ConfigureAwait(false));

        if (count == 0)
        {
            return (null, null);
        }

        // FreeSql 的 Sum 返回 decimal；count > 0 已确认，不会为空。
        var sum = await Filter(query)
            .Where(item => item.DurationMs != null)
            .SumAsync(item => item.DurationMs)
            .ConfigureAwait(false);

        var average = TimeSpan.FromMilliseconds((double) sum / count);

        var index = Math.Clamp((int) Math.Ceiling(0.95 * count) - 1, 0, count - 1);

        var p95Entity = await Filter(query)
            .Where(item => item.DurationMs != null)
            .OrderBy(item => item.DurationMs)
            .Skip(index)
            .Limit(1)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        var p95 = p95Entity?.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?) null;

        return (average, p95);
    }

    /// <summary>按时间倒序看开头有多少条失败（运行中不计入、也不打断）。</summary>
    private async Task<int> ConsecutiveFailuresAsync(JobExecutionQuery query, CancellationToken cancellationToken)
    {
        const int scanLimit = 100;

        var entities = await Filter(query)
            .OrderByDescending(item => item.StartedAtUtc)
            .Limit(scanLimit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var consecutive = 0;

        foreach (var entity in entities)
        {
            if (string.Equals(entity.Status, nameof(JobExecutionStatus.Failed), StringComparison.Ordinal))
            {
                consecutive++;
                continue;
            }

            if (string.Equals(entity.Status, nameof(JobExecutionStatus.Running), StringComparison.Ordinal))
            {
                continue;
            }

            break;
        }

        return consecutive;
    }
}
