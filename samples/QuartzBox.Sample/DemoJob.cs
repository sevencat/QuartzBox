using Quartz;
using QuartzBox;

namespace QuartzBox.Sample;

/// <summary>
/// 示例任务：每 10 秒打一条日志，方便在 Dashboard 里看到执行历史。
/// 同时登记进任务目录，于是 Dashboard 可以按这个类型新建任务。
/// </summary>
[QuartzBoxJob(Name = "示例任务", Group = "sample", Description = "按调度输出一条日志，用于验证控制台功能")]
[QuartzBoxJobParameter("message", QuartzBoxParameterType.String, Description = "自定义日志内容")]
[QuartzBoxJobParameter("repeat", QuartzBoxParameterType.Int, DefaultValue = "1", Description = "每次执行重复输出的次数")]
public sealed class DemoJob : IJob
{
    private readonly ILogger<DemoJob> logger;

    public DemoJob(ILogger<DemoJob> logger) => this.logger = logger;

    public Task Execute(IJobExecutionContext context)
    {
        var data = context.MergedJobDataMap;
        var message = data.ContainsKey("message") ? data.GetString("message") : "DemoJob fired";
        var repeat = data.ContainsKey("repeat") ? Math.Clamp(data.GetInt("repeat"), 1, 10) : 1;

        for (var i = 0; i < repeat; i++)
        {
            logger.LogInformation("{Message} at {FireTime}", message, context.FireTimeUtc);
        }

        return Task.CompletedTask;
    }
}
