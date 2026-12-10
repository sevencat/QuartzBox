namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Spi;

/// <summary>从 Dashboard 创建或替换任务（对应 Hangfire 的 Recurring Jobs）。</summary>
/// <remarks>
/// 只能创建目录里的类型（<see cref="QuartzBoxJobCatalog"/>），因此不会因为界面输入类型名
/// 就把任意可实例化的类塞进调度器。
/// </remarks>
internal static class QuartzBoxJobCreateEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapPost("/jobs", (Delegate) CreateAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobCreate");

        api.MapPut("/jobs", (Delegate) ReplaceAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.JobReplace");
    }

    private static async Task<IResult> CreateAsync(HttpContext http, CreateJobRequest request)
    {
        var cancellationToken = http.RequestAborted;
        var catalog = http.RequestServices.GetRequiredService<QuartzBoxJobCatalog>();

        if (!catalog.TryResolveType(request.JobType, out var jobType))
        {
            return QuartzBoxApiConventions.Invalid(
                $"Job type '{request.JobType}' is not in the catalog. Register it with QuartzBoxOptions.JobCatalog.");
        }

        var descriptor = QuartzBoxJobCatalog.Describe(jobType);
        var name = string.IsNullOrWhiteSpace(request.Name) ? jobType.Name : request.Name!.Trim();
        var group = string.IsNullOrWhiteSpace(request.Group) ? descriptor.Group : request.Group!.Trim();

        if (!TryBuildDataMap(descriptor, request.Data, out var dataMap, out var dataError))
        {
            return QuartzBoxApiConventions.Invalid(dataError!);
        }

        // 没有调度时任务必须是 durable，否则 Quartz 会在没有任何触发器时直接丢弃它。
        var hasSchedule = request.Schedule is not null;
        var detailBuilder = JobBuilder.Create(jobType)
            .WithIdentity(name, group)
            .UsingJobData(dataMap);

        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            detailBuilder = detailBuilder.WithDescription(request.Description.Trim());
        }

        if (!hasSchedule)
        {
            detailBuilder = detailBuilder.StoreDurably();
        }

        var detail = detailBuilder.Build();

        ITrigger? trigger = null;

        if (hasSchedule)
        {
            if (!TriggerScheduleBuilder.TryBuild(request.Schedule, out var schedule, out var scheduleError))
            {
                return QuartzBoxApiConventions.Invalid(scheduleError!);
            }

            var triggerName = string.IsNullOrWhiteSpace(request.TriggerName)
                ? name + "-trigger"
                : request.TriggerName!.Trim();

            var triggerBuilder = TriggerBuilder.Create()
                .WithIdentity(triggerName, group)
                .ForJob(detail)
                .WithSchedule(schedule);

            if (TriggerScheduleBuilder.GetStartAt(request.Schedule) is { } startAt)
            {
                triggerBuilder = triggerBuilder.StartAt(startAt);
            }
            else
            {
                triggerBuilder = triggerBuilder.StartNow();
            }

            trigger = triggerBuilder.Build();
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var jobKey = detail.Key;

        if (await scheduler.CheckExists(jobKey, cancellationToken).ConfigureAwait(false))
        {
            MutationSupport.Audit(http, "job.create", MutationSupport.JobTarget(jobKey), succeeded: false, "already exists");

            return QuartzBoxApiConventions.Conflict(
                $"Job '{jobKey.Group}.{jobKey.Name}' already exists. Use PUT to replace its data or DELETE first.");
        }

        try
        {
            if (trigger is null)
            {
                // 没有触发器：任务是 durable 的，直接加入存储等待后续绑定触发器。
                await scheduler.AddJob(detail, replace: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await scheduler.ScheduleJob(detail, trigger, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ObjectAlreadyExistsException exception)
        {
            MutationSupport.Audit(http, "job.create", MutationSupport.JobTarget(jobKey), succeeded: false, exception.Message);
            return QuartzBoxApiConventions.Conflict(exception.Message);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, "job.create", MutationSupport.JobTarget(jobKey), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.JobTarget(jobKey));
        }

        MutationSupport.Audit(http, "job.create", MutationSupport.JobTarget(jobKey), succeeded: true, descriptor.Name);

        return Results.Json(
            new
            {
                job = MutationSupport.JobTarget(jobKey),
                trigger = trigger is null ? null : MutationSupport.TriggerTarget(trigger.Key),
                durable = !hasSchedule,
                nextFireTimeUtc = trigger?.GetNextFireTimeUtc(),
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>替换已有任务的 JobDataMap（保持身份与触发器不变）。</summary>
    private static async Task<IResult> ReplaceAsync(HttpContext http, ReplaceJobRequest request)
    {
        var cancellationToken = http.RequestAborted;

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return QuartzBoxApiConventions.Invalid("Body field 'name' is required.");
        }

        var jobKey = new JobKey(request.Name.Trim(), string.IsNullOrWhiteSpace(request.Group)
            ? SchedulerConstants.DefaultGroup
            : request.Group!.Trim());

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var existing = await scheduler.GetJobDetail(jobKey, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return QuartzBoxApiConventions.NotFound("Job", $"{jobKey.Group}.{jobKey.Name}");
        }

        // 正在执行的实例读到的是旧 JobDataMap；此时替换会和运行中的作业产生歧义。
        var executing = await scheduler.GetCurrentlyExecutingJobs(cancellationToken).ConfigureAwait(false);

        if (executing.Any(context => context.JobDetail.Key.Equals(jobKey)))
        {
            return QuartzBoxApiConventions.Conflict(
                $"Job '{jobKey.Group}.{jobKey.Name}' is currently executing. Interrupt it or wait for it to finish.");
        }

        var catalog = http.RequestServices.GetRequiredService<QuartzBoxJobCatalog>();

        // 目录里没有该类型时（例如任务只在代码里 AddJob 注册过），退化为「原样存字符串」。
        var descriptor = catalog.TryResolveType(existing.JobType.FullName, out var jobType)
            ? QuartzBoxJobCatalog.Describe(jobType)
            : new QuartzBoxJobDescriptor(
                existing.JobType.FullName ?? existing.JobType.Name,
                existing.JobType.Name,
                jobKey.Group,
                null,
                Array.Empty<QuartzBoxJobParameterDescriptor>());

        if (!TryBuildDataMap(descriptor, request.Data, out var dataMap, out var dataError))
        {
            return QuartzBoxApiConventions.Invalid(dataError!);
        }

        var description = string.IsNullOrWhiteSpace(request.Description) ? existing.Description : request.Description!.Trim();

        // 用公开的 JobBuilder 重建任务定义：保留身份、类型、durable 与恢复语义，只换数据。
        var builder = JobBuilder.Create(existing.JobType)
            .WithIdentity(jobKey)
            .WithDescription(description)
            .StoreDurably(existing.Durable)
            .RequestRecovery(existing.RequestsRecovery);

        foreach (var pair in dataMap)
        {
            builder = builder.UsingJobData(pair.Key, pair.Value?.ToString());
        }

        var replaced = builder.Build();

        try
        {
            // replace: true 只换任务定义，触发器保持不动。
            await scheduler.AddJob(replaced, replace: true, storeNonDurableWhileAwaitingScheduling: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, "job.replace", MutationSupport.JobTarget(jobKey), succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, MutationSupport.JobTarget(jobKey));
        }

        MutationSupport.Audit(http, "job.replace", MutationSupport.JobTarget(jobKey), succeeded: true);

        return Results.Json(
            new { job = MutationSupport.JobTarget(jobKey), dataMapKeys = dataMap.Keys.ToArray() },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 按 schema 把界面传来的文本值转成 JobDataMap。
    /// 未在 schema 里声明的键允许额外传入（存为字符串），方便临时参数。
    /// </summary>
    private static bool TryBuildDataMap(
        QuartzBoxJobDescriptor descriptor,
        IReadOnlyDictionary<string, string?>? data,
        out JobDataMap map,
        out string? error)
    {
        map = new JobDataMap();
        error = null;

        var input = data ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        var schema = descriptor.Parameters.ToDictionary(static item => item.Key, StringComparer.Ordinal);

        // 先按 schema 处理：必填校验与强类型转换。
        foreach (var parameter in descriptor.Parameters)
        {
            input.TryGetValue(parameter.Key, out var raw);

            if (string.IsNullOrEmpty(raw) && parameter.DefaultValue is { } fallback)
            {
                raw = fallback;
            }

            if (!QuartzBoxJobCatalog.TryConvert(parameter, raw, out var converted, out var conversionError))
            {
                error = conversionError;
                return false;
            }

            if (converted is not null)
            {
                map[parameter.Key] = converted;
            }
        }

        // schema 之外的键按字符串存，避免界面多加一个参数就必须改代码。
        foreach (var pair in input)
        {
            if (schema.ContainsKey(pair.Key) || string.IsNullOrEmpty(pair.Value))
            {
                continue;
            }

            map[pair.Key] = pair.Value!;
        }

        return true;
    }

    /// <summary>创建任务请求体。</summary>
    /// <param name="JobType">目录里的类型全名。</param>
    /// <param name="Name">任务名；为空时用类型名。</param>
    /// <param name="Group">分组；为空时用目录里的默认分组。</param>
    /// <param name="Description">描述。</param>
    /// <param name="Data">JobDataMap，值为文本形式，按 schema 转换。</param>
    /// <param name="Schedule">调度；为空时创建 durable 任务。</param>
    /// <param name="TriggerName">触发器名；为空时用 <c>{name}-trigger</c>。</param>
    internal sealed record CreateJobRequest(
        string? JobType,
        string? Name,
        string? Group,
        string? Description,
        IReadOnlyDictionary<string, string?>? Data,
        ScheduleSpec? Schedule,
        string? TriggerName);

    /// <summary>替换任务请求体。</summary>
    internal sealed record ReplaceJobRequest(
        string? Name,
        string? Group,
        string? Description,
        IReadOnlyDictionary<string, string?>? Data);
}
