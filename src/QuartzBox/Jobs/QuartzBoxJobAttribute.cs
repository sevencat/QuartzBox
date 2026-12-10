namespace QuartzBox;

/// <summary>任务参数的类型。用于在 Dashboard 上渲染合适的输入框并做类型转换。</summary>
public enum QuartzBoxParameterType
{
    /// <summary>字符串。</summary>
    String,

    /// <summary>32 位整数。</summary>
    Int,

    /// <summary>64 位整数。</summary>
    Long,

    /// <summary>双精度浮点数。</summary>
    Double,

    /// <summary>布尔值。</summary>
    Bool,

    /// <summary>时间点（ISO 8601，按 UTC 存储）。</summary>
    DateTime,
}

/// <summary>
/// 标注一个可在 Dashboard 上创建的任务类型。
/// </summary>
/// <remarks>
/// <para>
/// 只标注还不够：还需要通过 <see cref="QuartzBoxJobCatalog.Register{TJob}"/> 或
/// <see cref="QuartzBoxJobCatalog.ScanAssembly"/> 把类型登记进目录，
/// 这样 Dashboard 不会因为反射到不该暴露的类型而列出它。
/// </para>
/// <para>
/// 任务的入参仍然走 Quartz 的 <see cref="Quartz.JobDataMap"/>，
/// 本特性与 <see cref="QuartzBoxJobParameterAttribute"/> 只是给它加上「可展示的元数据」。
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class QuartzBoxJobAttribute : Attribute
{
    /// <summary>创建任务时使用的显示名；为空时用类型名。</summary>
    public string? Name { get; set; }

    /// <summary>默认分组；为空时用 <see cref="Quartz.SchedulerConstants.DefaultGroup"/>。</summary>
    public string? Group { get; set; }

    /// <summary>给使用者看的说明。</summary>
    public string? Description { get; set; }
}

/// <summary>
/// 声明任务需要的一个 JobDataMap 参数。可重复标注。
/// </summary>
/// <remarks>
/// 有了它，Dashboard 才能把「这个任务需要填什么」渲染成表单；
/// 没有标注参数的任务仍然可以创建，只是没有可填字段。
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class QuartzBoxJobParameterAttribute : Attribute
{
    /// <summary>声明一个参数。</summary>
    /// <param name="key">JobDataMap 里的键。</param>
    /// <param name="type">参数类型。</param>
    public QuartzBoxJobParameterAttribute(string key, QuartzBoxParameterType type = QuartzBoxParameterType.String)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        Key = key;
        Type = type;
    }

    /// <summary>JobDataMap 里的键。</summary>
    public string Key { get; }

    /// <summary>参数类型。</summary>
    public QuartzBoxParameterType Type { get; }

    /// <summary>是否必填。</summary>
    public bool Required { get; set; }

    /// <summary>是否敏感（界面上用密码框，且不回显原值）。</summary>
    public bool Secret { get; set; }

    /// <summary>给使用者看的说明。</summary>
    public string? Description { get; set; }

    /// <summary>默认值（按 <see cref="Type"/> 的文本形式）。</summary>
    public string? DefaultValue { get; set; }
}
