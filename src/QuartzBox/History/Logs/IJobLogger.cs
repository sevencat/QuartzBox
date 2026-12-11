namespace QuartzBox;

using Microsoft.Extensions.Logging;

using Quartz;

/// <summary>
/// 在任务体里记录业务信息的入口。写进来的内容会出现在 Dashboard 的
/// 「执行历史 → 详情 → 日志」里。
/// </summary>
/// <remarks>
/// <para>
/// 与 <c>ILogger</c> 的区别：<c>ILogger</c> 只进宿主自己的日志管道（控制台/文件/Seq），
/// 不会出现在 Dashboard；本接口的输出会按 firing 归集，跟着执行记录一起展示。
/// </para>
/// <para>
/// 用法（构造函数注入）：
/// </para>
/// <code>
/// public sealed class MyJob : IJob
/// {
///     private readonly IJobLogger log;
///
///     public MyJob(IJobLogger log) => this.log = log;
///
///     public async Task Execute(IJobExecutionContext context)
///     {
///         await log.InfoAsync(context, "开始处理 120 行");
///         // 高频打点不想入库时用 Transient，只在实时视图里出现
///         await log.InfoAsync(context, "progress 50%", JobLogPersist.Transient);
///     }
/// }
/// </code>
/// <para>
/// 所有方法都不会抛异常：日志写失败不能影响任务本身。
/// </para>
/// </remarks>
public interface IJobLogger
{
    /// <summary>记录一条 Debug。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task DebugAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Information。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task InfoAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Warning。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task WarnAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Error。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task ErrorAsync(IJobExecutionContext context, string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Error，并带上异常（消息与堆栈会一并记录）。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="message">消息。</param>
    /// <param name="exception">异常。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task ErrorAsync(
        IJobExecutionContext context,
        string message,
        Exception exception,
        JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条任意级别的日志。</summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="level">级别。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task LogAsync(
        IJobExecutionContext context,
        LogLevel level,
        string message,
        JobLogPersist persist = JobLogPersist.Default);

    /*
     * 下面这组重载不接收 context：归属信息由「当前正在执行哪一次 firing」自动推断
     * （任务体的 Execute 一开始就已经设好，见 JobLoggingJobFactory）。
     *
     * 存在的意义是**让业务层不必接触 Quartz**。业务程序集通常不引用 QuartzBox，
     * 也就不可能拿到 IJobExecutionContext；它自己定义一个 IImportLog 之类的接口，
     * 宿主侧写一个很薄的适配器转调这里即可：
     *
     *     internal sealed class ImportLogAdapter(IJobLogger log) : IImportLog
     *     {
     *         public void Info(string m) => _ = log.InfoAsync(m);
     *         public void Warn(string m) => _ = log.WarnAsync(m);
     *     }
     *
     * 适配器可以是单例（不持有 context），业务层只依赖自己的接口。
     *
     * 不在任务执行期间调用时（例如从 Controller 里调），没有 firing 可归属，
     * 这些方法会静默跳过——日志写不进任何执行记录，但也不会抛异常。
     */

    /// <summary>记录一条 Debug，归属当前正在执行的任务。</summary>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task DebugAsync(string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Information，归属当前正在执行的任务。</summary>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task InfoAsync(string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Warning，归属当前正在执行的任务。</summary>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task WarnAsync(string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Error，归属当前正在执行的任务。</summary>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task ErrorAsync(string message, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条 Error 并带上异常，归属当前正在执行的任务。</summary>
    /// <param name="message">消息。</param>
    /// <param name="exception">异常。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task ErrorAsync(string message, Exception exception, JobLogPersist persist = JobLogPersist.Default);

    /// <summary>记录一条任意级别的日志，归属当前正在执行的任务。</summary>
    /// <param name="level">级别。</param>
    /// <param name="message">消息。</param>
    /// <param name="persist">是否入库；默认 <see cref="JobLogPersist.Default"/>（入库）。</param>
    Task LogAsync(LogLevel level, string message, JobLogPersist persist = JobLogPersist.Default);
}
