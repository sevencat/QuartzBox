namespace QuartzBox;

/// <summary>
/// 一条日志是否要进存储。
/// </summary>
public enum JobLogPersist
{
    /// <summary>
    /// 跟随来源的默认行为：<see cref="IJobLogger"/> 写默认入库，
    /// <c>ILogger</c> 旁路由 <see cref="QuartzBoxOptions.LogPersistence"/> 决定。
    /// </summary>
    Default = 0,

    /// <summary>强制入库，忽略全局设置。</summary>
    Store = 1,

    /// <summary>只做实时广播，不入库。适合高频的进度打点。</summary>
    Transient = 2,
}

/// <summary>
/// 全局策略：<c>ILogger</c> 旁路是否入库。
/// </summary>
/// <remarks>
/// 只影响旁路。<see cref="IJobLogger"/> 是显式调用，默认就入库——
/// 用户主动写的那行日志，总该能在界面上看到。
/// </remarks>
public enum JobLogPersistence
{
    /// <summary>
    /// 默认：任务里的 <c>ILogger</c> 输出不落库（只用于实时查看）。
    /// </summary>
    /// <remarks>
    /// 为什么默认关：一个任务可能每执行一次打几十行日志，全量落库会把历史表撑大，
    /// 而且大部分是框架/依赖库的噪音。需要时用 <see cref="All"/> 打开，
    /// 或在代码里用 <see cref="IJobLogger"/> 显式记录关键信息。
    /// </remarks>
    None = 0,

    /// <summary>任务里的 <c>ILogger</c> 输出也全部落库（显式标 <see cref="JobLogPersist.Transient"/> 的除外）。</summary>
    All = 1,
}
