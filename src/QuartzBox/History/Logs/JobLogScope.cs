namespace QuartzBox;

using System.Threading;

/// <summary>
/// 当前线程（逻辑调用链）正在执行哪一次 firing。
/// </summary>
/// <remarks>
/// <para>
/// 用 <see cref="AsyncLocal{T}"/> 而不是 <c>ThreadStatic</c>：Quartz 会在线程池线程上执行任务，
/// 且 <c>async</c> 方法可能在等待后切到另一条线程。AsyncLocal 会随执行上下文流动，
/// 因此任务体、它 await 的异步方法、以及并行执行的另一个任务之间都互不干扰。
/// </para>
/// <para>
/// 生命周期由 <see cref="JobLoggingJobFactory"/> 维护：它在作业外面包一层，
/// 在 <c>Execute</c> 之前 <see cref="Enter"/>、之后 <see cref="Exit"/>。
/// 不能放在 <c>IJobListener.JobToBeExecuted</c> 里——Quartz 用
/// <c>await NotifyJobListenersToBeExecuted(...)</c> 通知监听器，监听器里设置的值属于
/// 它自己的执行上下文，任务体读不到。
/// </para>
/// <para>
/// <b>已知限制</b>：如果任务体用 <c>Task.Run</c> 起了不 await 的后台线程，
/// 那条链路上的日志拿不到 firing 归属（会被标记为无归属并丢弃），
/// 因为它的执行上下文是从创建处复制的，而创建处可能已经结束。
/// 需要这类并发时，把 firing 归属显式传给子任务更容易排查。
/// </para>
/// </remarks>
internal static class JobLogScope
{
    private static readonly AsyncLocal<Scope?> CurrentScope = new();

    /// <summary>当前 firing 的归属信息；不在任务体内时为 <see langword="null"/>。</summary>
    internal static Scope? Current => CurrentScope.Value;

    /// <summary>进入一次执行。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    /// <param name="jobName">任务名。</param>
    /// <param name="jobGroup">任务分组。</param>
    /// <returns>结束后应当传给 <see cref="Exit"/> 的令牌。</returns>
    internal static Scope Enter(string fireInstanceId, string jobName, string jobGroup)
    {
        var scope = new Scope(fireInstanceId, jobName, jobGroup);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>离开一次执行；只有当前作用域仍是这个实例时才清理，避免清掉别人的。</summary>
    /// <param name="scope">进入时得到的令牌。</param>
    internal static void Exit(Scope scope)
    {
        if (ReferenceEquals(CurrentScope.Value, scope))
        {
            CurrentScope.Value = null;
        }
    }

    /// <summary>一次执行的归属信息。</summary>
    /// <param name="FireInstanceId">执行的 FireInstanceId。</param>
    /// <param name="JobName">任务名。</param>
    /// <param name="JobGroup">任务分组。</param>
    internal sealed record Scope(string FireInstanceId, string JobName, string JobGroup);
}
