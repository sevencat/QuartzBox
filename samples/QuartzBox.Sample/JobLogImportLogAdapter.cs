namespace QuartzBox.Sample;

using QuartzBox;
using QuartzBox.Sample.Business;

/// <summary>
/// 把业务层的 <see cref="IImportLog"/> 接到 QuartzBox 的 <see cref="IJobLogger"/> 上。
/// </summary>
/// <remarks>
/// <para>
/// 这是全项目**唯一**需要同时认识「业务接口」和「QuartzBox」的地方，通常就放在宿主工程里。
/// 它不持有 <c>IJobExecutionContext</c>：<see cref="IJobLogger"/> 的无 context 重载会按
/// 当前正在执行的 firing 自动归属，所以本类可以注册成单例，任何业务代码都能直接注入。
/// </para>
/// <para>
/// <see cref="IJobLogger"/> 的实现是同步入队的（返回已完成的 <see cref="Task"/>），
/// 因此这里用 <c>_ =</c> 丢弃返回值是安全的，不会丢日志，也不会阻塞调用方。
/// </para>
/// </remarks>
internal sealed class JobLogImportLogAdapter : IImportLog
{
    private readonly IJobLogger logger;

    public JobLogImportLogAdapter(IJobLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        this.logger = logger;
    }

    public void Info(string message) => _ = logger.InfoAsync(message);

    public void Warn(string message) => _ = logger.WarnAsync(message);

    public void Error(string message, Exception exception) => _ = logger.ErrorAsync(message, exception);
}
