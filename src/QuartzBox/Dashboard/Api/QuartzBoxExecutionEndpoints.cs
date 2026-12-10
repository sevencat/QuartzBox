namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>执行历史与运行中任务的只读端点。</summary>
internal static class QuartzBoxExecutionEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/executions", (Delegate) ListAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Executions");

        api.MapGet("/executions/{id}", (Delegate) DetailAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.ExecutionDetail");

        api.MapGet("/executions/stats", (Delegate) StatsAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.ExecutionStats");

        api.MapGet("/running", (Delegate) RunningAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Running");
    }

    private static async Task<IResult> ListAsync(HttpContext http)
    {
        if (http.RequestServices.GetService<IJobExecutionStore>() is not { } store)
        {
            return Results.Json(
                new { enabled = false, items = Array.Empty<ApiContracts.ExecutionListItem>(), totalCount = 0, stateCounts = new Dictionary<string, int>() },
                QuartzBoxApiConventions.JsonOptions);
        }

        var query = SchedulerQuery.ReadListQuery(http);
        var (page, pageSize) = query.Normalize();
        var onlyFailed = string.Equals(http.Request.Query["onlyFailed"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        var statusFilter = SchedulerQuery.TrimOrNull(http.Request.Query["status"]);
        var from = ParseTimestamp(http.Request.Query["fromUtc"]);
        var to = ParseTimestamp(http.Request.Query["toUtc"]);

        var filter = new JobExecutionQuery
        {
            JobName = query.Match == "equals" ? query.Name : null,
            JobGroup = query.Group,
            Text = query.Match == "equals" ? null : query.Name,
            OnlyFailed = onlyFailed,
            Statuses = statusFilter is null ? null : ParseStatuses(statusFilter),
            FromUtc = from,
            ToUtc = to,
            Page = page,
            PageSize = pageSize,
        };

        var result = await store.QueryAsync(filter, http.RequestAborted).ConfigureAwait(false);
        var counts = await CountByStatusAsync(store, filter, http.RequestAborted).ConfigureAwait(false);

        var items = result.Items.Select(static record => new ApiContracts.ExecutionListItem(
            record.Id,
            record.JobName,
            record.JobGroup,
            record.JobType,
            record.TriggerName,
            record.TriggerGroup,
            record.Status.ToString(),
            record.StartedAtUtc,
            record.FinishedAtUtc,
            record.Duration?.TotalMilliseconds,
            record.ExceptionType,
            record.ExceptionMessage)).ToArray();

        return Results.Json(
            new
            {
                enabled = true,
                items,
                totalCount = result.TotalCount,
                page = result.Page,
                pageSize = result.PageSize,
                totalPages = result.TotalPages,
                stateCounts = counts,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> DetailAsync(HttpContext http, string id)
    {
        if (http.RequestServices.GetService<IJobExecutionStore>() is not { } store)
        {
            return QuartzBoxApiConventions.NotFound("Execution history", id);
        }

        var record = await store.FindAsync(id, http.RequestAborted).ConfigureAwait(false);
        if (record is null)
        {
            return QuartzBoxApiConventions.NotFound("Execution", id);
        }

        // 形状与列表项一致，额外带上详情字段；status 用字符串，避免枚举命名策略造成大小写差异。
        return Results.Json(
            new
            {
                id = record.Id,
                jobName = record.JobName,
                jobGroup = record.JobGroup,
                jobType = record.JobType,
                triggerName = record.TriggerName,
                triggerGroup = record.TriggerGroup,
                triggerType = record.TriggerType,
                status = record.Status.ToString(),
                startedAtUtc = record.StartedAtUtc,
                finishedAtUtc = record.FinishedAtUtc,
                durationMs = record.Duration?.TotalMilliseconds,
                scheduledFireTimeUtc = record.ScheduledFireTimeUtc,
                fireTimeUtc = record.FireTimeUtc,
                schedulerName = record.SchedulerName,
                instanceId = record.InstanceId,
                recovering = record.Recovering,
                refireCount = record.RefireCount,
                result = record.Result,
                exceptionType = record.ExceptionType,
                exceptionMessage = record.ExceptionMessage,
                exceptionStackTrace = record.ExceptionStackTrace,
                jobDataMap = record.JobDataMap,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> StatsAsync(HttpContext http)
    {
        if (http.RequestServices.GetService<IJobExecutionStore>() is not IJobExecutionStatisticsStore stats)
        {
            return Results.Json(new { supported = false }, QuartzBoxApiConventions.JsonOptions);
        }

        var query = SchedulerQuery.ReadListQuery(http);
        var filter = new JobExecutionQuery
        {
            JobName = query.Match == "equals" ? query.Name : null,
            JobGroup = query.Group,
            Text = query.Match == "equals" ? null : query.Name,
            FromUtc = ParseTimestamp(http.Request.Query["fromUtc"]),
            ToUtc = ParseTimestamp(http.Request.Query["toUtc"]),
        };

        var statistics = await stats.GetStatisticsAsync(filter, http.RequestAborted).ConfigureAwait(false);

        return Results.Json(
            new
            {
                supported = true,
                statistics.Total,
                statistics.Succeeded,
                statistics.Failed,
                statistics.Cancelled,
                statistics.Running,
                averageDurationMs = statistics.AverageDuration?.TotalMilliseconds,
                p95DurationMs = statistics.P95Duration?.TotalMilliseconds,
                statistics.LastSucceededAtUtc,
                statistics.LastFailedAtUtc,
                statistics.ConsecutiveFailures,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 运行中的 firing。Quartz 的 <c>GetCurrentlyExecutingJobs</c> 只返回<b>本进程</b>，
    /// 因此集群部署时这里只能看到当前节点。
    /// </summary>
    private static async Task<IResult> RunningAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var executing = await scheduler.GetCurrentlyExecutingJobs(http.RequestAborted).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        var items = executing.Select(context => new ApiContracts.RunningFiring(
            context.FireInstanceId,
            context.JobDetail.Key.Name,
            context.JobDetail.Key.Group,
            context.JobDetail.JobType.FullName ?? context.JobDetail.JobType.Name,
            context.Trigger.Key.Name,
            context.Trigger.Key.Group,
            context.FireTimeUtc,
            context.ScheduledFireTimeUtc,
            Math.Max(0, (now - context.FireTimeUtc).TotalSeconds),
            context.RefireCount,
            context.Recovering)).ToArray();

        return Results.Json(
            new { items, count = items.Length, scope = "this-node" },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<Dictionary<string, int>> CountByStatusAsync(
        IJobExecutionStore store,
        JobExecutionQuery filter,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var status in Enum.GetValues<JobExecutionStatus>())
        {
            // 每个状态查一次总数；内存实现是 O(n) 过滤，外部实现应走索引。
            var page = await store.QueryAsync(
                filter with { Statuses = [status], Page = 1, PageSize = 1 },
                cancellationToken).ConfigureAwait(false);

            if (page.TotalCount > 0)
            {
                counts[status.ToString()] = page.TotalCount;
            }
        }

        return counts;
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed.ToUniversalTime() : null;

    private static JobExecutionStatus[]? ParseStatuses(string value)
    {
        var statuses = new List<JobExecutionStatus>();

        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse<JobExecutionStatus>(part, ignoreCase: true, out var status))
            {
                statuses.Add(status);
            }
        }

        return statuses.Count == 0 ? null : [.. statuses];
    }
}
