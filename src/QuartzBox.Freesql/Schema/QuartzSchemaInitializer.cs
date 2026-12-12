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
/// <b>支持的 provider：SQLite / MySQL / PostgreSQL</b>。
/// 其他 provider（SQL Server、Oracle、达梦……）会直接抛
/// <see cref="NotSupportedException"/>，而不是给出一套可能错的 DDL——
/// 它们对标识符大小写、布尔与二进制类型的映射各不相同，没有实测过就不该放行。
/// </para>
/// <para>
/// <b>PostgreSQL 的大小写</b>：Quartz 的 <c>PostgreSQLDelegate</c> 用不带引号的 SQL，
/// PG 会把标识符折叠成小写，所以本方法在 PG 上会把表名与列名都建成小写
/// （<c>qrtz_job_details</c>）。MySQL 保持官方脚本的大写，SQLite 两者皆可。
/// 详见 <see cref="QuartzSchemaDialect"/>。
/// </para>
/// <para>
/// <b>级联删除</b>：Quartz 删触发器时只删 <c>QRTZ_TRIGGERS</c> 主表，
/// 四张子表靠 <c>ON DELETE CASCADE</c> 清。PG / MySQL 补建外键；
/// SQLite 的外键默认不生效，改用触发器（见 <see cref="QuartzSchemaDialect.SqliteCascadeTriggerStatements"/>）。
/// </para>
/// <para>
/// <b>适用范围</b>：表结构按 Quartz 3.22.9 的官方脚本建模。SQLite 已做端到端验证
/// （AdoJobStore 真实启动、写入、读取并执行任务）；MySQL 与 PostgreSQL 的 DDL 由单测覆盖
/// （标识符大小写、外键语句、类型映射），但未在真实服务器上跑过——
/// 首次接入时请在测试库上确认一次。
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
    /// <exception cref="NotSupportedException">provider 不在 SQLite / MySQL / PostgreSQL 之内。</exception>
    public static async Task<bool> EnsureAsync(IFreeSql fsql, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fsql);

        var dataType = fsql.Ado.DataType;

        if (!QuartzSchemaDialect.IsSupported(dataType))
        {
            throw new NotSupportedException(
                $"自动建表只支持 {QuartzSchemaDialect.SupportedList}，当前 provider 是 {dataType}。" +
                "请改用 Quartz 官方的建表脚本（tables_*.sql），并把这个选项设为 false。");
        }

        if (await TableExistsAsync(fsql, ProbeTable, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // PostgreSQL 需要小写标识符（见类型注释）。用 using 保证开关一定被恢复，
        // 避免把宿主自己的实体也改成小写。
        using (EnterLowerCaseScope(fsql, dataType))
        {
            // 逐个类型强制同步：FreeSql 默认会走「结构已同步」的缓存，
            // 同一进程内先探测过这些类型时可能被判成「已存在」而跳过建表。
            // isForceSync: true 让它无视缓存，真的执行 DDL。
            foreach (var type in SchemaTypes)
            {
                fsql.CodeFirst.SyncStructure(type, tableName: null, isForceSync: true);
            }
        }

        await CreateCascadeDeleteAsync(fsql, dataType, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// 进入「小写标识符」作用域（仅 PostgreSQL 需要）；其他 provider 返回 <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 除了打开 <see cref="ICodeFirst.IsSyncStructureToLower"/>，还要对每个实体调用
    /// <c>ConfigEntity</c> 重设表名：开关只影响「之后构建的」元数据，
    /// 而 FreeSql 会按实体类型缓存元数据，进程内别处（例如另一个 provider 的宿主）先建过
    /// 同名实体时，缓存里还是旧的大小写。重设表名会触发元数据重建，此时开关已开，
    /// 列名也会一起落成小写。
    /// </para>
    /// <para>
    /// 返回的对象 <c>Dispose</c> 后把开关恢复原值。测试里也直接用它验证落库的大小写。
    /// </para>
    /// </remarks>
    internal static IDisposable? EnterLowerCaseScope(IFreeSql fsql, DataType dataType)
    {
        ArgumentNullException.ThrowIfNull(fsql);

        if (!QuartzSchemaDialect.SyncToLowerCase(dataType))
        {
            return null;
        }

        var codeFirst = fsql.CodeFirst;
        var previous = codeFirst.IsSyncStructureToLower;
        var renames = new List<(Type Entity, string OriginalName)>(SchemaTypes.Length);

        codeFirst.IsSyncStructureToLower = true;

        foreach (var type in SchemaTypes)
        {
            var original = QuartzSchemaDialect.TableNameOf(type);
            var lowerName = QuartzSchemaDialect.Normalize(dataType, original);

            codeFirst.ConfigEntity(type, fluent => fluent.Name(lowerName));
            renames.Add((type, original));
        }

        return new Scope(codeFirst, previous, renames);
    }

    /// <summary>
    /// 恢复开关与表名。
    /// </summary>
    /// <remarks>
    /// 表名也要恢复：FreeSql 的实体元数据按<b>类型</b>缓存，同进程里的其他 IFreeSql 实例
    /// （例如测试宿主同时连了 SQLite 与 PG）会共用这份元数据，
    /// 不还原就会让别人建出小写表。Quartz 自己用原始 SQL 读写这些表，
    /// 恢复不影响 PG 上的运行。
    /// </remarks>
    private sealed class Scope : IDisposable
    {
        private readonly ICodeFirst codeFirst;
        private readonly bool previous;
        private readonly List<(Type Entity, string OriginalName)> renames;
        private bool disposed;

        public Scope(ICodeFirst codeFirst, bool previous, List<(Type Entity, string OriginalName)> renames)
        {
            this.codeFirst = codeFirst;
            this.previous = previous;
            this.renames = renames;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            foreach (var (entity, originalName) in renames)
            {
                codeFirst.ConfigEntity(entity, fluent => fluent.Name(originalName));
            }

            codeFirst.IsSyncStructureToLower = previous;
        }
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
        // 标识符按 provider 归一化（PG 要小写），否则会「查不到自己刚建的表」。
        var quoted = QuartzSchemaDialect.Quote(fsql.Ado.DataType, tableName);

        try
        {
            _ = await fsql.Ado.ExecuteScalarAsync($"SELECT COUNT(*) FROM {quoted}", null, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // 表不存在时大多数 provider 抛异常；这里视为「不存在」。
            return false;
        }
    }

    /// <summary>
    /// 补上级联删除：PG / MySQL 加外键，SQLite 加触发器。
    /// </summary>
    private static async Task CreateCascadeDeleteAsync(
        IFreeSql fsql,
        DataType dataType,
        CancellationToken cancellationToken)
    {
        if (dataType == DataType.Sqlite)
        {
            foreach (var statement in QuartzSchemaDialect.SqliteCascadeTriggerStatements)
            {
                await fsql.Ado.ExecuteNonQueryAsync(statement, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // PG / MySQL：外键。两者都不支持「ADD CONSTRAINT IF NOT EXISTS」，
        // 所以先查 information_schema 再决定，避免重复建表时报「约束已存在」。
        foreach (var foreignKey in QuartzSchemaDialect.CascadeForeignKeys)
        {
            var exists = Convert.ToInt64(
                await fsql.Ado.ExecuteScalarAsync(
                    QuartzSchemaDialect.ForeignKeyExistsSql(dataType),
                    new { name = foreignKey.Name, table = QuartzSchemaDialect.Normalize(dataType, foreignKey.ChildTable) },
                    cancellationToken).ConfigureAwait(false)) > 0;

            if (exists)
            {
                continue;
            }

            await fsql.Ado.ExecuteNonQueryAsync(
                QuartzSchemaDialect.AddCascadeForeignKey(dataType, foreignKey), null, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
