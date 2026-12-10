namespace QuartzBox;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// 执行历史的 JSON 约定。
/// </summary>
/// <remarks>
/// <para>
/// 外部存储（数据库列、消息队列、导出文件）需要把 <see cref="JobExecutionRecord"/> 序列化时，
/// 用这里的 <see cref="Options"/>，保证落库的形状与 Dashboard API 返回的一致，
/// 不必每个实现各自定一套命名与枚举写法。
/// </para>
/// <para>
/// 只用 .NET 自带的 <c>System.Text.Json</c>，不引入 Newtonsoft.Json；
/// 与 JobStore 用的序列化器是同一条技术栈。
/// </para>
/// </remarks>
public static class JobExecutionJson
{
    /// <summary>
    /// 共享的序列化配置：camelCase 属性名、枚举按 camelCase 字符串输出、null 值不写。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>字典键保持原样</b>：<see cref="JobExecutionRecord.JobDataMap"/> 里是用户数据，
    /// 不能因为命名策略把 <c>apiToken</c> 改成别的形状。
    /// </para>
    /// <para>
    /// 这是共享实例，<c>System.Text.Json</c> 在首次使用后即冻结，请不要再添加转换器；
    /// 需要自定义时自行 <c>new JsonSerializerOptions(JobExecutionJson.Options)</c>。
    /// </para>
    /// </remarks>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>把一条执行记录序列化成 JSON（UTF-8 文本形式）。</summary>
    /// <param name="record">执行记录。</param>
    /// <returns>JSON 文本。</returns>
    public static string Serialize(JobExecutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        return JsonSerializer.Serialize(record, Options);
    }

    /// <summary>从 JSON 还原一条执行记录。</summary>
    /// <param name="json">JSON 文本。</param>
    /// <returns>执行记录；内容为 <c>null</c> 时返回 <see langword="null"/>。</returns>
    /// <exception cref="JsonException">JSON 不合法或缺少必需字段。</exception>
    public static JobExecutionRecord? Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        return JsonSerializer.Deserialize<JobExecutionRecord>(json, Options);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
