namespace QuartzBox;

/// <summary>包含总数与当前页数据的分页结果。</summary>
/// <typeparam name="T">元素类型。</typeparam>
/// <param name="Items">当前页数据。</param>
/// <param name="TotalCount">符合筛选条件的总条数。</param>
/// <param name="Page">页码，从 1 开始。</param>
/// <param name="PageSize">每页条数。</param>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize)
{
    /// <summary>总页数；<see cref="TotalCount"/> 为 0 时返回 0。</summary>
    public int TotalPages => PageSize < 1 ? 0 : (int) Math.Ceiling(TotalCount / (double) PageSize);
}

/// <summary>执行历史的查询条件。所有字段都是可选的，<see langword="null"/> 表示不参与筛选。</summary>
public sealed record JobExecutionQuery
{
    /// <summary>默认每页条数。</summary>
    public const int DefaultPageSize = 50;

    /// <summary>每页条数上限；实现必须按此封顶。</summary>
    public const int MaxPageSize = 500;

    /// <summary>任务名称（精确匹配）。</summary>
    public string? JobName { get; init; }

    /// <summary>任务分组（精确匹配）。</summary>
    public string? JobGroup { get; init; }

    /// <summary>任务名称/分组/类型的模糊匹配关键词。</summary>
    public string? Text { get; init; }

    /// <summary>只返回这些状态；为空表示不限。</summary>
    public IReadOnlyCollection<JobExecutionStatus>? Statuses { get; init; }

    /// <summary>只返回失败（含取消）。</summary>
    public bool OnlyFailed { get; init; }

    /// <summary>起始时间（含）。</summary>
    public DateTimeOffset? FromUtc { get; init; }

    /// <summary>结束时间（含）。</summary>
    public DateTimeOffset? ToUtc { get; init; }

    /// <summary>页码，从 1 开始。</summary>
    public int Page { get; init; } = 1;

    /// <summary>每页条数。</summary>
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>按下发时间倒序（默认）还是正序。</summary>
    public bool OldestFirst { get; init; }

    /// <summary>
    /// 把页码与每页条数修正到合法区间。
    /// </summary>
    /// <remarks>
    /// 对外公开：外部存储实现要在分页前调用它，才能保证与内存实现一致的上限与边界行为。
    /// </remarks>
    public (int Page, int PageSize) Normalize() =>
        (Math.Max(1, Page), Math.Clamp(PageSize, 1, MaxPageSize));

    /// <summary>判断一条记录是否满足筛选条件。</summary>
    internal bool Matches(JobExecutionRecord record)
    {
        if (JobName is not null && !string.Equals(record.JobName, JobName, StringComparison.Ordinal))
        {
            return false;
        }

        if (JobGroup is not null && !string.Equals(record.JobGroup, JobGroup, StringComparison.Ordinal))
        {
            return false;
        }

        if (Text is not null
            && !record.JobName.Contains(Text, StringComparison.OrdinalIgnoreCase)
            && !record.JobGroup.Contains(Text, StringComparison.OrdinalIgnoreCase)
            && !(record.JobType?.Contains(Text, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        if (Statuses is { Count: > 0 } && !Statuses.Contains(record.Status))
        {
            return false;
        }

        if (OnlyFailed && record.Status is not (JobExecutionStatus.Failed or JobExecutionStatus.Cancelled))
        {
            return false;
        }

        if (FromUtc is { } from && record.StartedAtUtc < from)
        {
            return false;
        }

        if (ToUtc is { } to && record.StartedAtUtc > to)
        {
            return false;
        }

        return true;
    }
}
