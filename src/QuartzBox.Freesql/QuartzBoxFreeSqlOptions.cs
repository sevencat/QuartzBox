namespace QuartzBox.Freesql;

/// <summary>
/// FreeSql 存储的配置。
/// </summary>
/// <remarks>
/// 表名固定为 <c>quartz_box_execution</c>，不提供配置项：
/// FreeSql 的实体映射按类型注册在 <c>IFreeSql</c> 上，运行时改表名会与
/// <c>[Table]</c> 特性的优先级互相覆盖，是容易出错而不是有用的开关。
/// </remarks>
public sealed class QuartzBoxFreeSqlOptions
{
    /// <summary>
    /// 是否在启动时用 CodeFirst 建表/补列，默认 <see langword="true"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 含索引：三个索引由 <see cref="JobExecutionEntity"/> 上的 <c>[Index]</c> 声明，
    /// 随 <c>SyncStructure</c> 一起创建，因此关掉本选项也就不会建索引。
    /// </para>
    /// <para>
    /// 关掉后需要自己执行建表 SQL（见 README）。生产环境如果你更愿意用 DBA 流程管表结构，
    /// 就设成 <see langword="false"/>。
    /// </para>
    /// </remarks>
    public bool SyncStructure { get; set; } = true;
}
