namespace QuartzBox;

using System.Text.Encodings.Web;
using System.Text.Json;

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

        api.MapGet("/executions/{id}/logs", (Delegate) LogsAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.ExecutionLogs");

        // 实时日志：Server-Sent Events。handler 直接写 Response，所以返回 Task 而不是 IResult。
        api.MapGet("/executions/{id}/stream", StreamAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.ExecutionLogStream");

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

        // 是否有日志：只探一条，不把全部日志拉出来（日志可能很多）。
        var hasLogs = false;

        if (http.RequestServices.GetService<IJobLogStore>() is { } logStore)
        {
            try
            {
                var probe = await logStore.ReadAsync(id, limit: 1, http.RequestAborted).ConfigureAwait(false);
                hasLogs = probe.Count > 0;
            }
            catch (Exception)
            {
                // 日志是附加信息：读失败就当没有，不影响详情本身。
                hasLogs = false;
            }
        }

        // 进度只在运行期间存在；已结束的 firing 读不到快照，返回 null。
        var progress = ReadProgress(http, id);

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
                hasLogs,
                progress,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 某次执行的日志行。默认返回最近的 200 条；超出上限时前端提示还有更多。
    /// </summary>
    private static async Task<IResult> LogsAsync(HttpContext http, string id)
    {
        if (http.RequestServices.GetService<IJobLogStore>() is not { } logStore)
        {
            return Results.Json(
                new { enabled = false, items = Array.Empty<object>(), count = 0 },
                QuartzBoxApiConventions.JsonOptions);
        }

        var limit = JobLogQuery.Normalize(SchedulerQuery.ParseInt(http.Request.Query["limit"], JobLogQuery.DefaultLimit));

        var entries = await logStore.ReadAsync(id, limit, http.RequestAborted).ConfigureAwait(false);

        var items = entries.Select(static entry => new
        {
            timestampUtc = entry.TimestampUtc,
            level = entry.Level.ToString(),
            category = entry.Category,
            message = entry.Message,
        }).ToArray();

        return Results.Json(
            new
            {
                enabled = true,
                items,
                count = items.Length,
                limit,
                // 条数正好等于上限时，很可能还有更早的日志没取回来。
                truncated = items.Length >= limit,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 实时日志流（Server-Sent Events）。连上后先补发最近若干条，再持续推送新日志。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 用 SSE 而不是 WebSocket：只需要服务端单向推送，SSE 走普通 GET，浏览器自带重连，
    /// 也不需要给宿主加任何中间件。
    /// </para>
    /// <para>
    /// 客户端断开时 <c>RequestAborted</c> 触发，订阅随之释放；这是「关掉页面就不再有订阅」的实现方式。
    /// 事件格式见 <see cref="WriteLogEventAsync"/>。
    /// </para>
    /// </remarks>
    private static async Task StreamAsync(HttpContext http, string id)
    {
        var cancellationToken = http.RequestAborted;

        if (http.RequestServices.GetService<JobLogStreamHub>() is not { } hub)
        {
            // 日志采集没开：告诉客户端「没有实时源」，让它回退到 REST 轮询。
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            await http.Response.WriteAsJsonAsync(
                new { enabled = false, detail = "Job logs are disabled (QuartzBoxOptions.EnableJobLogs = false)." },
                QuartzBoxApiConventions.JsonOptions,
                cancellationToken).ConfigureAwait(false);

            return;
        }

        JobLogStreamHub.Subscriber subscriber;

        try
        {
            subscriber = hub.Subscribe(id);
        }
        catch (InvalidOperationException exception)
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await http.Response.WriteAsJsonAsync(
                new { error = "too_many_subscribers", detail = exception.Message },
                QuartzBoxApiConventions.JsonOptions,
                cancellationToken).ConfigureAwait(false);

            return;
        }

        using (subscriber)
        {
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "text/event-stream; charset=utf-8";

            // 这几个头缺一不可：no-cache 防浏览器/代理缓存，
            // X-Accel-Buffering 让 nginx 别攒够缓冲区才发（否则「实时」会变成几秒一批）。
            http.Response.Headers.CacheControl = "no-cache, no-store";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Response.Headers.Connection = "keep-alive";

            try
            {
                // 先补发已入库的最近日志，避免「任务跑到一半才打开抽屉时前面全空」。
                // 之后进来的日志走实时通道；两者之间理论上可能重复一条，前端按 (timestamp,message) 去重。
                await ReplayAsync(http, id, cancellationToken).ConfigureAwait(false);

                await http.Response.WriteAsync("event: ready\ndata: {}\n\n", cancellationToken).ConfigureAwait(false);
                await http.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

                await PumpAsync(http, subscriber, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 浏览器关掉页面/locale 跳转：正常路径，不记错误。
            }
        }
    }

    /// <summary>补发已经落库的日志（最多 200 条，够把当前上下文接上）。</summary>
    private static async Task ReplayAsync(HttpContext http, string id, CancellationToken cancellationToken)
    {
        if (http.RequestServices.GetService<IJobLogStore>() is not { } store)
        {
            return;
        }

        IReadOnlyList<JobLogEntry> entries;

        try
        {
            entries = await store.ReadAsync(id, JobLogQuery.DefaultLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 补发失败不影响实时推送：只是历史少了一段。
            return;
        }

        foreach (var entry in entries)
        {
            await WriteLogEventAsync(http, entry, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>持续推送，直到客户端断开。空闲时每 15 秒发一次注释行保活。</summary>
    private static async Task PumpAsync(
        HttpContext http,
        JobLogStreamHub.Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var reader = subscriber.Reader;
        var heartbeat = TimeSpan.FromSeconds(15);

        while (!cancellationToken.IsCancellationRequested)
        {
            // 同时等「有日志」和「心跳到期」，谁先来算谁。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(heartbeat);

            var hasData = false;

            try
            {
                hasData = await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 到点了没日志：发个 SSE 注释行。浏览器会忽略它，但连接不会因为空闲被中间设备掐掉。
                await http.Response.WriteAsync(": ping\n\n", cancellationToken).ConfigureAwait(false);
                await http.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!hasData)
            {
                // 订阅被 Dispose（服务端主动收尾），正常退出。
                break;
            }

            while (reader.TryRead(out var entry))
            {
                await WriteLogEventAsync(http, entry, cancellationToken).ConfigureAwait(false);
            }

            await http.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>把一条日志写成 SSE 事件。字段与 <c>GET /executions/{id}/logs</c> 保持一致。</summary>
    /// <remarks>
    /// 用不转义非 ASCII 的编码器：默认编码器会把每个汉字写成 <c>\uXXXX</c>（6 字节），
    /// 中文日志流经 SSE 时体积会翻好几倍。语义不变，只是在流里更紧凑。
    /// </remarks>
    private static Task WriteLogEventAsync(HttpContext http, JobLogEntry entry, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(
            new
            {
                timestampUtc = entry.TimestampUtc,
                level = entry.Level.ToString(),
                category = entry.Category,
                message = entry.Message,
            },
            StreamJsonOptions);

        return http.Response.WriteAsync($"event: log\ndata: {payload}\n\n", cancellationToken);
    }

    private static readonly JsonSerializerOptions StreamJsonOptions = new(QuartzBoxApiConventions.JsonOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task<IResult> StatsAsync(HttpContext http)
    {        if (http.RequestServices.GetService<IJobExecutionStore>() is not IJobExecutionStatisticsStore stats)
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

        // 一次批量读完这批 firing 的进度，避免逐个查询。
        var progressStore = http.RequestServices.GetService<IJobProgressStore>();
        var progressById = progressStore is null
            ? new Dictionary<string, JobProgressSnapshot>(StringComparer.Ordinal)
            : progressStore.ReadMany(executing.Select(static context => context.FireInstanceId))
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);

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
            context.Recovering,
            progressById.TryGetValue(context.FireInstanceId, out var snapshot)
                ? new ApiContracts.ProgressInfo(snapshot.Percent, snapshot.Message, snapshot.UpdatedAtUtc)
                : null)).ToArray();

        return Results.Json(
            new { items, count = items.Length, scope = "this-node" },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 读一次执行的进度快照。没有进度上报、或进度采集关闭时返回 <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 进度是附加信息，读失败按「没有」处理，不让详情或运行中列表整体失败。
    /// </remarks>
    private static ApiContracts.ProgressInfo? ReadProgress(HttpContext http, string id)
    {
        if (http.RequestServices.GetService<IJobProgressStore>() is not { } store)
        {
            return null;
        }

        try
        {
            return store.Read(id) is { } snapshot
                ? new ApiContracts.ProgressInfo(snapshot.Percent, snapshot.Message, snapshot.UpdatedAtUtc)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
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
