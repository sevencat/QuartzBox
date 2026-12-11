namespace QuartzBox;

using Quartz;

/// <summary>
/// 在执行过程中上报进度，Dashboard 会在「运行中」列表和执行详情里画一条进度条。
/// </summary>
/// <remarks>
/// <para>
/// 用法（构造函数注入）：
/// </para>
/// <code>
/// public sealed class ImportJob : IJob
/// {
///     private readonly IJobProgress progress;
///
///     public ImportJob(IJobProgress progress) => this.progress = progress;
///
///     public async Task Execute(IJobExecutionContext context)
///     {
///         var total = 1000;
///
///         for (var i = 0; i &lt; total; i++)
///         {
///             await DoOneAsync(i);
///             await progress.ReportAsync(context, (i + 1) * 100.0 / total, $"已处理 {i + 1} / {total}");
///         }
///     }
/// }
/// </code>
/// <para>
/// 进度是<b>实时状态</b>，不是历史：每个 firing 只保留最新一条快照，任务结束即清理。
/// 执行结束后在历史里看不到进度条（有耗时、结果和日志可看）。
/// </para>
/// <para>
/// 与 <see cref="IJobLogger"/> 的分工：进度回答「现在做到哪了」，日志回答「发生了什么」。
/// 需要留下记录的内容写日志，需要让操作者看进度的内容用本接口。
/// </para>
/// <para>
/// 所有方法都不会抛异常：上报失败不能影响任务本身。
/// </para>
/// </remarks>
public interface IJobProgress
{
    /// <summary>
    /// 上报一次进度。覆盖同一个 firing 的上一次上报。
    /// </summary>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="percent">完成百分比，会被夹紧到 <c>0..100</c>；<see cref="double.NaN"/> 按 0 处理。</param>
    /// <param name="message">可选的说明文字，例如「已处理 450 / 1000」；过长会被截断。</param>
    Task ReportAsync(IJobExecutionContext context, double percent, string? message = null);
}
