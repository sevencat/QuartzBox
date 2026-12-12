using FreeSql;

using QuartzBox.Freesql.Schema;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// 建表方言的纯函数测试：provider 白名单、标识符大小写与引用、级联删除语句。
/// </summary>
/// <remarks>
/// 这里不连数据库，覆盖的是「在 PG / MySQL 上会生成什么 DDL」——
/// 手上的环境只有 SQLite，真实服务器验证留给接入方在测试库上做。
/// </remarks>
public sealed class QuartzSchemaDialectTests
{
    [Theory]
    [InlineData(DataType.Sqlite)]
    [InlineData(DataType.MySql)]
    [InlineData(DataType.PostgreSQL)]
    public void IsSupported_AcceptsTheThreeProviders(DataType type) =>
        Assert.True(QuartzSchemaDialect.IsSupported(type));

    [Theory]
    [InlineData(DataType.SqlServer)]
    [InlineData(DataType.Oracle)]
    [InlineData(DataType.Firebird)]
    [InlineData(DataType.Dameng)]
    [InlineData(DataType.Odbc)]
    public void IsSupported_RejectsEverythingElse(DataType type) =>
        Assert.False(QuartzSchemaDialect.IsSupported(type));

    [Fact]
    public void PostgreSql_LowercasesIdentifiers()
    {
        // Quartz 的 PostgreSQLDelegate 用不带引号的 SQL，PG 会把标识符折成小写；
        // 表名不改小写，Quartz 运行时就是「表不存在」。
        Assert.Equal("qrtz_job_details", QuartzSchemaDialect.Normalize(DataType.PostgreSQL, "QRTZ_JOB_DETAILS"));
        Assert.Equal("\"qrtz_job_details\"", QuartzSchemaDialect.Quote(DataType.PostgreSQL, "QRTZ_JOB_DETAILS"));
    }

    [Fact]
    public void MySql_KeepsUppercaseAndUsesBackticks()
    {
        // MySQL 官方脚本是大写，Linux 上表名区分大小写，改了就连不上。
        Assert.Equal("QRTZ_JOB_DETAILS", QuartzSchemaDialect.Normalize(DataType.MySql, "QRTZ_JOB_DETAILS"));
        Assert.Equal("`QRTZ_JOB_DETAILS`", QuartzSchemaDialect.Quote(DataType.MySql, "QRTZ_JOB_DETAILS"));
    }

    [Fact]
    public void Sqlite_QuotesWithoutChangingCase()
    {
        Assert.Equal("QRTZ_JOB_DETAILS", QuartzSchemaDialect.Normalize(DataType.Sqlite, "QRTZ_JOB_DETAILS"));
        Assert.Equal("\"QRTZ_JOB_DETAILS\"", QuartzSchemaDialect.Quote(DataType.Sqlite, "QRTZ_JOB_DETAILS"));
    }

    [Fact]
    public void SyncToLowerCase_OnlyForPostgreSql()
    {
        Assert.True(QuartzSchemaDialect.SyncToLowerCase(DataType.PostgreSQL));
        Assert.False(QuartzSchemaDialect.SyncToLowerCase(DataType.MySql));
        Assert.False(QuartzSchemaDialect.SyncToLowerCase(DataType.Sqlite));
    }

    [Fact]
    public void PostgreSql_CascadeForeignKey_UsesLowercaseQuotedIdentifiers()
    {
        var foreignKey = QuartzSchemaDialect.CascadeForeignKeys[0];

        var sql = QuartzSchemaDialect.AddCascadeForeignKey(DataType.PostgreSQL, foreignKey);

        Assert.Contains("ALTER TABLE \"qrtz_simple_triggers\"", sql, StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT \"qrtz_simple_triggers_triggers_fk\"", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES \"qrtz_triggers\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"sched_name\", \"trigger_name\", \"trigger_group\"", sql, StringComparison.Ordinal);
        Assert.Contains("ON DELETE CASCADE", sql, StringComparison.Ordinal);

        // 不能出现大写标识符：PG 会把它当成另一个（不存在的）表。
        Assert.DoesNotContain("QRTZ_", sql, StringComparison.Ordinal);
    }
    [Fact]
    public void MySql_CascadeForeignKey_UsesUppercaseBacktickedIdentifiers()
    {
        var foreignKey = QuartzSchemaDialect.CascadeForeignKeys[0];

        var sql = QuartzSchemaDialect.AddCascadeForeignKey(DataType.MySql, foreignKey);

        Assert.Contains("ALTER TABLE `QRTZ_SIMPLE_TRIGGERS`", sql, StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT `QRTZ_SIMPLE_TRIGGERS_TRIGGERS_FK`", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES `QRTZ_TRIGGERS`", sql, StringComparison.Ordinal);
        Assert.Contains("ON DELETE CASCADE", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void CascadeForeignKeys_CoverAllFourTriggerChildTables()
    {
        var tables = QuartzSchemaDialect.CascadeForeignKeys.Select(static key => key.ChildTable).ToArray();

        Assert.Equal(4, tables.Length);
        Assert.Contains("QRTZ_SIMPLE_TRIGGERS", tables);
        Assert.Contains("QRTZ_SIMPROP_TRIGGERS", tables);
        Assert.Contains("QRTZ_CRON_TRIGGERS", tables);
        Assert.Contains("QRTZ_BLOB_TRIGGERS", tables);

        // 约束名必须唯一，否则 PG / MySQL 建第二个时报重复。
        Assert.Equal(4, QuartzSchemaDialect.CascadeForeignKeys.Select(static key => key.Name).Distinct().Count());
    }

    [Fact]
    public void ForeignKeyExistsSql_IsProviderSpecificAndParameterized()
    {
        var postgres = QuartzSchemaDialect.ForeignKeyExistsSql(DataType.PostgreSQL);
        var mySql = QuartzSchemaDialect.ForeignKeyExistsSql(DataType.MySql);

        // PG 的 schema 用 current_schema()，MySQL 用 DATABASE()。
        Assert.Contains("current_schema()", postgres, StringComparison.Ordinal);
        Assert.Contains("DATABASE()", mySql, StringComparison.Ordinal);

        // 用参数而不是拼字符串：约束名来自常量，但保持参数化能避免以后改成动态值时出问题。
        Assert.Contains("@name", postgres, StringComparison.Ordinal);
        Assert.Contains("@table", postgres, StringComparison.Ordinal);
    }

    [Fact]
    public void ForeignKeyExistsSql_ThrowsForSqlite()
    {
        // SQLite 走触发器，不该走外键检查；误用时要立刻炸，而不是静默返回空结果。
        Assert.Throws<NotSupportedException>(() => QuartzSchemaDialect.ForeignKeyExistsSql(DataType.Sqlite));
    }

    [Fact]
    public void SqliteTriggers_CoverTheSameFourChildTables()
    {
        var statements = QuartzSchemaDialect.SqliteCascadeTriggerStatements;

        Assert.Equal(4, statements.Count);
        Assert.Contains(statements, static sql => sql.Contains("QRTZ_SIMPLE_TRIGGERS", StringComparison.Ordinal));
        Assert.Contains(statements, static sql => sql.Contains("QRTZ_SIMPROP_TRIGGERS", StringComparison.Ordinal));
        Assert.Contains(statements, static sql => sql.Contains("QRTZ_CRON_TRIGGERS", StringComparison.Ordinal));
        Assert.Contains(statements, static sql => sql.Contains("QRTZ_BLOB_TRIGGERS", StringComparison.Ordinal));

        // 全部是可重复执行的（IF NOT EXISTS），否则注册期重跑会报错。
        Assert.All(statements, static sql =>
            Assert.Contains("CREATE TRIGGER IF NOT EXISTS", sql, StringComparison.Ordinal));
    }
}
