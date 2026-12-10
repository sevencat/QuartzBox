using Quartz;

namespace QuartzBox.Sample;

/// <summary>示例任务：每 10 秒打一条日志，方便在 Dashboard 里看到执行历史。</summary>
public sealed class DemoJob : IJob
{
    private readonly ILogger<DemoJob> logger;

    public DemoJob(ILogger<DemoJob> logger) => this.logger = logger;

    public Task Execute(IJobExecutionContext context)
    {
        logger.LogInformation("DemoJob fired at {FireTime}", context.FireTimeUtc);
        return Task.CompletedTask;
    }
}
