using Quartz;

namespace QuartzBox.Sample.Worker;

/// <summary>示例任务：每分钟执行一次。</summary>
public sealed class HeartbeatJob : IJob
{
    private readonly ILogger<HeartbeatJob> logger;

    public HeartbeatJob(ILogger<HeartbeatJob> logger) => this.logger = logger;

    public Task Execute(IJobExecutionContext context)
    {
        logger.LogInformation("Heartbeat at {FireTime}", context.FireTimeUtc);
        return Task.CompletedTask;
    }
}
