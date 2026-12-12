namespace QuartzBox.Freesql.Schema;

using FreeSql;

/// <summary>
/// 建 <c>QRTZ_*</c> 表时按 provider 走的差异点，全部是纯函数（不碰数据库），便于单测。
/// </summary>
/// <remarks>
/// <para>
/// <b>支持范围：SQLite / MySQL / PostgreSQL</b>。这三种的差别不只是类型映射，
/// 还有两个容易踩的点：
/// </para>
/// <list type="number">
/// <item>
/// <b>标识符大小写</b>。Quartz 的 <c>PostgreSQLDelegate</c> 用不带引号的 SQL
/// （<c>SELECT ... FROM QRTZ_LOCKS</c>），PostgreSQL 会把未引用的标识符折叠成小写，
/// 因此 PG 上的表名、列名必须**是小写**。而 MySQL 官方脚本用的是大写
/// <c>QRTZ_JOB_DETAILS</c>，Linux 上的 MySQL 表名区分大小写，必须保持大写。
/// SQLite 的标识符不区分大小写，无所谓。
/// </item>
/// <item>
/// <b>级联删除</b>。Quartz 的 <c>DeleteTrigger</c> 只删 <c>QRTZ_TRIGGERS</c> 主表，
/// 四张子表（SIMPLE / SIMPROP / CRON / BLOB）靠数据库的 <c>ON DELETE CASCADE</c> 清理。
/// PG / MySQL 用外键实现（与官方脚本一致），SQLite 的外键要 <c>PRAGMA foreign_keys=ON</c>
/// 才生效而 Quartz 不会开，所以改用触发器。
/// 没有这一层，删触发器会留下孤儿子行，同名触发器重建时撞主键。
/// </item>
/// </list>
/// </remarks>
internal static class QuartzSchemaDialect
{
    /// <summary>支持自动建表的 provider。</summary>
    public static bool IsSupported(DataType type) =>
        type is DataType.Sqlite or DataType.MySql or DataType.PostgreSQL;

    /// <summary>给人看的支持列表，用于异常消息。</summary>
    public const string SupportedList = "SQLite, MySQL, PostgreSQL";

    /// <summary>
    /// PostgreSQL 需要把标识符落成小写（Quartz 的 SQL 不带引号，会被折叠成小写）。
    /// </summary>
    public static bool SyncToLowerCase(DataType type) => type == DataType.PostgreSQL;

    /// <summary>把标识符归一化成该 provider 里实际存储的名字。</summary>
    public static string Normalize(DataType type, string identifier) =>
        SyncToLowerCase(type) ? identifier.ToLowerInvariant() : identifier;

    /// <summary>按 provider 的引用规则包住标识符。</summary>
    public static string Quote(DataType type, string identifier)
    {
        var name = Normalize(type, identifier);

        return type switch
        {
            // MySQL 的标识符用反引号；PG / SQLite 用双引号。
            DataType.MySql => $"`{name}`",
            DataType.Sqlite or DataType.PostgreSQL => $"\"{name}\"",
            _ => name,
        };
    }

    /// <summary>
    /// 取实体声明的表名（<c>[Table(Name = ...)]</c>），没有就退回类型名。
    /// </summary>
    public static string TableNameOf(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        return entityType.GetCustomAttributes(typeof(FreeSql.DataAnnotations.TableAttribute), inherit: false)
            .OfType<FreeSql.DataAnnotations.TableAttribute>()
            .Select(static attribute => attribute.Name)
            .FirstOrDefault(static name => !string.IsNullOrEmpty(name))
            ?? entityType.Name;
    }

    /// <summary>四张触发器子表到 <c>QRTZ_TRIGGERS</c> 的级联删除外键。</summary>
    /// <remarks>
    /// 用外键而不是触发器：PG / MySQL 上这就是官方脚本的做法，由存储引擎维护，比逐行触发器快。
    /// 这里的名字是<b>规范形式（大写，对齐官方脚本）</b>，实际建表时由
    /// <see cref="Quote"/> 按 provider 转成小写或保持大写。
    /// </remarks>
    public static IReadOnlyList<CascadeForeignKey> CascadeForeignKeys { get; } =
    [
        new("QRTZ_SIMPLE_TRIGGERS", "QRTZ_SIMPLE_TRIGGERS_TRIGGERS_FK"),
        new("QRTZ_SIMPROP_TRIGGERS", "QRTZ_SIMPROP_TRIGGERS_TRIGGERS_FK"),
        new("QRTZ_CRON_TRIGGERS", "QRTZ_CRON_TRIGGERS_TRIGGERS_FK"),
        new("QRTZ_BLOB_TRIGGERS", "QRTZ_BLOB_TRIGGERS_TRIGGERS_FK"),
    ];

    /// <summary>级联删除外键的列（子表与父表同名）。</summary>
    private static readonly string[] KeyColumns = ["SCHED_NAME", "TRIGGER_NAME", "TRIGGER_GROUP"];

    /// <summary>查询某个外键是否已存在（PG / MySQL 都支持 information_schema）。</summary>
    public static string ForeignKeyExistsSql(DataType type) => type switch
    {
        DataType.PostgreSQL =>
            "SELECT COUNT(*) FROM information_schema.table_constraints " +
            "WHERE constraint_name = @name AND table_name = @table AND constraint_schema = current_schema()",
        DataType.MySql =>
            "SELECT COUNT(*) FROM information_schema.table_constraints " +
            "WHERE constraint_name = @name AND table_name = @table AND constraint_schema = DATABASE()",
        _ => throw new NotSupportedException(
            $"外键存在性检查只用于 PostgreSQL / MySQL，当前是 {type}。"),
    };

    /// <summary>生成 <c>ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY ... ON DELETE CASCADE</c>。</summary>
    public static string AddCascadeForeignKey(DataType type, CascadeForeignKey foreignKey)
    {
        var columns = string.Join(", ", KeyColumns.Select(column => Quote(type, column)));
        var child = Quote(type, foreignKey.ChildTable);
        var parent = Quote(type, "QRTZ_TRIGGERS");
        var name = Quote(type, foreignKey.Name);

        return $"ALTER TABLE {child} ADD CONSTRAINT {name} " +
               $"FOREIGN KEY ({columns}) REFERENCES {parent} ({columns}) ON DELETE CASCADE";
    }

    /// <summary>
    /// SQLite 的级联删除触发器：官方脚本用触发器代替外键，CodeFirst 无法表达。
    /// </summary>
    /// <remarks>
    /// <c>IF NOT EXISTS</c> 保证重复调用无害。SQLite 用行级触发器，因为它的外键约束默认关闭。
    /// </remarks>
    public static IReadOnlyList<string> SqliteCascadeTriggerStatements { get; } =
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
}

/// <summary>一条级联删除外键。</summary>
/// <param name="ChildTable">子表（触发器属性表）。</param>
/// <param name="Name">外键约束名。</param>
internal sealed record CascadeForeignKey(string ChildTable, string Name);
