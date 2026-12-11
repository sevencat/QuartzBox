namespace QuartzBox;

using Microsoft.Extensions.Logging;

using Quartz;

/// <summary>
/// 采集执行历史：任务开始写 Running，结束写终态，被否决写 Vetoed，触发器 misfire 写 Misfired。
/// </summary>
/// <remarks>
/// 同时实现 <see cref="IJobListener"/> 与 <see cref="ITriggerListener"/>，由同一个单例注册两处。
/// 所有回调都吞掉异常：历史采集失败绝不能让任务本身失败。
/// </remarks>
internal sealed class QuartzBoxExecutionListener : IJobListener, ITriggerListener
{
    private readonly JobExecutionWriter writer;
    private readonly ILogger<QuartzBoxExecutionListener> logger;
    private readonly bool captureJobDataMap;
    private string? schedulerName;

    public QuartzBoxExecutionListener(
        JobExecutionWriter writer,
        QuartzBoxOptions options,
        ILogger<QuartzBoxExecutionListener> logger)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        this.writer = writer;
        this.logger = logger;
        captureJobDataMap = options.CaptureJobDataMap;
    }

    /// <summary>监听器名称；在 Quartz 的 ListenerManager 中必须唯一。</summary>
    public string Name => "QuartzBox";

    public Task JobToBeExecuted(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        Capture(static (listener, ctx) => JobExecutionCapture.CreateRunning(ctx, listener.SchedulerNameOf(ctx), listener.captureJobDataMap), context);
        return Task.CompletedTask;
    }

    public Task JobExecutionVetoed(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        Capture(static (listener, ctx) => JobExecutionCapture.CreateVetoed(ctx.Trigger, ctx, listener.SchedulerNameOf(ctx)), context);
        return Task.CompletedTask;
    }

    public Task JobWasExecuted(
        IJobExecutionContext context,
        JobExecutionException? jobException,
        CancellationToken cancellationToken = default)
    {
        Capture(
            (listener, ctx) => JobExecutionCapture.CreateFinished(ctx, jobException, listener.SchedulerNameOf(ctx), listener.captureJobDataMap),
            context);

        return Task.CompletedTask;
    }

    public Task TriggerFired(ITrigger trigger, IJobExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<bool> VetoJobExecution(ITrigger trigger, IJobExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task TriggerMisfired(ITrigger trigger, CancellationToken cancellationToken = default)
    {
        try
        {
            writer.TryWrite(JobExecutionCapture.CreateMisfired(trigger, schedulerName));
        }
        catch (Exception exception)
        {
            LogFailure(exception);
        }

        return Task.CompletedTask;
    }

    public Task TriggerComplete(
        ITrigger trigger,
        IJobExecutionContext context,
        SchedulerInstruction triggerInstructionCode,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    private void Capture(Func<QuartzBoxExecutionListener, IJobExecutionContext, JobExecutionRecord> factory, IJobExecutionContext context)
    {
        try
        {
            writer.TryWrite(factory(this, context));
        }
        catch (Exception exception)
        {
            LogFailure(exception);
        }
    }

    /// <summary>调度器名只在第一次需要时读一次；读不到就不记。</summary>
    private string? SchedulerNameOf(IJobExecutionContext context)
    {
        if (schedulerName is not null)
        {
            return schedulerName;
        }

        try
        {
            schedulerName = context.Scheduler.SchedulerName;
        }
        catch (Exception)
        {
            // 某些上下文实现不支持读取 scheduler；名称为空即可。
        }

        return schedulerName;
    }

    private void LogFailure(Exception exception)
    {
        // 每个 fire 都可能失败，用 Debug 避免刷屏；真正需要排查时可打开该分类的调试日志。
        logger.LogDebug(exception, "Failed to capture execution history entry.");
    }
}
