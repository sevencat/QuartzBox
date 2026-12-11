namespace QuartzBox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Quartz;
using Quartz.Simpl;
using Quartz.Spi;

/// <summary>
/// 把作业包一层，在 <c>Execute</c> 前后维护 <see cref="JobLogScope"/>。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要在工厂里包，而不是在 <c>IJobListener.JobToBeExecuted</c> 里设置 AsyncLocal：
/// Quartz 用 <c>await NotifyJobListenersToBeExecuted(...)</c> 通知监听器，
/// 监听器内部设置的 AsyncLocal 属于<b>它自己的</b>执行上下文；
/// 监听器返回后，调用方在 await 之前捕获的上下文里继续，看不到那个值，
/// 于是任务体里读到的永远是 null。
/// </para>
/// <para>
/// 包住 <c>Execute</c> 则是向下传递，方向正确：外层设置的值对内部调用可见。
/// </para>
/// <para>
/// 这层壳同时负责在任务结束时清掉该 firing 的进度快照（<see cref="IJobProgressStore"/>）：
/// 进度只对运行中的执行有意义，留着就是泄漏。
/// </para>
/// </remarks>
internal sealed class JobLoggingJobFactory : MicrosoftDependencyInjectionJobFactory
{
    private readonly IJobProgressStore? progressStore;

    public JobLoggingJobFactory(
        IServiceProvider serviceProvider,
        IOptions<QuartzOptions> options,
        IJobProgressStore? progressStore = null)
        : base(serviceProvider, options)
    {
        this.progressStore = progressStore;
    }

    /// <inheritdoc />
    protected override IJob InstantiateJob(TriggerFiredBundle bundle, IScheduler scheduler) =>
        new ScopedJob(base.InstantiateJob(bundle, scheduler), progressStore);

    /// <summary>作业的外壳：进入时设置归属，退出时清理。</summary>
    private sealed class ScopedJob : IJob, IJobWrapper, IAsyncDisposable
    {
        private readonly IJob inner;
        private readonly IJobProgressStore? progressStore;

        public ScopedJob(IJob inner, IJobProgressStore? progressStore)
        {
            this.inner = inner;
            this.progressStore = progressStore;
        }

        /// <summary>
        /// 暴露最内层的真实作业：<c>IJobExecutionContext.JobInstance</c>、作业属性注入、
        /// 释放逻辑都依赖它，不能让用户看到这层壳。
        /// </summary>
        public IJob Target => (inner as IJobWrapper)?.Target ?? inner;

        public async Task Execute(IJobExecutionContext context)
        {
            JobLogScope.Scope? scope = null;

            try
            {
                scope = JobLogScope.Enter(
                    context.FireInstanceId,
                    context.JobDetail.Key.Name,
                    context.JobDetail.Key.Group);
            }
            catch (Exception)
            {
                // 归属信息取不到也照常执行任务；只是这层日志没有 firing 归属。
            }

            try
            {
                await inner.Execute(context).ConfigureAwait(false);
            }
            finally
            {
                if (scope is not null)
                {
                    JobLogScope.Exit(scope);
                }

                RemoveProgress(context);
            }
        }

        /// <summary>任务结束，删掉这次执行的进度快照。</summary>
        private void RemoveProgress(IJobExecutionContext context)
        {
            if (progressStore is null)
            {
                return;
            }

            try
            {
                progressStore.Remove(context.FireInstanceId);
            }
            catch (Exception)
            {
                // 清理失败不影响任务结果；容量上限会兜底。
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (inner is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (inner is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
