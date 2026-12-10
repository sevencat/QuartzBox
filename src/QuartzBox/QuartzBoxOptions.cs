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
