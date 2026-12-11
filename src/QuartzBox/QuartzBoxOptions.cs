namespace QuartzBox;

using Quartz;

/// <summary>
/// QuartzBox 配置。<see cref="PathBase"/> 决定 Dashboard 与 API 挂载在宿主的哪个路径下，
/// <see cref="ConfigureQuartz"/> 用于补充或覆盖宿主自己的 Quartz 配置。
/// </summary>
/// <remarks>
/// 注册时即读取：<c>AddQuartzBox</c> 会立即执行传入的配置委托，之后修改本对象不会再影响已注册的服务。
/// </remarks>
public sealed class QuartzBoxOptions
{
    /// <summary>Dashboard 默认挂载路径。</summary>
    public const string DefaultPathBase = "/quartz";

    private string pathBase = DefaultPathBase;

    /// <summary>
    /// Dashboard 页面与 API 的挂载前缀，默认 <c>/quartz</c>。
    /// 页面在 <c>{PathBase}/</c>，API 在 <c>{PathBase}/api/*</c>。
    /// 必须是以 <c>/</c> 开头的绝对路径；根路径写作 <c>/</c>。
    /// </summary>
    public string PathBase
    {
        get => pathBase;
        set => pathBase = NormalizePathBase(value);
    }

    /// <summary>页面标题与导航栏显示的名称。</summary>
    public string Title { get; set; } = "QuartzBox";

    /// <summary>
    /// 远端访问令牌。<see langword="null"/> 时 Dashboard 只允许本机请求访问；
    /// 设置后，携带正确 token（<c>?token=</c>、请求头 <c>X-QuartzBox-Token</c> 或 cookie）的远端请求也能进入。
    /// </summary>
    public string? DashboardToken { get; set; }

    /// <summary>
    /// 只读模式：允许查看但不允许任何写操作，默认 <see langword="false"/>。
    /// 适合生产环境先观察、再逐步开放。
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// 挂到 Dashboard 与 API 上的 ASP.NET Core 授权策略名。设置后除
    /// <see cref="IQuartzBoxAuthorizer"/> 之外还要求通过该策略，适合接入宿主已有的认证体系。
    /// </summary>
    public string? AuthorizationPolicy { get; set; }

    /// <summary>
    /// 由 QuartzBox 注册 <c>QuartzHostedService</c>（默认 <see langword="true"/>）。
    /// 宿主已自行调用 <c>AddQuartzHostedService</c> 或自行管理调度器启动/停止时设为 <see langword="false"/>。
    /// 无论此值如何，重复注册都不会产生第二个托管服务。
    /// </summary>
    public bool RegisterHostedService { get; set; } = true;

    /// <summary>关停时是否等待正在执行的任务完成，默认 <see langword="true"/>。</summary>
    public bool WaitForJobsToComplete { get; set; } = true;

    /// <summary>调度器启动前延迟；仅在 <see cref="RegisterHostedService"/> 为 <see langword="true"/> 时生效。</summary>
    public TimeSpan? StartDelay { get; set; }

    /// <summary>
    /// 追加到宿主 Quartz 配置之后的委托，用于选择 JobStore、序列化器等；
    /// 在 <c>AddQuartzBox</c> 内部以 <c>AddQuartz</c> 的配置委托形式执行。
    /// </summary>
    public Action<IServiceCollectionQuartzConfigurator>? ConfigureQuartz { get; set; }

    /// <summary>
    /// 可在 Dashboard 上创建的任务类型目录。
    /// </summary>
    /// <remarks>
    /// 用法：<c>options.JobCatalog.Register&lt;MyJob&gt;()</c> 或
    /// <c>options.JobCatalog.ScanAssemblyContaining&lt;MyJob&gt;()</c>（只扫显式给定的程序集）。
    /// 目录为空时 Dashboard 不显示「新建任务」入口。
    /// </remarks>
    public QuartzBoxJobCatalog JobCatalog { get; } = new();

    /// <summary>是否采集执行历史，默认 <see langword="true"/>。关闭后不注册监听器与队列。</summary>
    public bool EnableExecutionHistory { get; set; } = true;

    /// <summary>
    /// 内存存储最多保留的执行记录条数，默认 10000。只对默认的
    /// <see cref="InMemoryJobExecutionStore"/> 生效；换成外部存储后由存储自行决定。
    /// </summary>
    public int HistoryCapacity { get; set; } = 10000;

    /// <summary>
    /// 执行历史的保留时长，默认 7 天。内存存储按此时间裁剪，实现了
    /// <see cref="IJobExecutionRetentionStore"/> 的外部存储由后台服务定期清理；
    /// 为 <see langword="null"/> 表示不按时间裁剪。
    /// </summary>
    public TimeSpan? HistoryRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>写队列容量，默认 1024。满了以后丢弃并计数，不会阻塞任务执行。</summary>
    public int HistoryBufferCapacity { get; set; } = 1024;

    /// <summary>写队列的批量落库间隔，默认 500 毫秒。</summary>
    public TimeSpan HistoryFlushInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>保留策略的清扫间隔，默认 10 分钟。</summary>
    public TimeSpan HistorySweepInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 是否在历史里保存 JobDataMap 快照，默认 <see langword="false"/>。
    /// 打开后敏感键（password / secret / token / key 等）仍会被掩码，超长值会被截断。
    /// </summary>
    public bool CaptureJobDataMap { get; set; }

    /// <summary>是否采集任务日志，默认 <see langword="true"/>。</summary>
    /// <remarks>
    /// 关闭后 <see cref="IJobLogger"/> 与 <c>ILogger</c> 旁路都不生效，
    /// 执行历史里也不会出现「日志」区块。
    /// </remarks>
    public bool EnableJobLogs { get; set; } = true;

    /// <summary>
    /// <c>ILogger</c> 旁路的入库策略，默认 <see cref="JobLogPersistence.None"/>。
    /// </summary>
    /// <remarks>
    /// 只影响旁路。<see cref="IJobLogger"/> 是显式调用，默认就入库——
    /// 用户主动写的那行日志总该看得到。
    /// </remarks>
    public JobLogPersistence LogPersistence { get; set; } = JobLogPersistence.None;

    /// <summary>每次执行保留的日志条数上限，默认 200。只对默认的内存存储生效。</summary>
    public int LogCapacityPerFiring { get; set; } = 200;

    /// <summary>最多保留多少次执行的日志，默认 500。超出时淘汰最久未写入的。</summary>
    public int LogFiringCapacity { get; set; } = 500;

    /// <summary>
    /// 日志的保留时长，默认 7 天。内存存储按此裁剪，实现了
    /// <see cref="IJobLogRetentionStore"/> 的外部存储由后台服务定期清理；
    /// 为 <see langword="null"/> 表示不按时间裁剪。
    /// </summary>
    public TimeSpan? LogRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>日志写队列容量，默认 4096。满了丢弃最旧的并计数，不会阻塞任务。</summary>
    public int LogBufferCapacity { get; set; } = 4096;

    /// <summary>日志写队列的批量落库间隔，默认 500 毫秒。</summary>
    public TimeSpan LogFlushInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>是否采集任务进度上报，默认 <see langword="true"/>。</summary>
    /// <remarks>
    /// 关闭后 <see cref="IJobProgress"/> 不注册，Dashboard 的「运行中」与执行详情里不会出现进度条；
    /// 其余功能（执行历史、日志）不受影响。
    /// </remarks>
    public bool EnableJobProgress { get; set; } = true;

    /// <summary>
    /// 同时跟踪进度的 firing 上限，默认 1000，超出时淘汰最久未更新的。
    /// </summary>
    /// <remarks>
    /// 正常情况下只有运行中的任务占用条目，执行结束即清理；此上限是兜底，
    /// 防止异常的收尾路径让字典无限增长。
    /// </remarks>
    public int ProgressCapacity { get; set; } = 1000;

    private static string NormalizePathBase(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("PathBase 不能为空；默认值是 " + DefaultPathBase + "。", nameof(value));
        }

        var trimmed = value.Trim();

        if (trimmed[0] != '/')
        {
            throw new ArgumentException($"PathBase 必须以 '/' 开头，实际是 '{value}'。", nameof(value));
        }

        if (trimmed.IndexOfAny(['?', '#']) >= 0)
        {
            throw new ArgumentException($"PathBase 只接受路径部分，不能包含查询串或片段：'{value}'。", nameof(value));
        }

        // 路由前缀不带尾部斜杠：拼接时统一在前面补 "/"，避免出现 "//"。
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : "/";
    }
}
