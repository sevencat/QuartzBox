using FreeSql;

using QuartzBox.Freesql.Schema;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// Quartz 调度表（QRTZ_*）的 CodeFirst 初始化测试。
/// 这里是「只建不删」：已存在就跳过，不存在才建。
/// </summary>
public sealed class QuartzSchemaTests : IDisposable
{
    private readonly TemporaryDatabase database = new();

    public void Dispose() => database.Dispose();

    /// <summary>官方脚本定义的全部 11 张表。</summary>
    private static readonly string[] AllTables =
    [
        "QRTZ_JOB_DETAILS",
        "QRTZ_TRIGGERS",
        "QRTZ_SIMPLE_TRIGGERS",
        "QRTZ_SIMPROP_TRIGGERS",
        "QRTZ_CRON_TRIGGERS",
        "QRTZ_BLOB_TRIGGERS",
        "QRTZ_CALENDARS",
        "QRTZ_PAUSED_TRIGGER_GRPS",
        "QRTZ_FIRED_TRIGGERS",
        "QRTZ_SCHEDULER_STATE",
        "QRTZ_LOCKS",
    ];

    private async Task<List<string>> GetTablesAsync()
    {
        var names = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'QRTZ_%';");

        return [.. names];
    }

    [Fact]
    public async Task Ensure_CreatesAllElevenTables()
    {
        Assert.False(await QuartzSchemaInitializer.TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));

        var created = await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        Assert.True(created);

        var tables = await GetTablesAsync();

        foreach (var table in AllTables)
        {
            Assert.Contains(table, tables);
        }
    }

    [Fact]
    public async Task Ensure_IsIdempotentAndReportsNoWork()
    {
        Assert.True(await QuartzSchemaInitializer.EnsureAsync(database.Fsql));

        // 第二次：表已存在，什么都不做。
        Assert.False(await QuartzSchemaInitializer.EnsureAsync(database.Fsql));

        Assert.Equal(AllTables.Length, (await GetTablesAsync()).Count);
    }

    [Fact]
    public async Task Ensure_NeverDropsOrWipesExistingData()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        // 模拟已有调度数据。
        await database.Fsql.Insert(new QrtzJobDetail
        {
            SchedName = "QuartzScheduler",
            JobName = "existing",
            JobGroup = "reports",
            JobClassName = "Sample.Job",
        }).ExecuteAffrowsAsync();

        // 再跑一次 Ensure：表已存在，必须完全不碰。
        Assert.False(await QuartzSchemaInitializer.EnsureAsync(database.Fsql));

        Assert.Equal(1, await database.Fsql.Select<QrtzJobDetail>().CountAsync());
        Assert.Equal(AllTables.Length, (await GetTablesAsync()).Count);
    }

    [Fact]
    public async Task TableExists_DetectsMissingAndExisting()
    {
        Assert.False(await QuartzSchemaInitializer.TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));

        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        Assert.True(await QuartzSchemaInitializer.TableExistsAsync(database.Fsql, "QRTZ_JOB_DETAILS"));
    }

    [Fact]
    public async Task Sqlite_CascadeDeleteTriggersAreCreated()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var triggers = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'DELETE_%';");

        // 官方脚本用这四个触发器代替外键 ON DELETE CASCADE；CodeFirst 建不了，必须补。
        Assert.Contains("DELETE_SIMPLE_TRIGGER", triggers);
        Assert.Contains("DELETE_SIMPROP_TRIGGER", triggers);
        Assert.Contains("DELETE_CRON_TRIGGER", triggers);
        Assert.Contains("DELETE_BLOB_TRIGGER", triggers);
    }

    [Fact]
    public async Task Sqlite_CascadeTrigger_RemovesChildRows()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        // 建一个带 cron 子表的触发器，删父行后子行应被触发器清掉。
        await database.Fsql.Insert(new QrtzTrigger
        {
            SchedName = "S",
            TriggerName = "t",
            TriggerGroup = "g",
            JobName = "j",
            JobGroup = "g",
            TriggerState = "WAITING",
            TriggerType = "CRON",
            StartTime = 0,
        }).ExecuteAffrowsAsync();

        await database.Fsql.Insert(new QrtzCronTrigger
        {
            SchedName = "S",
            TriggerName = "t",
            TriggerGroup = "g",
            CronExpression = "0 0 2 * * ?",
        }).ExecuteAffrowsAsync();

        await database.Fsql.Delete<QrtzTrigger>()
            .Where(item => item.TriggerName == "t" && item.TriggerGroup == "g")
            .ExecuteAffrowsAsync();

        Assert.Equal(0, await database.Fsql.Select<QrtzCronTrigger>().CountAsync());
    }

    [Fact]
    public async Task ColumnNames_MatchQuartzExpectations()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var columns = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('QRTZ_TRIGGERS');");

        // Quartz 用硬编码 SQL 访问这些列，名字错一个就会运行时报错。
        foreach (var expected in new[]
                 {
                     "SCHED_NAME", "TRIGGER_NAME", "TRIGGER_GROUP", "JOB_NAME", "JOB_GROUP",
                     "NEXT_FIRE_TIME", "PREV_FIRE_TIME", "PRIORITY", "TRIGGER_STATE", "TRIGGER_TYPE",
                     "START_TIME", "END_TIME", "CALENDAR_NAME", "MISFIRE_INSTR",
                     "MISFIRE_ORIG_FIRE_TIME", "EXECUTION_GROUP", "PREFERRED_NODE", "JOB_DATA",
                 })
        {
            Assert.Contains(expected, columns);
        }
    }

    [Fact]
    public async Task Indexes_AreCreated()
    {
        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var indexes = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'IDX_QRTZ_%';");

        // 抽样：触发器按 job 查询、按下次触发时间查询这两条最常用。
        Assert.Contains("IDX_QRTZ_T_J", indexes);
        Assert.Contains("IDX_QRTZ_T_NEXT_FIRE_TIME", indexes);
        Assert.Contains("IDX_QRTZ_J_G_N", indexes);
    }

    [Fact]
    public async Task Ensure_DoesNotLeakTheLowercaseSwitch()
    {
        // 小写开关是 IFreeSql 实例级的全局设置，PG 路径会临时打开它。
        // 无论哪个 provider，方法返回后都必须恢复，否则宿主自己的实体会被改成小写。
        var before = database.Fsql.CodeFirst.IsSyncStructureToLower;

        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        Assert.Equal(before, database.Fsql.CodeFirst.IsSyncStructureToLower);
    }

    [Fact]
    public async Task LowercaseSwitch_ActuallyLowercasesDdl()
    {
        // PG 路径依赖这个行为：进入小写作用域后 CodeFirst 建出来的是小写表名与列名。
        // SQLite 不区分大小写，正好能在这里验证生产代码里那个作用域确实生效
        // （直接调用 QuartzSchemaInitializer 的内部方法，而不是另写一份等价逻辑）。
        Assert.False(database.Fsql.CodeFirst.IsSyncStructureToLower);

        using (QuartzSchemaInitializer.EnterLowerCaseScope(database.Fsql, DataType.PostgreSQL))
        {
            Assert.True(database.Fsql.CodeFirst.IsSyncStructureToLower);

            database.Fsql.CodeFirst.SyncStructure<QrtzLock>();
        }

        // 离开作用域后必须恢复，否则宿主自己的实体会被改成小写。
        Assert.False(database.Fsql.CodeFirst.IsSyncStructureToLower);

        var names = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND lower(name) = 'qrtz_locks';");

        // 表名应落成小写，这样 Quartz 在 PG 上不带引号的 SQL 才找得到。
        Assert.Contains("qrtz_locks", names);

        var columns = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('qrtz_locks');");

        Assert.All(columns, static column => Assert.Equal(column.ToLowerInvariant(), column));
    }

    [Fact]
    public async Task LowercaseScope_RestoresTableNamesForOtherInstances()
    {
        // FreeSql 的实体元数据按类型共享，作用域必须把表名也还原，
        // 否则同进程里别的 SQLite 宿主会跟着建出小写表。
        using (QuartzSchemaInitializer.EnterLowerCaseScope(database.Fsql, DataType.PostgreSQL))
        {
        }

        await QuartzSchemaInitializer.EnsureAsync(database.Fsql);

        var tables = await GetTablesAsync();

        Assert.Contains("QRTZ_LOCKS", tables);
        Assert.DoesNotContain("qrtz_locks", tables);
    }
}
