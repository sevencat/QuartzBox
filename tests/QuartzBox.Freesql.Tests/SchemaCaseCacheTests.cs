using FreeSql;

using QuartzBox.Freesql.Schema;

using Xunit;
using Xunit.Abstractions;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// 同一进程内先以大写建过表、再走 PostgreSQL 的小写路径时，
/// 元数据缓存不能把大写名字带过去。
/// </summary>
/// <remarks>
/// SQLite 不区分大小写，正好能模拟这个顺序：先用默认（大写）同步一次，
/// 再用小写开关同步另一份库，检查落库的名字。
/// </remarks>
public sealed class SchemaCaseCacheTests : IDisposable
{
    private readonly TemporaryDatabase upper = new();
    private readonly TemporaryDatabase lower = new();

    public void Dispose()
    {
        upper.Dispose();
        lower.Dispose();
    }

    [Fact]
    public void ExplicitLowercaseConfig_WinsOverCachedUppercaseMetadata()
    {
        // 1) 先让进程里的元数据以大写形式建立（模拟另一个 provider 的宿主或早先的调用）。
        upper.Fsql.CodeFirst.SyncStructure<QrtzLock>();

        Assert.Contains(
            "QRTZ_LOCKS",
            upper.Fsql.Ado.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table';"));

        // 2) 再按 PG 的做法：打开小写开关 + ConfigEntity 重设表名，然后同步到另一个库。
        var codeFirst = lower.Fsql.CodeFirst;
        codeFirst.IsSyncStructureToLower = true;

        try
        {
            codeFirst.ConfigEntity(typeof(QrtzLock), fluent =>
                fluent.Name(QuartzSchemaDialect.Normalize(DataType.PostgreSQL, "QRTZ_LOCKS")));

            codeFirst.SyncStructure(typeof(QrtzLock), tableName: null, isForceSync: true);
        }
        finally
        {
            codeFirst.IsSyncStructureToLower = false;
        }

        // 3) 表名与列名都必须是纯小写，否则 Quartz 在 PG 上不带引号的 SQL 找不到它们。
        Assert.Contains(
            "qrtz_locks",
            lower.Fsql.Ado.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table';"));

        var columns = lower.Fsql.Ado.Query<string>("SELECT name FROM pragma_table_info('qrtz_locks');");

        Assert.All(columns, static column => Assert.Equal(column.ToLowerInvariant(), column));
    }
}
