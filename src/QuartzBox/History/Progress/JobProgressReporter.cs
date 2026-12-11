namespace QuartzBox;

using Quartz;

/// <summary>
/// <see cref="IJobProgress"/> 的默认实现：把上报内容按 firing 写成一条快照。
/// </summary>
/// <remarks>
/// 与 <see cref="JobLogger"/> 一样显式接收 <see cref="IJobExecutionContext"/>，
/// 不依赖 <see cref="JobLogScope"/> 的 AsyncLocal——任务体本来就拿着 context，
/// 调用处一目了然，也不受执行上下文流动影响。
/// </remarks>
internal sealed class JobProgressReporter : IJobProgress
{
    /// <summary>说明文字的最大长度；超出的部分截断。</summary>
    internal const int MaxMessageLength = 512;

    private readonly IJobProgressStore store;

    public JobProgressReporter(IJobProgressStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        this.store = store;
    }

    /// <inheritdoc />
    public Task ReportAsync(IJobExecutionContext context, double percent, string? message = null)
    {
        if (context is null)
        {
            // 进度上报永不抛异常：没有上下文就静默跳过。
            return Task.CompletedTask;
        }

        try
        {
            var id = context.FireInstanceId;

            if (string.IsNullOrEmpty(id))
            {
                return Task.CompletedTask;
            }

            store.Write(new JobProgressSnapshot(
                id,
                Normalize(percent),
                Truncate(message),
                DateTimeOffset.UtcNow));
        }
        catch (Exception)
        {
            // 存储实现出问题不能影响任务本身。
        }

        return Task.CompletedTask;
    }

    /// <summary>夹紧到 <c>0..100</c>；NaN 按 0，正负无穷按 100 / 0。</summary>
    internal static double Normalize(double percent)
    {
        if (double.IsNaN(percent))
        {
            return 0;
        }

        return Math.Clamp(percent, 0, 100);
    }

    /// <summary>截断过长的说明文字。</summary>
    internal static string? Truncate(string? message)
    {
        if (string.IsNullOrEmpty(message) || message.Length <= MaxMessageLength)
        {
            return message;
        }

        return string.Concat(message.AsSpan(0, MaxMessageLength), "…");
    }
}
