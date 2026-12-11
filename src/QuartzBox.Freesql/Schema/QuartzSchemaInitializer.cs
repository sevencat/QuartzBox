namespace QuartzBox.Freesql.Schema;

using FreeSql;

/// <summary>
/// 用 FreeSql CodeFirst 初始化 Quartz 的 <c>QRTZ_*</c> 表。
/// </summary>
/// <remarks>
/// <para>
/// Quartz.NET 自己不建表，官方只提供 SQL 脚本。这里把 11 张表建成 FreeSql 实体
/// （见同目录下的 <c>QrtzJobDetail</c> 等类型），由 <c>CodeFirst.SyncStructure</c> 建表，
/// 宿主不用再手工跑脚本。
/// </para>
/// <para>
/// <b>只建不删</b>：检测到 <c>QRTZ_JOB_DETAILS</c> 已存在就完全不动；不存在才建表。
/// <b>不会</b>删表、清数据或改动已有表结构，因此在生产库上调用是安全的。
/// </para>
/// <para>
/// <b>SQLite 的额外处理</b>：官方脚本用 <c>CREATE TRIGGER</c> 实现
/// <c>QRTZ_SIMPLE_TRIGGERS</c> / <c>SIMPROP</c> / <c>CRON</c> / <c>BLOB</c> 四张子表的级联删除
/// （其他库用外键 <c>ON DELETE CASCADE</c>，CodeFirst 表达不了触发器）。少这几个触发器时，
/// 删除触发器会留下孤儿行，同名触发器重建可能撞主键。因此对 SQLite 额外补建触发器
/// （用 <c>IF NOT EXISTS</c>，重复调用无害）。
/// </para>
/// <para>
/// <b>适用范围</b>：表结构按 Quartz 3.22.9 的官方脚本建模。SQLite 已做端到端验证
/// （AdoJobStore 真实启动、写入、读取并执行任务）。其他 provider 未逐一验证——
/// 如果你的库对布尔/二进制类型的映射与预期不同，建表后请先跑一次真实调度确认。
/// </para>
/// </remarks>
public static class QuartzSchemaInitializer
{
    /// <summary>探测表是否存在时使用的表（Quartz 的核心表）。</summary>
    private const string ProbeTable = "QRTZ_JOB_DETAILS";

    /// <summary>Quartz 的 11 张表对应的实体类型。</summary>
    private static readonly Type[] SchemaTypes =
    [
        typeof(QrtzJobDetail),
        typeof(QrtzTrigger),
        typeof(QrtzSimpleTrigger),
        typeof(QrtzSimpropTrigger),
        typeof(QrtzCronTrigger),
        typeof(QrtzBlobTrigger),
        typeof(QrtzCalendar),
        typeof(QrtzPausedTriggerGroup),
        typeof(QrtzFiredTrigger),
        typeof(QrtzSchedulerState),
        typeof(QrtzLock),
    ];

    /// <summary>
    /// 确保 Quartz 的调度表存在：已存在则什么都不做，不存在才建。
    /// </summary>
    /// <param name="fsql">FreeSql 实例。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次是否真的建了表。</returns>
    public static async Task<bool> EnsureAsync(IFreeSql fsql, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fsql);

        if (await TableExistsAsync(fsql, ProbeTable, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // 逐个类型强制同步：FreeSql 默认会走「结构已同步」的缓存，
        // 同一进程内先探测过这些类型时可能被判成「已存在」而跳过建表。
        // isForceSync: true 让它无视缓存，真的执行 DDL。
        foreach (var type in SchemaTypes)
        {
            fsql.CodeFirst.SyncStructure(type, tableName: null, isForceSync: true);
        }

        if (fsql.Ado.DataType == DataType.Sqlite)
        {
            await CreateSqliteCascadeTriggersAsync(fsql, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>同步版本，便于在注册期直接调用。</summary>
    /// <param name="fsql">FreeSql 实例。</param>
    public static bool Ensure(IFreeSql fsql) => EnsureAsync(fsql).GetAwaiter().GetResult();

    /// <summary>某个表是否存在。</summary>
    /// <param name="fsql">FreeSql 实例。</param>
    /// <param name="tableName">表名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task<bool> TableExistsAsync(
        IFreeSql fsql,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fsql);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        // 用各库通用的 COUNT 查询探测，而不是依赖 DbFirst 的元数据 API：
        // 后者在不同 provider 上的表名大小写/模式（schema）处理不一致。
        try
        {
            var sql = $"SELECT COUNT(*) FROM {Quote(fsql, tableName)}";
            _ = await fsql.Ado.ExecuteScalarAsync(sql, null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // 表不存在时大多数 provider 抛异常；这里视为「不存在」。
            return false;
        }
    }

    /// <summary>
    /// SQLite 的级联删除触发器。官方脚本用触发器代替外键 ON DELETE CASCADE，
    /// CodeFirst 无法表达，这里按官方脚本原样补上。
    /// </summary>
    /// <remarks>
    /// <c>IF NOT EXISTS</c> 保证重复调用无害。
    /// </remarks>
    private static async Task CreateSqliteCascadeTriggersAsync(IFreeSql fsql, CancellationToken cancellationToken)
    {
        string[] statements =
        [
            """
            CREATE TRIGGER IF NOT EXISTS DELETE_SIMPLE_TRIGGER DELETE ON QRTZ_TRIGGERS
            BEGIN
                DELETE FROM QRTZ_SIMPLE_TRIGGERS
                WHERE SCHED_NAME = OLD.SCHED_NAME AND TRIGGER_NAME = OLD.TRIGGER_NAME AND TRIGGER_GROUP = OLD.TRIGGER_GROUP;
            END;
            """,
            """
            CREATE TRIGGER IF NOT EXISTS DELETE_SIMPROP_TRIGGER DELETE ON QRTZ_TRIGGERS
            BEGIN
                DELETE FROM QRTZ_SIMPROP_TRIGGERS
                WHERE SCHED_NAME = OLD.SCHED_NAME AND TRIGGER_NAME = OLD.TRIGGER_NAME AND TRIGGER_GROUP = OLD.TRIGGER_GROUP;
            END;
            """,
            """
            CREATE TRIGGER IF NOT EXISTS DELETE_CRON_TRIGGER DELETE ON QRTZ_TRIGGERS
            BEGIN
                DELETE FROM QRTZ_CRON_TRIGGERS
                WHERE SCHED_NAME = OLD.SCHED_NAME AND TRIGGER_NAME = OLD.TRIGGER_NAME AND TRIGGER_GROUP = OLD.TRIGGER_GROUP;
            END;
            """,
            """
            CREATE TRIGGER IF NOT EXISTS DELETE_BLOB_TRIGGER DELETE ON QRTZ_TRIGGERS
            BEGIN
                DELETE FROM QRTZ_BLOB_TRIGGERS
                WHERE SCHED_NAME = OLD.SCHED_NAME AND TRIGGER_NAME = OLD.TRIGGER_NAME AND TRIGGER_GROUP = OLD.TRIGGER_GROUP;
            END;
            """,
        ];

        foreach (var statement in statements)
        {
            await fsql.Ado.ExecuteNonQueryAsync(statement, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>按 provider 的引用规则包住标识符。</summary>
    private static string Quote(IFreeSql fsql, string identifier) => fsql.Ado.DataType switch
    {
        DataType.PostgreSQL => $"\"{identifier}\"",
        DataType.Oracle => $"\"{identifier}\"",
        DataType.Sqlite => $"\"{identifier}\"",
        _ => identifier,
    };
}
