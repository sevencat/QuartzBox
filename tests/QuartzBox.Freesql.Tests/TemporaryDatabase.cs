using FreeSql;

namespace QuartzBox.Freesql.Tests;

/// <summary>测试用的 SQLite 数据库文件；每个测试类一份，用完删除。</summary>
internal sealed class TemporaryDatabase : IDisposable
{
    private readonly string path;

    public TemporaryDatabase()
    {
        path = Path.Combine(Path.GetTempPath(), $"quartzbox-freesql-{Guid.NewGuid():N}.db");

        Fsql = new FreeSqlBuilder()
            .UseConnectionString(DataType.Sqlite, $"Data Source={path}")
            // 由 FreeSqlJobExecutionStore 自己 SyncStructure，这里关掉避免建两次。
            .UseAutoSyncStructure(false)
            .Build();
    }

    public IFreeSql Fsql { get; }

    public string ConnectionString => $"Data Source={path}";

    public void Dispose()
    {
        Fsql.Dispose();

        // SQLite 会持有文件句柄，清理失败不影响测试结论。
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = path + suffix;

            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
