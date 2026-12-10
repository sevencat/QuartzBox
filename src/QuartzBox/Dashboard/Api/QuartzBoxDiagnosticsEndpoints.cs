namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Quartz;
using Quartz.Impl.Triggers;

/// <summary>
/// 诊断端点：解释一个触发器为什么没有触发（对应 Quartz 4 的 "Why isn't it firing?"）。
/// </summary>
/// <remarks>
/// Quartz 3 没有 4.x 的诊断 API，所以这里按运维实际排查顺序逐项检查：
/// 调度器 → 触发器状态 → 组暂停 → 并发占用 → 执行组限额 → misfire → 日历 → 下次触发 → 上次执行。
/// 每次请求各读一次，不做轮询。
/// </remarks>
internal static class QuartzBoxDiagnosticsEndpoints
{
    /// <summary>判定级别。</summary>
    internal static class Levels
    {
        public const string Ok = "ok";
        public const string Info = "info";
        public const string Warn = "warn";
        public const string Block = "block";
        public const string Unknown = "unknown";
    }

    /// <summary>检查项的稳定标识，前端可据此显示图标或提供修复按钮。</summary>
    internal static class Checks
    {
        public const string Scheduler = "scheduler";
        public const string TriggerState = "trigger-state";
        public const string TriggerGroupPaused = "trigger-group-paused";
        public const string JobGroupPaused = "job-group-paused";
        public const string Concurrency = "concurrency";
        public const string ExecutionLimit = "execution-limit";
        public const string Misfire = "misfire";
        public const string Calendar = "calendar";
        public const string NextFire = "next-fire";
        public const string LastRun = "last-run";
    }

    /// <summary>建议的修复动作，前端映射到对应的写操作端点。</summary>
    internal static class Fixes
    {
        public const string ResumeTrigger = "resume-trigger";
        public const string ResumeTriggerGroup = "resume-trigger-group";
        public const string ResumeJobGroup = "resume-job-group";
        public const string ResetError = "reset-error";
        public const string StartScheduler = "start-scheduler";
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/diagnostics/trigger", (Delegate) GetTriggerAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.DiagnosticsTrigger");
    }

    private static async Task<IResult> GetTriggerAsync(HttpContext http)
    {
        var cancellationToken = http.RequestAborted;

        if (!SchedulerQuery.TryParseTriggerKey(http, out var key, out var error))
        {
            return QuartzBoxApiConventions.Invalid(error!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var trigger = await scheduler.GetTrigger(key, cancellationToken).ConfigureAwait(false);

        if (trigger is null)
        {
            // 从任务页进入时手里是 job key。没有同名触发器时退化为按任务找：
            // 该任务只有一个触发器就直接用它，多个则要求调用方明确指定，避免猜错。
            var jobKey = new JobKey(key.Name, key.Group);
            var ofJob = await scheduler.GetTriggersOfJob(jobKey, cancellationToken).ConfigureAwait(false);

            if (ofJob.Count == 1)
            {
                trigger = ofJob.First();
                key = trigger.Key;
            }
            else if (ofJob.Count > 1)
            {
                return QuartzBoxApiConventions.Invalid(
                    $"Job '{jobKey.Group}.{jobKey.Name}' has {ofJob.Count} triggers; "
                    + "pass the trigger name in 'name' to pick one.");
            }
        }

        if (trigger is null)
        {
            // 一次性触发器执行完后，Quartz 会把它（连同非 durable 的任务）从调度器移除，
            // 所以「查不到」往往意味着它已经跑完了。把这一点写进提示，避免被误读成配置错误。
            return Results.Problem(
                title: "Not found",
                detail: $"Trigger '{key.Group}.{key.Name}' is not in the scheduler. "
                    + "It may have completed and been removed by Quartz (one-shot triggers and non-durable jobs are deleted after their last fire).",
                statusCode: StatusCodes.Status404NotFound);
        }

        var metadata = await scheduler.GetMetaData(cancellationToken).ConfigureAwait(false);
        var state = await scheduler.GetTriggerState(key, cancellationToken).ConfigureAwait(false);
        var jobDetail = await scheduler.GetJobDetail(trigger.JobKey, cancellationToken).ConfigureAwait(false);

        var checks = new List<DiagnosticCheck>();

        checks.Add(CheckScheduler(metadata));
        checks.Add(CheckTriggerState(state));
        checks.Add(CheckTriggerGroup(await scheduler.IsTriggerGroupPaused(key.Group, cancellationToken).ConfigureAwait(false)));
        checks.Add(CheckJobGroup(await scheduler.IsJobGroupPaused(trigger.JobKey.Group, cancellationToken).ConfigureAwait(false)));
        checks.Add(await CheckConcurrencyAsync(scheduler, trigger, jobDetail, cancellationToken).ConfigureAwait(false));
        checks.Add(CheckExecutionLimit(http, trigger));
        checks.Add(CheckMisfire(http, trigger));
        checks.Add(await CheckCalendarAsync(scheduler, trigger, cancellationToken).ConfigureAwait(false));
        checks.Add(CheckNextFire(trigger));
        checks.Add(await CheckLastRunAsync(http, trigger, cancellationToken).ConfigureAwait(false));

        var dto = new TriggerDiagnosticsDto(
            key.Name,
            key.Group,
            trigger.JobKey.Name,
            trigger.JobKey.Group,
            state.ToString(),
            ComputeVerdict(checks),
            trigger.GetNextFireTimeUtc(),
            DateTimeOffset.UtcNow,
            checks);

        return Results.Json(dto, QuartzBoxApiConventions.JsonOptions);
    }

    private static DiagnosticCheck CheckScheduler(SchedulerMetaData metadata)
    {
        if (metadata.Shutdown)
        {
            return new DiagnosticCheck(
                Levels.Block,
                Checks.Scheduler,
                "调度器已关闭",
                "调度器处于 shutdown 状态，任何触发器都不会触发。",
                Fixes.StartScheduler);
        }

        if (metadata.InStandbyMode)
        {
            return new DiagnosticCheck(
                Levels.Block,
                Checks.Scheduler,
                "调度器处于待机",
                "standby 模式下调度器不会获取任何触发器。",
                Fixes.StartScheduler);
        }

        if (!metadata.Started)
        {
            return new DiagnosticCheck(
                Levels.Block,
                Checks.Scheduler,
                "调度器未启动",
                "调度器尚未 start，触发器不会被获取。",
                Fixes.StartScheduler);
        }

        return new DiagnosticCheck(
            Levels.Ok,
            Checks.Scheduler,
            "调度器运行中",
            $"已运行自 {metadata.RunningSince?.ToLocalTime():f}，累计执行 {metadata.NumberOfJobsExecuted} 次。");
    }

    private static DiagnosticCheck CheckTriggerState(TriggerState state) => state switch
    {
        TriggerState.Normal => new DiagnosticCheck(
            Levels.Ok,
            Checks.TriggerState,
            "触发器状态正常",
            "触发器处于 Normal，等待下次触发。"),

        TriggerState.Paused => new DiagnosticCheck(
            Levels.Block,
            Checks.TriggerState,
            "触发器已暂停",
            "暂停的触发器不会被获取，需要恢复后才会继续触发。",
            Fixes.ResumeTrigger),

        TriggerState.Blocked => new DiagnosticCheck(
            Levels.Warn,
            Checks.TriggerState,
            "触发器被并发限制阻塞",
            "该任务标记了禁止并发执行，且上一次执行尚未结束；本次触发会被跳过，执行完成后自动解除。"),

        TriggerState.Error => new DiagnosticCheck(
            Levels.Block,
            Checks.TriggerState,
            "触发器处于错误状态",
            "连续触发失败达到上限（quartz.jobStore.maxConsecutiveFireFailures）后触发器被置为 ERROR，不会再触发。",
            Fixes.ResetError),

        TriggerState.Complete => new DiagnosticCheck(
            Levels.Warn,
            Checks.TriggerState,
            "触发器已完成",
            "触发器不会再产生新的触发时间（通常是一次性触发器已经执行过，或已超过结束时间）。"),

        _ => new DiagnosticCheck(
            Levels.Unknown,
            Checks.TriggerState,
            "触发器状态未知",
            $"Quartz 返回了未识别的状态：{state}。"),
    };

    private static DiagnosticCheck CheckTriggerGroup(bool paused) => paused
        ? new DiagnosticCheck(
            Levels.Block,
            Checks.TriggerGroupPaused,
            "触发器所在组已暂停",
            "整组的触发器都被暂停，需要恢复该组。",
            Fixes.ResumeTriggerGroup)
        : new DiagnosticCheck(
            Levels.Ok,
            Checks.TriggerGroupPaused,
            "触发器组未暂停",
            "触发器所在组处于正常状态。");

    private static DiagnosticCheck CheckJobGroup(bool paused) => paused
        ? new DiagnosticCheck(
            Levels.Block,
            Checks.JobGroupPaused,
            "任务所在组已暂停",
            "整组的任务都被暂停，需要恢复该组。",
            Fixes.ResumeJobGroup)
        : new DiagnosticCheck(
            Levels.Ok,
            Checks.JobGroupPaused,
            "任务组未暂停",
            "任务所在组处于正常状态。");

    private static async Task<DiagnosticCheck> CheckConcurrencyAsync(
        IScheduler scheduler,
        ITrigger trigger,
        IJobDetail? jobDetail,
        CancellationToken cancellationToken)
    {
        if (jobDetail is null)
        {
            return new DiagnosticCheck(
                Levels.Warn,
                Checks.Concurrency,
                "关联的任务不存在",
                "触发器指向的任务已不在调度器里，触发时会失败。");
        }

        if (!jobDetail.ConcurrentExecutionDisallowed)
        {
            return new DiagnosticCheck(
                Levels.Ok,
                Checks.Concurrency,
                "允许并发执行",
                "该任务没有标记 DisallowConcurrentExecution，不会因上一次执行未结束而被跳过。");
        }

        var executing = await scheduler.GetCurrentlyExecutingJobs(cancellationToken).ConfigureAwait(false);
        var runningCount = executing.Count(context => context.JobDetail.Key.Equals(jobDetail.Key));

        return runningCount > 0
            ? new DiagnosticCheck(
                Levels.Warn,
                Checks.Concurrency,
                "任务正在执行且禁止并发",
                $"当前有 {runningCount} 个实例在运行；本次触发会被跳过，等执行结束后恢复。")
            : new DiagnosticCheck(
                Levels.Ok,
                Checks.Concurrency,
                "禁止并发但当前没有实例在跑",
                "任务标记了 DisallowConcurrentExecution，当前没有正在运行的实例，可以正常触发。");
    }

    /// <summary>
    /// 执行组限额。Quartz 3 没有公开查询 API，只能从 <see cref="QuartzOptions"/> 里读配置。
    /// </summary>
    private static DiagnosticCheck CheckExecutionLimit(HttpContext http, ITrigger trigger)
    {
        var group = (trigger as AbstractTrigger)?.ExecutionGroup;

        if (string.IsNullOrEmpty(group))
        {
            return new DiagnosticCheck(
                Levels.Info,
                Checks.ExecutionLimit,
                "未设置执行组",
                "触发器没有执行组标签，不受分组限额限制。");
        }

        var options = http.RequestServices.GetService<IOptions<QuartzOptions>>()?.Value;
        var limit = ReadExecutionLimit(options, group);

        return limit switch
        {
            null => new DiagnosticCheck(
                Levels.Info,
                Checks.ExecutionLimit,
                $"执行组 '{group}' 不限并发",
                "本节点没有为该执行组配置限额。"),
            0 => new DiagnosticCheck(
                Levels.Block,
                Checks.ExecutionLimit,
                $"执行组 '{group}' 被禁止在本节点运行",
                "限额为 0 表示该组在本节点完全不执行。"),
            _ => new DiagnosticCheck(
                Levels.Ok,
                Checks.ExecutionLimit,
                $"执行组 '{group}' 限额 {limit}",
                $"该组最多同时运行 {limit} 个实例。"),
        };
    }

    private static DiagnosticCheck CheckMisfire(HttpContext http, ITrigger trigger)
    {
        var threshold = ReadMisfireThreshold(http.RequestServices.GetService<IOptions<QuartzOptions>>()?.Value);
        var next = trigger.GetNextFireTimeUtc();

        if (next is null)
        {
            return new DiagnosticCheck(
                Levels.Info,
                Checks.Misfire,
                "没有下次触发时间",
                "触发器已不再产生触发时间，misfire 检查不适用。");
        }

        var overdue = DateTimeOffset.UtcNow - next.Value;

        if (overdue > threshold)
        {
            return new DiagnosticCheck(
                Levels.Warn,
                Checks.Misfire,
                "已超过下次触发时间",
                $"计划触发时间是 {next.Value:u}，已过去 {Describe(overdue)}，超过 misfire 阈值 {Describe(threshold)}。"
                + "实际是 misfire 策略（如补跑或跳过）决定的行为，不一定代表没有触发。");
        }

        return new DiagnosticCheck(
            Levels.Ok,
            Checks.Misfire,
            "未超过 misfire 阈值",
            $"距离下次触发还有 {Describe(next.Value - DateTimeOffset.UtcNow)}（阈值 {Describe(threshold)}）。");
    }

    private static async Task<DiagnosticCheck> CheckCalendarAsync(
        IScheduler scheduler,
        ITrigger trigger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(trigger.CalendarName))
        {
            return new DiagnosticCheck(
                Levels.Ok,
                Checks.Calendar,
                "没有关联日历",
                "触发器不受日历排除规则影响。");
        }

        var calendar = await scheduler.GetCalendar(trigger.CalendarName, cancellationToken).ConfigureAwait(false);

        if (calendar is null)
        {
            return new DiagnosticCheck(
                Levels.Warn,
                Checks.Calendar,
                "关联的日历不存在",
                $"触发器引用了日历 '{trigger.CalendarName}'，但调度器里找不到它。");
        }

        var now = DateTimeOffset.UtcNow;

        return calendar.IsTimeIncluded(now)
            ? new DiagnosticCheck(
                Levels.Ok,
                Checks.Calendar,
                $"日历 '{trigger.CalendarName}' 不排除当前时间",
                $"日历类型 {calendar.GetType().Name}。")
            : new DiagnosticCheck(
                Levels.Info,
                Checks.Calendar,
                $"当前时间被日历 '{trigger.CalendarName}' 排除",
                "排除时段内不会触发，这是日历的正常行为。");
    }

    private static DiagnosticCheck CheckNextFire(ITrigger trigger)
    {
        var next = trigger.GetNextFireTimeUtc();

        return next is null
            ? new DiagnosticCheck(
                Levels.Warn,
                Checks.NextFire,
                "不会再触发",
                "Quartz 已经算不出下一次触发时间，触发器事实上已经结束。")
            : new DiagnosticCheck(
                Levels.Ok,
                Checks.NextFire,
                "已排定下次触发",
                $"下次触发时间：{next.Value:u}（本地时间 {next.Value.ToLocalTime():f}）。");
    }

    private static async Task<DiagnosticCheck> CheckLastRunAsync(
        HttpContext http,
        ITrigger trigger,
        CancellationToken cancellationToken)
    {
        var store = http.RequestServices.GetService<IJobExecutionStore>();

        if (store is null)
        {
            return new DiagnosticCheck(
                Levels.Unknown,
                Checks.LastRun,
                "未启用执行历史",
                "无法判断上一次执行结果；开启 QuartzBoxOptions.EnableExecutionHistory 后可查看。");
        }

        var recent = await store.QueryAsync(
            new JobExecutionQuery
            {
                JobName = trigger.JobKey.Name,
                JobGroup = trigger.JobKey.Group,
                Page = 1,
                PageSize = 5,
            },
            cancellationToken).ConfigureAwait(false);

        var last = recent.Items.FirstOrDefault();

        if (last is null)
        {
            return new DiagnosticCheck(
                Levels.Info,
                Checks.LastRun,
                "没有执行记录",
                "该任务在本进程还没有执行记录（或记录已被保留策略清理）。");
        }

        return last.Status switch
        {
            JobExecutionStatus.Failed => new DiagnosticCheck(
                Levels.Warn,
                Checks.LastRun,
                "上一次执行失败",
                $"{last.FinishedAtUtc:u}：{last.ExceptionType}: {last.ExceptionMessage}"),
            JobExecutionStatus.Cancelled => new DiagnosticCheck(
                Levels.Warn,
                Checks.LastRun,
                "上一次执行被取消",
                $"{last.FinishedAtUtc:u} 的执行在完成前被取消。"),
            JobExecutionStatus.Running => new DiagnosticCheck(
                Levels.Info,
                Checks.LastRun,
                "当前正在执行",
                $"本次执行开始于 {last.StartedAtUtc:u}。"),
            _ => new DiagnosticCheck(
                Levels.Ok,
                Checks.LastRun,
                "上一次执行成功",
                $"{last.FinishedAtUtc:u}，耗时 {last.Duration?.TotalMilliseconds:0} ms。"),
        };
    }

    private static string ComputeVerdict(IReadOnlyList<DiagnosticCheck> checks)
    {
        if (checks.Any(static check => check.Level == Levels.Block))
        {
            return "blocked";
        }

        if (checks.Any(static check => check.Level == Levels.Warn))
        {
            return "attention";
        }

        return "firing";
    }

    private static TimeSpan ReadMisfireThreshold(QuartzOptions? options)
    {
        const string key = "quartz.jobStore.misfireThreshold";

        // QuartzOptions 是 Dictionary，索引缺失的 key 会抛异常，必须用 TryGetValue。
        if (options is not null
            && options.TryGetValue(key, out var raw)
            && int.TryParse(raw, out var milliseconds)
            && milliseconds > 0)
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        // Quartz 的默认值（quartz.config 里 60000 毫秒）。
        return TimeSpan.FromSeconds(60);
    }

    private static int? ReadExecutionLimit(QuartzOptions? options, string group)
    {
        if (options is null)
        {
            return null;
        }

        // 具体组的配置优先，其次是 "*" 通配；"unlimited" 表示不限。
        if (!options.TryGetValue("quartz.executionLimit." + group, out var raw)
            && !options.TryGetValue("quartz.executionLimit.*", out raw))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw, "unlimited", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return int.TryParse(raw, out var limit) ? limit : null;
    }

    private static string Describe(TimeSpan span)
    {
        var text = span < TimeSpan.Zero ? span.Negate() : span;

        return text.TotalMinutes < 1
            ? $"{text.TotalSeconds:0} 秒"
            : text.TotalHours < 1
                ? $"{text.TotalMinutes:0} 分钟"
                : $"{text.TotalHours:0.#} 小时";
    }

    /// <summary>单条检查结果。</summary>
    /// <param name="Level">判定级别：ok / info / warn / block / unknown。</param>
    /// <param name="Code">稳定标识。</param>
    /// <param name="Title">标题。</param>
    /// <param name="Detail">解释。</param>
    /// <param name="Fix">可选的修复动作标识。</param>
    internal sealed record DiagnosticCheck(string Level, string Code, string Title, string Detail, string? Fix = null);

    /// <summary>
    /// 诊断结果。<see cref="Verdict"/> 是汇总判定（firing / attention / blocked），
    /// <see cref="Checks"/> 是逐项检查明细。
    /// </summary>
    internal sealed record TriggerDiagnosticsDto(
        string Name,
        string Group,
        string JobName,
        string JobGroup,
        string State,
        string Verdict,
        DateTimeOffset? NextFireTimeUtc,
        DateTimeOffset ServerTimeUtc,
        IReadOnlyList<DiagnosticCheck> Checks);
}
