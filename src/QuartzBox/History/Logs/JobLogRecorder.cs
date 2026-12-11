namespace QuartzBox;

/// <summary>
/// 决定一条日志要不要入库，然后分发给实时订阅端与写队列。
/// </summary>
/// <remarks>
/// <para>
/// 这是「全局策略 + 单条覆盖」的唯一判定点，规则集中在这里：
/// </para>
/// <list type="bullet">
///   <item><description><see cref="JobLogPersist.Store"/>：总是入库，显式意图优先于全局设置。</description></item>
///   <item><description><see cref="JobLogPersist.Transient"/>：总是不入库，只广播。</description></item>
///   <item>
///     <description>
///     <see cref="JobLogPersist.Default"/>：由来源决定。<see cref="IJobLogger"/> 的默认是入库；
///     <c>ILogger</c> 旁路看 <see cref="QuartzBoxOptions.LogPersistence"/> 是否为
///     <see cref="JobLogPersistence.All"/>。
///     </description>
///   </item>
/// </list>
/// <para>
/// <b>本类不能依赖 <c>ILogger</c></b>：它的上游是注册在 DI 里的 <c>ILoggerProvider</c>，
/// 注入 <c>ILogger</c> 会形成循环依赖（见 <see cref="JobLogWriter"/> 的说明）。
/// </para>
/// </remarks>
internal sealed class JobLogRecorder
{
    private readonly JobLogWriter? writer;
    private readonly IJobLogSink? sink;

    public JobLogRecorder(JobLogWriter? writer, IJobLogSink? sink)
    {
        this.writer = writer;
        this.sink = sink;
    }

    /// <summary>记录一条日志。绝不抛异常。</summary>
    /// <param name="entry">日志。</param>
    /// <param name="persist">是否入库。</param>
    /// <param name="storeByDefault">来源的默认行为是否入库。</param>
    public void Record(JobLogEntry entry, JobLogPersist persist, bool storeByDefault)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            // 实时优先：即使不入库，也要让订阅端看到。
            sink?.Write(entry);
        }
        catch (Exception)
        {
            // 实时订阅端出问题不能影响任务；这里没有 logger 可用，静默跳过。
        }

        if (!ShouldStore(persist, storeByDefault))
        {
            return;
        }

        try
        {
            writer?.TryWrite(entry);
        }
        catch (Exception)
        {
            // 同上：入队失败也不能把异常抛回任务体。
        }
    }

    /// <summary>判定是否入库。</summary>
    internal static bool ShouldStore(JobLogPersist persist, bool storeByDefault) => persist switch
    {
        JobLogPersist.Store => true,
        JobLogPersist.Transient => false,
        _ => storeByDefault,
    };
}
