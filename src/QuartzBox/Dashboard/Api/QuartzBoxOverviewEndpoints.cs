namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Matchers;

/// <summary>概览端点：调度器状态、计数、触发器状态直方图、24 小时走势、需关注项。</summary>
internal static class QuartzBoxOverviewEndpoints
{
    private const int OverdueThresholdMinutes = 5;

    /// <summary>24 小时走势的桶数。</summary>
    private const int HourBucketCount = 24;

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/overview", (Delegate) GetAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Overview");
    }

    private static async Task<IResult> GetAsync(HttpContext http)
    {
        var cancellationToken = http.RequestAborted;
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var metadata = await scheduler.GetMetaData(cancellationToken).ConfigureAwait(false);
        var access = QuartzBoxAuthorizeFilter.GetAccess(http);

        var jobKeys = await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), cancellationToken).ConfigureAwait(false);
        var triggerKeys = await scheduler.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), cancellationToken).ConfigureAwait(false);
        var running = await scheduler.GetCurrentlyExecutingJobs(cancellationToken).ConfigureAwait(false);

        var (states, _) = await BuildHistogramAsync(scheduler, triggerKeys, cancellationToken).ConfigureAwait(false);
        var store = http.RequestServices.GetService<IJobExecutionStore>();
        var (hourly, attention) = await BuildHistoryInsightsAsync(store, scheduler, triggerKeys, cancellationToken)
            .ConfigureAwait(false);

        var metrics = http.RequestServices.GetService<QuartzBoxHistoryMetrics>();

        var dto = new ApiContracts.OverviewDto(
            metadata.SchedulerName,
            metadata.SchedulerInstanceId,
            metadata.Started,
            metadata.InStandbyMode,
            metadata.Shutdown,
            metadata.JobStoreSupportsPersistence,
            metadata.JobStoreClustered,
            metadata.Version,
            metadata.RunningSince,
            metadata.NumberOfJobsExecuted,
            jobKeys.Count,
            triggerKeys.Count,
            running.Count,
            !access.CanWrite,
            states,
            hourly,
            attention,
            metrics is null
                ? null
                : new HistoryMetricsDto(metrics.BufferCapacity, metrics.Enqueued, metrics.Dropped, metrics.Flushed, metrics.Failed));

        return Results.Json(dto, QuartzBoxApiConventions.JsonOptions);    }

    private static async Task<(ApiContracts.TriggerStateHistogram States, bool Truncated)> BuildHistogramAsync(
        IScheduler scheduler,
        IReadOnlyCollection<TriggerKey> triggerKeys,
        CancellationToken cancellationToken)
    {
        var normal = 0;
        var paused = 0;
        var blocked = 0;
        var error = 0;
        var complete = 0;

        // Quartz 3 没有按状态计数的 API，只能逐个查。为了不让大集群把请求拖死，超过上限就只统计前 N 个。
        var limit = Math.Min(triggerKeys.Count, SchedulerQuery.MaxHistogramTriggers);
        var index = 0;

        foreach (var key in triggerKeys)
        {
            if (index++ >= limit)
            {
                break;
            }

            switch (await scheduler.GetTriggerState(key, cancellationToken).ConfigureAwait(false))
            {
                case TriggerState.Normal:
                    normal++;
                    break;
                case TriggerState.Paused:
                    paused++;
                    break;
                case TriggerState.Blocked:
                    blocked++;
                    break;
                case TriggerState.Error:
                    error++;
                    break;
                case TriggerState.Complete:
                    complete++;
                    break;
            }
        }

        var truncated = triggerKeys.Count > limit;

        return (new ApiContracts.TriggerStateHistogram(normal, paused, blocked, error, complete, truncated), truncated);
    }

    private static async Task<(IReadOnlyList<ApiContracts.HourlyExecutionCount> Hourly, IReadOnlyList<ApiContracts.AttentionItem> Attention)>
        BuildHistoryInsightsAsync(
            IJobExecutionStore? store,
            IScheduler scheduler,
            IReadOnlyCollection<TriggerKey> triggerKeys,
            CancellationToken cancellationToken)
    {
        var attention = new List<ApiContracts.AttentionItem>();

        // 逾期触发器：下次触发时间早于“现在 - 5 分钟”，且状态正常。
        var overdueCutoff = DateTimeOffset.UtcNow.AddMinutes(-OverdueThresholdMinutes);
        var checkedTriggers = 0;

        foreach (var key in triggerKeys)
        {
            if (checkedTriggers++ >= SchedulerQuery.MaxHistogramTriggers)
            {
                break;
            }

            var trigger = await scheduler.GetTrigger(key, cancellationToken).ConfigureAwait(false);
            if (trigger?.GetNextFireTimeUtc() is not { } next || next >= overdueCutoff)
            {
                continue;
            }

            var state = await scheduler.GetTriggerState(key, cancellationToken).ConfigureAwait(false);
            if (state != TriggerState.Normal)
            {
                continue;
            }

            attention.Add(new ApiContracts.AttentionItem(
                "overdue-trigger",
                "warn",
                $"{key.Group}.{key.Name}",
                $"Next fire time was {next:u}, more than {OverdueThresholdMinutes} minutes ago."));
        }

        if (store is null)
        {
            return (Array.Empty<ApiContracts.HourlyExecutionCount>(), attention);
        }

        // 桶以「当前小时」为终点向前排 24 个，保证刚刚发生的执行一定落在最后一个桶里。
        // 之前用 since 所在的小时做起点，窗口会漏掉当前这一小时。
        var now = DateTimeOffset.UtcNow;
        var currentHour = new DateTimeOffset(
            now.UtcDateTime.Year, now.UtcDateTime.Month, now.UtcDateTime.Day, now.UtcDateTime.Hour, 0, 0, TimeSpan.Zero);
        var windowStart = currentHour.AddHours(-(HourBucketCount - 1));

        var recent = await store.QueryAsync(
            new JobExecutionQuery { FromUtc = windowStart, Page = 1, PageSize = 2000 },
            cancellationToken).ConfigureAwait(false);

        var buckets = new Dictionary<DateTimeOffset, (int Succeeded, int Failed)>();

        for (var hour = 0; hour < HourBucketCount; hour++)
        {
            buckets[windowStart.AddHours(hour)] = (0, 0);
        }

        foreach (var record in recent.Items)
        {
            var bucket = new DateTimeOffset(
                record.StartedAtUtc.UtcDateTime.Year,
                record.StartedAtUtc.UtcDateTime.Month,
                record.StartedAtUtc.UtcDateTime.Day,
                record.StartedAtUtc.UtcDateTime.Hour,
                0,
                0,
                TimeSpan.Zero);

            if (!buckets.TryGetValue(bucket, out var current))
            {
                continue;
            }

            buckets[bucket] = record.Status switch
            {
                JobExecutionStatus.Succeeded => (current.Succeeded + 1, current.Failed),
                JobExecutionStatus.Failed or JobExecutionStatus.Cancelled => (current.Succeeded, current.Failed + 1),
                _ => current,
            };
        }

        var hourly = buckets
            .OrderBy(static pair => pair.Key)
            .Select(static pair => new ApiContracts.HourlyExecutionCount(pair.Key, pair.Value.Succeeded, pair.Value.Failed))
            .ToArray();

        // 最近失败：直接从窗口内的记录里挑最近 10 条。
        foreach (var record in recent.Items
                     .Where(static item => item.Status is JobExecutionStatus.Failed or JobExecutionStatus.Cancelled)
                     .OrderByDescending(static item => item.StartedAtUtc)
                     .Take(10))
        {
            attention.Add(new ApiContracts.AttentionItem(
                "recent-failure",
                "error",
                $"{record.JobGroup}.{record.JobName}",
                record.ExceptionMessage ?? record.Status.ToString()));
        }

        return (hourly, attention);
    }
}
