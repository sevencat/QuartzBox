namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>执行统计端点。</summary>
/// <remarks>
/// 数据来自可选的 <see cref="IJobExecutionStatisticsStore"/>；存储没实现时返回
/// <c>supported: false</c>，前端据此隐藏统计卡片，而不是显示一堆 0。
/// </remarks>
internal static class QuartzBoxStatsEndpoints
{
    /// <summary>列表查询里一次最多统计多少个任务，避免 N+1 无上限。</summary>
    internal const int MaxJobsPerRequest = 100;

    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaxRange = TimeSpan.FromDays(30);

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/stats", (Delegate) GetAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Stats");

        api.MapGet("/stats/jobs", (Delegate) GetForJobsAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.StatsJobs");
    }

    private static async Task<IResult> GetAsync(HttpContext http)
    {
        if (!TryResolveRange(http, out var from, out var to, out var rangeError))
        {
            return QuartzBoxApiConventions.Invalid(rangeError!);
        }

        if (http.RequestServices.GetService<IJobExecutionStore>() is not IJobExecutionStatisticsStore stats)
        {
            return Results.Json(
                new { supported = false, fromUtc = from, toUtc = to },
                QuartzBoxApiConventions.JsonOptions);
        }

        var filter = new JobExecutionQuery
        {
            JobName = SchedulerQuery.TrimOrNull(http.Request.Query["name"]),
            JobGroup = SchedulerQuery.TrimOrNull(http.Request.Query["group"]),
            FromUtc = from,
            ToUtc = to,
        };

        var result = await stats.GetStatisticsAsync(filter, http.RequestAborted).ConfigureAwait(false);

        return Results.Json(ToPayload(result, from, to), QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 一次统计多个任务。任务列表由调用方给出（例如当前页的行），
    /// 因此不会因为「把所有任务都统计一遍」把外部存储打爆。
    /// </summary>
    private static async Task<IResult> GetForJobsAsync(HttpContext http)
    {
        if (!TryResolveRange(http, out var from, out var to, out var rangeError))
        {
            return QuartzBoxApiConventions.Invalid(rangeError!);
        }

        var raw = SchedulerQuery.TrimOrNull(http.Request.Query["jobs"]);

        if (raw is null)
        {
            return QuartzBoxApiConventions.Invalid(
                "Query parameter 'jobs' is required, e.g. jobs=reports.nightly,maintenance.cleanup");
        }

        var keys = raw
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(static item => item.Split('.', 2))
            .Where(static parts => parts.Length == 2)
            .Select(static parts => (Group: parts[0], Name: parts[1]))
            .Take(MaxJobsPerRequest)
            .ToArray();

        if (keys.Length == 0)
        {
            return QuartzBoxApiConventions.Invalid("Query parameter 'jobs' contains no valid 'group.name' entries.");
        }

        if (http.RequestServices.GetService<IJobExecutionStore>() is not IJobExecutionStatisticsStore stats)
        {
            return Results.Json(
                new { supported = false, fromUtc = from, toUtc = to, items = Array.Empty<object>() },
                QuartzBoxApiConventions.JsonOptions);
        }

        var items = new List<object>(keys.Length);

        foreach (var (group, name) in keys)
        {
            var result = await stats.GetStatisticsAsync(
                new JobExecutionQuery { JobName = name, JobGroup = group, FromUtc = from, ToUtc = to },
                http.RequestAborted).ConfigureAwait(false);

            items.Add(new
            {
                job = $"{group}.{name}",
                jobGroup = group,
                jobName = name,
                total = result.Total,
                succeeded = result.Succeeded,
                failed = result.Failed,
                cancelled = result.Cancelled,
                running = result.Running,
                successRate = SuccessRate(result),
                averageDurationMs = result.AverageDuration?.TotalMilliseconds,
                p95DurationMs = result.P95Duration?.TotalMilliseconds,
                lastSucceededAtUtc = result.LastSucceededAtUtc,
                lastFailedAtUtc = result.LastFailedAtUtc,
                consecutiveFailures = result.ConsecutiveFailures,
            });
        }

        return Results.Json(
            new { supported = true, fromUtc = from, toUtc = to, items },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static object ToPayload(JobExecutionStatistics statistics, DateTimeOffset from, DateTimeOffset to) => new
    {
        supported = true,
        fromUtc = from,
        toUtc = to,
        total = statistics.Total,
        succeeded = statistics.Succeeded,
        failed = statistics.Failed,
        cancelled = statistics.Cancelled,
        running = statistics.Running,
        successRate = SuccessRate(statistics),
        averageDurationMs = statistics.AverageDuration?.TotalMilliseconds,
        p95DurationMs = statistics.P95Duration?.TotalMilliseconds,
        lastSucceededAtUtc = statistics.LastSucceededAtUtc,
        lastFailedAtUtc = statistics.LastFailedAtUtc,
        consecutiveFailures = statistics.ConsecutiveFailures,
    };

    /// <summary>成功率 = 成功 / （成功 + 失败），取消与运行中不计入分母。</summary>
    private static double? SuccessRate(JobExecutionStatistics statistics)
    {
        var finished = statistics.Succeeded + statistics.Failed;

        return finished == 0 ? null : Math.Round(statistics.Succeeded / (double) finished, 4);
    }

    /// <summary>
    /// 解析时间范围：<c>range=24h|7d|30d</c>，或用 <c>fromUtc</c>/<c>toUtc</c> 显式指定。
    /// </summary>
    internal static bool TryResolveRange(
        HttpContext http,
        out DateTimeOffset from,
        out DateTimeOffset to,
        out string? error)
    {
        error = null;
        to = DateTimeOffset.UtcNow;
        from = to - DefaultRange;

        var explicitFrom = SchedulerQuery.TrimOrNull(http.Request.Query["fromUtc"]);
        var explicitTo = SchedulerQuery.TrimOrNull(http.Request.Query["toUtc"]);

        if (explicitFrom is not null)
        {
            if (!DateTimeOffset.TryParse(explicitFrom, out var parsedFrom))
            {
                error = "'fromUtc' is not a valid timestamp.";
                return false;
            }

            from = parsedFrom.ToUniversalTime();
        }

        if (explicitTo is not null)
        {
            if (!DateTimeOffset.TryParse(explicitTo, out var parsedTo))
            {
                error = "'toUtc' is not a valid timestamp.";
                return false;
            }

            to = parsedTo.ToUniversalTime();
        }

        if (explicitFrom is null && explicitTo is null)
        {
            var range = (SchedulerQuery.TrimOrNull(http.Request.Query["range"]) ?? "24h").ToLowerInvariant();

            switch (range)
            {
                case "24h":
                    from = to - TimeSpan.FromHours(24);
                    break;
                case "7d":
                    from = to - TimeSpan.FromDays(7);
                    break;
                case "30d":
                    from = to - TimeSpan.FromDays(30);
                    break;
                default:
                    error = $"Unsupported range '{range}'. Use 24h, 7d or 30d, or pass fromUtc/toUtc.";
                    return false;
            }
        }

        if (to <= from)
        {
            error = "'toUtc' must be later than 'fromUtc'.";
            return false;
        }

        if (to - from > MaxRange)
        {
            error = $"Statistics range cannot exceed {MaxRange.TotalDays:0} days.";
            return false;
        }

        return true;
    }
}
