namespace QuartzBox.Sample;

using Quartz;

using QuartzBox;
using QuartzBox.Sample.Business;

/// <summary>
/// 把一个纯业务处理器包装成 Quartz 任务。
/// </summary>
/// <remarks>
/// <para>
/// 这个类是「宿主侧的胶水」：它认识 Quartz 与 QuartzBox，也认识业务层的
/// <see cref="ImportHandler"/> 和 <see cref="IImportLog"/>；而业务层反过来只认识自己的接口。
/// </para>
/// <para>
/// 任务体本身几乎没有逻辑——取参数、把进度回调接到 <see cref="IJobProgress"/>、
/// 把异常记下来再抛出，剩下的都在 <see cref="ImportHandler"/> 里。
/// </para>
/// </remarks>
[QuartzBoxJob(Name = "导入任务", Group = "sample", Description = "演示业务层不引用 QuartzBox：业务逻辑只看得到自己的 IImportLog")]
[QuartzBoxJobParameter("rows", QuartzBoxParameterType.Int, DefaultValue = "4", Description = "要导入的行数")]
public sealed class ImportJob : IJob
{
    private readonly ImportHandler handler;
    private readonly IImportLog log;
    private readonly IJobProgress progress;

    public ImportJob(ImportHandler handler, IImportLog log, IJobProgress progress)
    {
        this.handler = handler;
        this.log = log;
        this.progress = progress;
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var data = context.MergedJobDataMap;
        var rows = data.ContainsKey("rows") ? Math.Clamp(data.GetInt("rows"), 1, 100) : 4;

        try
        {
            await handler.RunAsync(
                rows,
                log,
                // 业务层只回调一个百分比和一句说明；写进进度条是宿主的事。
                (percent, text) => _ = progress.ReportAsync(context, percent, text),
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 被中断是正常路径，不算失败。
            log.Warn("导入被取消");
            throw;
        }
        catch (Exception exception)
        {
            // 异常在这里进 Dashboard；业务层只负责抛，不负责记。
            log.Error("导入失败", exception);
            throw;
        }
    }
}
