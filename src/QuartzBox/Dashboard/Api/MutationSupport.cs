namespace QuartzBox;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>写操作的公共逻辑：审计、暂停原因、批量结果与错误映射。</summary>
internal static class MutationSupport
{
    /// <summary>审计动作名。</summary>
    internal static class Actions
    {
        public const string JobPause = "job.pause";
        public const string JobResume = "job.resume";
        public const string JobTrigger = "job.trigger";
        public const string JobInterrupt = "job.interrupt";
        public const string JobDelete = "job.delete";
        public const string TriggerPause = "trigger.pause";
        public const string TriggerResume = "trigger.resume";
        public const string TriggerDelete = "trigger.delete";
        public const string TriggerResetError = "trigger.resetError";
        public const string TriggerReschedule = "trigger.reschedule";
        public const string SchedulerStart = "scheduler.start";
        public const string SchedulerStandby = "scheduler.standby";
        public const string SchedulerPauseAll = "scheduler.pauseAll";
        public const string SchedulerResumeAll = "scheduler.resumeAll";
        public const string SchedulerClear = "scheduler.clear";
    }

    /// <summary>请求体：定位一个任务或触发器。</summary>
    internal sealed record KeyRequest(string? Name, string? Group, string? Reason);

    /// <summary>请求体：批量操作。</summary>
    internal sealed record BulkRequest(string? Action, IReadOnlyList<KeyRequest>? Items);

    /// <summary>批量操作中单项的结果。</summary>
    internal sealed record BulkItemResult(string Target, bool Succeeded, string? Message = null);

    internal static string CurrentUser(HttpContext http) =>
        http.User.Identity?.Name ?? "(anonymous)";

    internal static string JobTarget(JobKey key) => $"job:{key.Group}.{key.Name}";

    internal static string TriggerTarget(TriggerKey key) => $"trigger:{key.Group}.{key.Name}";

    internal static string GroupTarget(string kind, string group) => $"{kind}:{group}";

    /// <summary>记录一条审计。</summary>
    internal static void Audit(HttpContext http, string action, string target, bool succeeded, string? message = null)
    {
        var store = http.RequestServices.GetService<IQuartzBoxAuditStore>();
        store?.Append(new QuartzBoxAuditEntry(DateTimeOffset.UtcNow, CurrentUser(http), action, target, succeeded, message));
    }

    /// <summary>把 <see cref="SchedulerException"/> 映射成合适的 HTTP 结果。</summary>
    internal static IResult MapSchedulerException(SchedulerException exception, string target) => exception switch
    {
        ObjectAlreadyExistsException => QuartzBoxApiConventions.Conflict(exception.Message),
        _ => QuartzBoxApiConventions.Conflict($"{target}: {exception.Message}"),
    };

    /// <summary>把 <see cref="KeyRequest"/> 解析成任务 key。</summary>
    internal static bool TryGetJobKey(KeyRequest request, out JobKey key, out string? error)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            key = null!;
            error = "Body field 'name' is required.";
            return false;
        }

        key = new JobKey(request.Name, NormalizeGroup(request.Group));
        error = null;
        return true;
    }

    /// <summary>把 <see cref="KeyRequest"/> 解析成触发器 key。</summary>
    internal static bool TryGetTriggerKey(KeyRequest request, out TriggerKey key, out string? error)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            key = null!;
            error = "Body field 'name' is required.";
            return false;
        }

        key = new TriggerKey(request.Name, NormalizeGroup(request.Group));
        error = null;
        return true;
    }

    private static string NormalizeGroup(string? group) =>
        string.IsNullOrWhiteSpace(group) ? SchedulerConstants.DefaultGroup : group;
}
