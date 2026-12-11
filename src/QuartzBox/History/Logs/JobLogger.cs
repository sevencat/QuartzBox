namespace QuartzBox;

using Microsoft.Extensions.Logging;

using Quartz;

/// <summary>
/// <see cref="IJobLogger"/> 的默认实现：把调用方的消息按 firing 归属送去日志记录器。
/// </summary>
/// <remarks>
/// 执行上下文只用于取 <see cref="IJobExecutionContext.FireInstanceId"/> 等归属信息；
/// 方法参数里显式带 context 而不是依赖 AsyncLocal，是因为任务体本来就拿着它，
/// 这样调用处一目了然，也不受执行上下文流动的影响。
/// </remarks>
internal sealed class JobLogger : IJobLogger
{
    private readonly JobLogRecorder recorder;

    public JobLogger(JobLogRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);

        this.recorder = recorder;
    }

    /// <summary><see cref="IJobLogger"/> 的来源默认是入库。</summary>
    private const bool StoreByDefault = true;

    /// <inheritdoc />
    public Task DebugAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogAsync(context, LogLevel.Debug, message, persist);

    /// <inheritdoc />
    public Task InfoAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogAsync(context, LogLevel.Information, message, persist);

    /// <inheritdoc />
    public Task WarnAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogAsync(context, LogLevel.Warning, message, persist);

    /// <inheritdoc />
    public Task ErrorAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogAsync(context, LogLevel.Error, message, persist);

    /// <inheritdoc />
    public Task ErrorAsync(
        IJobExecutionContext context,
        string message,
        Exception exception,
        JobLogPersist persist = JobLogPersist.Default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return LogAsync(context, LogLevel.Error, Merge(message, exception), persist);
    }

    /// <inheritdoc />
    public Task LogAsync(
        IJobExecutionContext context,
        LogLevel level,
        string message,
        JobLogPersist persist = JobLogPersist.Default)
    {
        if (context is null || message is null)
        {
            // 日志调用永不抛异常：参数不全就静默跳过。
            return Task.CompletedTask;
        }

        var entry = new JobLogEntry(
            DateTimeOffset.UtcNow,
            context.FireInstanceId,
            context.JobDetail.Key.Name,
            context.JobDetail.Key.Group,
            level,
            // 显式日志没有 ILogger 类别，用固定名字便于在界面上区分来源。
            "Job",
            JobLogCapture.Truncate(message));

        recorder.Record(entry, persist, StoreByDefault);
        return Task.CompletedTask;
    }

    /* ---------- 不接收 context 的重载：归属由 JobLogScope 推断 ---------- */

    /// <inheritdoc />
    public Task DebugAsync(string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogFromScope(LogLevel.Debug, message, null, persist);

    /// <inheritdoc />
    public Task InfoAsync(string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogFromScope(LogLevel.Information, message, null, persist);

    /// <inheritdoc />
    public Task WarnAsync(string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogFromScope(LogLevel.Warning, message, null, persist);

    /// <inheritdoc />
    public Task ErrorAsync(string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogFromScope(LogLevel.Error, message, null, persist);

    /// <inheritdoc />
    public Task ErrorAsync(string message, Exception exception, JobLogPersist persist = JobLogPersist.Default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return LogFromScope(LogLevel.Error, message, exception, persist);
    }

    /// <inheritdoc />
    public Task LogAsync(LogLevel level, string message, JobLogPersist persist = JobLogPersist.Default) =>
        LogFromScope(level, message, null, persist);

    /// <summary>
    /// 按当前 firing 写一条日志。不在任务执行期间时没有归属，静默跳过。
    /// </summary>
    /// <remarks>
    /// 归属来自 <see cref="JobLogScope"/>：它在 <c>Execute</c> 之前由作业工厂设好，
    /// 因此任务体调用的业务代码（同一调用链）都能取到，不需要传 context。
    /// 从 HTTP 请求、定时器回调这类任务体之外的地方调用时它是 <see langword="null"/>，
    /// 这时日志既进不了执行记录，也不该影响调用方，直接丢弃。
    /// </remarks>
    private Task LogFromScope(LogLevel level, string message, Exception? exception, JobLogPersist persist)
    {
        if (message is null)
        {
            return Task.CompletedTask;
        }

        var scope = JobLogScope.Current;

        if (scope is null)
        {
            return Task.CompletedTask;
        }

        var entry = new JobLogEntry(
            DateTimeOffset.UtcNow,
            scope.FireInstanceId,
            scope.JobName,
            scope.JobGroup,
            level,
            "Job",
            JobLogCapture.Truncate(exception is null ? message : Merge(message, exception)));

        recorder.Record(entry, persist, StoreByDefault);
        return Task.CompletedTask;
    }

    /// <summary>把摘要与异常消息拼起来：异常消息往往比调用方写的摘要更有诊断价值。</summary>
    private static string Merge(string message, Exception exception) =>
        string.IsNullOrEmpty(exception.Message)
            ? message
            : $"{message} | {exception.GetType().Name}: {exception.Message}";
}
