using Quartz;
using QuartzBox;

namespace QuartzBox.Sample;

/// <summary>
/// 示例任务：每次执行写几条业务日志并上报进度，方便在 Dashboard 里看到
/// 「运行中 → 进度条」与「执行历史 → 详情 → 日志」。
/// 同时登记进任务目录，于是 Dashboard 可以按这个类型新建任务。
/// </summary>
/// <remarks>
/// 三个入口的差别：
/// <list type="bullet">
/// <item><see cref="IJobLogger"/> 写的内容会归到这次 firing，出现在 Dashboard 里；</item>
/// <item><see cref="IJobProgress"/> 只保留最新进度，任务结束即清理；</item>
/// <item><see cref="ILogger{TCategoryName}"/> 只走宿主自己的日志管道（控制台/文件/Seq），
/// 是否也进 Dashboard 由 <see cref="QuartzBoxOptions.LogPersistence"/> 决定。</item>
/// </list>
/// </remarks>
[QuartzBoxJob(Name = "示例任务", Group = "sample", Description = "按调度输出几条日志并上报进度，用于验证控制台功能")]
[QuartzBoxJobParameter("message", QuartzBoxParameterType.String, Description = "自定义日志内容")]
[QuartzBoxJobParameter("repeat", QuartzBoxParameterType.Int, DefaultValue = "4", Description = "每次执行重复输出的次数")]
public sealed class DemoJob : IJob
{
    /// <summary>每步之间的停顿。真实任务不需要人为延迟，这里是为了让进度条看得清。</summary>
    private static readonly TimeSpan StepDelay = TimeSpan.FromMilliseconds(600);

    private readonly IJobProgress progress;
    private readonly IJobLogger jobLog;
    private readonly ILogger<DemoJob> logger;

    public DemoJob(IJobProgress progress, IJobLogger jobLog, ILogger<DemoJob> logger)
    {
        this.progress = progress;
        this.jobLog = jobLog;
        this.logger = logger;
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var data = context.MergedJobDataMap;
        var message = data.ContainsKey("message") ? data.GetString("message") : "DemoJob fired";
        var repeat = data.ContainsKey("repeat") ? Math.Clamp(data.GetInt("repeat"), 1, 10) : 1;

        await jobLog.InfoAsync(context, $"开始执行，重复 {repeat} 次，触发时间 {context.FireTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        await progress.ReportAsync(context, 0, $"0 / {repeat}");

        for (var i = 0; i < repeat; i++)
        {
            logger.LogInformation("{Message} at {FireTime}", message, context.FireTimeUtc);
            await jobLog.InfoAsync(context, $"[{i + 1}/{repeat}] {message}");

            // 高频打点只用于实时视图，不写进历史表。
            await jobLog.DebugAsync(context, $"进度 {((i + 1) * 100) / repeat}%", JobLogPersist.Transient);

            // 这一行才是 Dashboard 进度条的数据来源。
            await progress.ReportAsync(context, (i + 1) * 100.0 / repeat, $"{i + 1} / {repeat}");

            await Task.Delay(StepDelay, context.CancellationToken);
        }

        await jobLog.WarnAsync(context, "这是一条演示用的警告日志");
        await jobLog.InfoAsync(context, "执行完成");
    }
}
