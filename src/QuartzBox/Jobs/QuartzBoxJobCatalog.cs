namespace QuartzBox;

using System.Globalization;
using System.Reflection;

using Quartz;

/// <summary>一个可创建任务类型的元数据。</summary>
/// <param name="JobType">任务类型的完整名称（创建任务时用它定位类型）。</param>
/// <param name="Name">显示名。</param>
/// <param name="Group">默认分组。</param>
/// <param name="Description">说明。</param>
/// <param name="Parameters">参数 schema。</param>
public sealed record QuartzBoxJobDescriptor(
    string JobType,
    string Name,
    string Group,
    string? Description,
    IReadOnlyList<QuartzBoxJobParameterDescriptor> Parameters);

/// <summary>一个参数的元数据。</summary>
/// <param name="Key">JobDataMap 键。</param>
/// <param name="Type">类型。</param>
/// <param name="Required">是否必填。</param>
/// <param name="Secret">是否敏感。</param>
/// <param name="Description">说明。</param>
/// <param name="DefaultValue">默认值（文本形式）。</param>
public sealed record QuartzBoxJobParameterDescriptor(
    string Key,
    QuartzBoxParameterType Type,
    bool Required,
    bool Secret,
    string? Description,
    string? DefaultValue)
{
    /// <summary>类型的文本名，便于前端直接判断输入控件。</summary>
    public string TypeName => Type.ToString().ToLowerInvariant();
}

/// <summary>
/// 可创建任务类型的目录。
/// </summary>
/// <remarks>
/// <para>
/// 只登记显式注册或显式扫描到的类型：不做全盘反射，避免把不该暴露的任务列到界面上，
/// 也避免扫描失败影响启动。
/// </para>
/// <para>
/// 在 <c>AddQuartzBox</c> 的配置委托里通过 <see cref="QuartzBoxOptions.JobCatalog"/> 使用。
/// </para>
/// </remarks>
public sealed class QuartzBoxJobCatalog
{
    private readonly object gate = new();
    private readonly Dictionary<string, QuartzBoxJobDescriptor> descriptors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Type> types = new(StringComparer.Ordinal);

    /// <summary>当前已登记的条目，按显示名排序。</summary>
    public IReadOnlyList<QuartzBoxJobDescriptor> Descriptors
    {
        get
        {
            lock (gate)
            {
                return [.. descriptors.Values.OrderBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)];
            }
        }
    }

    /// <summary>是否已登记某个类型。</summary>
    /// <param name="jobType">任务类型。</param>
    public bool Contains(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        lock (gate)
        {
            return descriptors.ContainsKey(jobType.FullName ?? jobType.Name);
        }
    }

    /// <summary>登记一个任务类型。</summary>
    /// <typeparam name="TJob">实现 <see cref="IJob"/> 的类型。</typeparam>
    public QuartzBoxJobCatalog Register<TJob>() where TJob : IJob => Register(typeof(TJob));

    /// <summary>登记一个任务类型。</summary>
    /// <param name="jobType">任务类型。</param>
    /// <exception cref="ArgumentException">类型没有实现 <see cref="IJob"/>。</exception>
    public QuartzBoxJobCatalog Register(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        if (!typeof(IJob).IsAssignableFrom(jobType))
        {
            throw new ArgumentException($"Type '{jobType.FullName}' does not implement IJob.", nameof(jobType));
        }

        var descriptor = Describe(jobType);

        lock (gate)
        {
            descriptors[descriptor.JobType] = descriptor;
            types[descriptor.JobType] = jobType;
        }

        return this;
    }

    /// <summary>
    /// 按类型全名找回已登记的任务类型。创建任务时用它定位类型，
    /// 这样 Dashboard 只可能创建目录里的类型。
    /// </summary>
    /// <param name="jobTypeFullName">类型全名（<see cref="QuartzBoxJobDescriptor.JobType"/>）。</param>
    /// <param name="jobType">解析出的类型。</param>
    internal bool TryResolveType(string? jobTypeFullName, out Type jobType)
    {
        jobType = null!;

        if (string.IsNullOrWhiteSpace(jobTypeFullName))
        {
            return false;
        }

        lock (gate)
        {
            if (!types.TryGetValue(jobTypeFullName, out var resolved))
            {
                return false;
            }

            jobType = resolved;
            return true;
        }
    }

    /// <summary>
    /// 扫描指定程序集里带 <see cref="QuartzBoxJobAttribute"/> 的类型并全部登记。
    /// </summary>
    /// <param name="assembly">要扫描的程序集。</param>
    /// <returns>本次新登记的数量。</returns>
    /// <remarks>
    /// 只登记显式标注了特性的类型；扫描失败（例如有类型无法加载）时跳过失败的类型，不影响启动。
    /// </remarks>
    public int ScanAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        Type[] types;

        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            // 部分类型加载失败时，其余类型仍然可以登记。
            types = [.. exception.Types.Where(static type => type is not null).Select(static type => type!)];
        }

        var count = 0;

        foreach (var type in types)
        {
            if (type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition)
            {
                continue;
            }

            if (!typeof(IJob).IsAssignableFrom(type) || type.GetCustomAttribute<QuartzBoxJobAttribute>() is null)
            {
                continue;
            }

            Register(type);
            count++;
        }

        return count;
    }

    /// <summary>扫描包含指定类型的程序集。</summary>
    /// <typeparam name="T">该程序集里的任意类型。</typeparam>
    public int ScanAssemblyContaining<T>() => ScanAssembly(typeof(T).Assembly);

    /// <summary>把类型元数据转成目录条目。</summary>
    internal static QuartzBoxJobDescriptor Describe(Type jobType)
    {
        var attribute = jobType.GetCustomAttribute<QuartzBoxJobAttribute>();

        var parameters = jobType
            .GetCustomAttributes<QuartzBoxJobParameterAttribute>(inherit: false)
            .Select(static item => new QuartzBoxJobParameterDescriptor(
                item.Key,
                item.Type,
                item.Required,
                item.Secret,
                item.Description,
                item.DefaultValue))
            .ToArray();

        return new QuartzBoxJobDescriptor(
            jobType.FullName ?? jobType.Name,
            string.IsNullOrWhiteSpace(attribute?.Name) ? jobType.Name : attribute!.Name!,
            string.IsNullOrWhiteSpace(attribute?.Group) ? SchedulerConstants.DefaultGroup : attribute!.Group!,
            attribute?.Description,
            parameters);
    }

    /// <summary>
    /// 按 schema 把界面传来的文本值转换成 JobDataMap 里应有的类型。
    /// </summary>
    /// <param name="parameter">参数描述。</param>
    /// <param name="value">界面值（JSON 的字符串表示）。</param>
    /// <param name="converted">转换结果。</param>
    /// <param name="error">失败原因。</param>
    /// <returns>转换成功返回 <see langword="true"/>。</returns>
    internal static bool TryConvert(
        QuartzBoxJobParameterDescriptor parameter,
        string? value,
        out object? converted,
        out string? error)
    {
        converted = null;
        error = null;

        if (string.IsNullOrEmpty(value))
        {
            if (parameter.Required)
            {
                error = $"Parameter '{parameter.Key}' is required.";
                return false;
            }

            return true;
        }

        var text = value.Trim();

        switch (parameter.Type)
        {
            case QuartzBoxParameterType.String:
                converted = text;
                return true;

            case QuartzBoxParameterType.Int:
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                {
                    converted = intValue;
                    return true;
                }

                error = $"Parameter '{parameter.Key}' must be a 32-bit integer.";
                return false;

            case QuartzBoxParameterType.Long:
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
                {
                    converted = longValue;
                    return true;
                }

                error = $"Parameter '{parameter.Key}' must be a 64-bit integer.";
                return false;

            case QuartzBoxParameterType.Double:
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue))
                {
                    converted = doubleValue;
                    return true;
                }

                error = $"Parameter '{parameter.Key}' must be a number.";
                return false;

            case QuartzBoxParameterType.Bool:
                if (bool.TryParse(text, out var boolValue))
                {
                    converted = boolValue;
                    return true;
                }

                error = $"Parameter '{parameter.Key}' must be true or false.";
                return false;

            case QuartzBoxParameterType.DateTime:
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dateValue))
                {
                    // 统一按 UTC 存，避免不同节点读出来差几个小时。
                    converted = dateValue.ToUniversalTime();
                    return true;
                }

                error = $"Parameter '{parameter.Key}' must be an ISO 8601 date/time.";
                return false;

            default:
                error = $"Parameter '{parameter.Key}' has an unsupported type.";
                return false;
        }
    }
}
