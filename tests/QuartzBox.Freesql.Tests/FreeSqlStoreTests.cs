using FreeSql;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// FreeSql 存储的契约测试：与内存实现、SQLite 手写实现必须表现一致。
/// </summary>
public sealed class FreeSqlStoreTests : IDisposable
{
    private readonly TemporaryDatabase database = new();
    private readonly FreeSqlJobExecutionStore store;

    public FreeSqlStoreTests()
    {
        store = new FreeSqlJobExecutionStore(database.Fsql);
    }

    public void Dispose() => database.Dispose();

    private static JobExecutionRecord CreateRecord(
        string id,
        string jobName = "nightly",
        string jobGroup = "reports",
        JobExecutionStatus status = JobExecutionStatus.Succeeded,
        DateTimeOffset? startedAt = null,
        double durationMs = 250) => new()
        {
            Id = id,
            SchedulerName = "QuartzScheduler",
            InstanceId = "NODE-1",
            JobName = jobName,
            JobGroup = jobGroup,
            JobType = "Sample.NightlyJob",
            TriggerName = jobName + "-trigger",
            TriggerGroup = jobGroup,
            TriggerType = "Quartz.Impl.Triggers.CronTriggerImpl",
            ScheduledFireTimeUtc = (startedAt ?? DateTimeOffset.UtcNow).AddSeconds(-1),
            FireTimeUtc = startedAt ?? DateTimeOffset.UtcNow,
            StartedAtUtc = startedAt ?? DateTimeOffset.UtcNow,
            FinishedAtUtc = (startedAt ?? DateTimeOffset.UtcNow).AddMilliseconds(durationMs),
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Status = status,
            JobDataMap = new Dictionary<string, string> { ["Region"] = "eu", ["apiToken"] = "***" },
        };

    [Fact]
    public void Constructor_CreatesTableAutomatically()
    {
        // CodeFirst 在构造时就该把表建好：查一次不抛异常即为建表成功。
        var count = database.Fsql.Select<JobExecutionEntity>().Count();

        Assert.Equal(0, count);
        Assert.Equal("quartz_box_execution", FreeSqlJobExecutionStore.TableName);
    }

    [Fact]
    public void Constructor_WithSyncStructureDisabled_DoesNotCreateTable()
    {
        // 关掉 SyncStructure 后表不存在：查询应当失败（证明它确实没有建表）。
        using var empty = new TemporaryDatabase();

        _ = new FreeSqlJobExecutionStore(empty.Fsql, new QuartzBoxFreeSqlOptions { SyncStructure = false });

        Assert.ThrowsAny<Exception>(() => empty.Fsql.Select<JobExecutionEntity>().Count());
    }

    [Fact]
    public async Task Save_IsUpsertSoRunningAndFinishedShareOneRow()
    {
        var started = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("fire-1", status: JobExecutionStatus.Running, startedAt: started, durationMs: 0));

        var running = await store.FindAsync("fire-1");
        Assert.NotNull(running);
        Assert.Equal(JobExecutionStatus.Running, running.Status);

        await store.SaveAsync(CreateRecord("fire-1", status: JobExecutionStatus.Failed, startedAt: started, durationMs: 900));

        var finished = await store.FindAsync("fire-1");
        Assert.NotNull(finished);
        Assert.Equal(JobExecutionStatus.Failed, finished.Status);
        Assert.Equal(900, finished.Duration!.Value.TotalMilliseconds, 3);

        var page = await store.QueryAsync(new JobExecutionQuery { JobName = "nightly" });
        Assert.Equal(1, page.TotalCount);
    }

    [Fact]
    public async Task RoundTrip_PreservesAllFields()
    {
        var started = new DateTimeOffset(2026, 12, 11, 2, 0, 3, TimeSpan.Zero);
        var original = CreateRecord("round-trip", startedAt: started);

        await store.SaveAsync(original);

        var restored = await store.FindAsync("round-trip");

        Assert.NotNull(restored);
        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(original.SchedulerName, restored.SchedulerName);
        Assert.Equal(original.InstanceId, restored.InstanceId);
        Assert.Equal(original.JobName, restored.JobName);
        Assert.Equal(original.JobGroup, restored.JobGroup);
        Assert.Equal(original.JobType, restored.JobType);
        Assert.Equal(original.TriggerName, restored.TriggerName);
        Assert.Equal(original.TriggerGroup, restored.TriggerGroup);
        Assert.Equal(original.Status, restored.Status);
        Assert.Equal(original.Duration, restored.Duration);
        Assert.Equal(original.JobDataMap, restored.JobDataMap);

        // 时间必须是 UTC（读出来带零偏移），否则界面会整体偏移几小时。
        Assert.Equal(started, restored.StartedAtUtc);
        Assert.Equal(TimeSpan.Zero, restored.StartedAtUtc.Offset);
        Assert.Equal(original.ScheduledFireTimeUtc, restored.ScheduledFireTimeUtc);
        Assert.Equal(original.FireTimeUtc, restored.FireTimeUtc);
        Assert.Equal(original.FinishedAtUtc, restored.FinishedAtUtc);
    }

    [Fact]
    public async Task Find_MissingId_ReturnsNull()
    {
        Assert.Null(await store.FindAsync("nope"));
    }

    [Fact]
    public async Task Query_AppliesFiltersAndPaging()
    {
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 10; i++)
        {
            await store.SaveAsync(CreateRecord(
                $"f{i}",
                jobName: i % 2 == 0 ? "even" : "odd",
                status: i == 0 ? JobExecutionStatus.Failed : JobExecutionStatus.Succeeded,
                startedAt: now.AddMinutes(-i)));
        }

        await store.SaveAsync(CreateRecord("other", jobName: "other", jobGroup: "maintenance", startedAt: now.AddMinutes(1)));

        var all = await store.QueryAsync(new JobExecutionQuery { PageSize = 100 });
        Assert.Equal(11, all.TotalCount);

        var even = await store.QueryAsync(new JobExecutionQuery { JobName = "even", PageSize = 100 });
        Assert.Equal(5, even.TotalCount);

        var byGroup = await store.QueryAsync(new JobExecutionQuery { JobGroup = "maintenance", PageSize = 100 });
        Assert.Equal(1, byGroup.TotalCount);

        var failed = await store.QueryAsync(new JobExecutionQuery { OnlyFailed = true, PageSize = 100 });
        Assert.Single(failed.Items);

        var byStatus = await store.QueryAsync(new JobExecutionQuery
        {
            Statuses = [JobExecutionStatus.Succeeded],
            PageSize = 100,
        });
        Assert.Equal(10, byStatus.TotalCount);

        var byText = await store.QueryAsync(new JobExecutionQuery { Text = "odd", PageSize = 100 });
        Assert.Equal(5, byText.TotalCount);

        var paged = await store.QueryAsync(new JobExecutionQuery { Page = 2, PageSize = 4 });
        Assert.Equal(4, paged.Items.Count);
        Assert.Equal(11, paged.TotalCount);
        Assert.Equal(3, paged.TotalPages);

        var first = await store.QueryAsync(new JobExecutionQuery { PageSize = 1 });
        Assert.Equal("other", first.Items[0].JobName);

        var oldestFirst = await store.QueryAsync(new JobExecutionQuery { OldestFirst = true, PageSize = 1 });
        Assert.Equal("f9", oldestFirst.Items[0].Id);
    }

    [Fact]
    public async Task Query_HonoursTimeRange()
    {
        var now = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("recent", startedAt: now.AddHours(-1)));
        await store.SaveAsync(CreateRecord("old", startedAt: now.AddDays(-3)));

        var window = await store.QueryAsync(new JobExecutionQuery
        {
            FromUtc = now.AddHours(-2),
            PageSize = 100,
        });

        Assert.Equal(1, window.TotalCount);
        Assert.Equal("recent", window.Items[0].Id);
    }

    [Fact]
    public async Task Query_ClampsOversizedPageSize()
    {
        await store.SaveAsync(CreateRecord("one"));

        var page = await store.QueryAsync(new JobExecutionQuery { PageSize = 10_000 });

        Assert.Equal(JobExecutionQuery.MaxPageSize, page.PageSize);
    }

    [Fact]
    public async Task Statistics_ComputedFromRealRows()
    {
        var now = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("s1", status: JobExecutionStatus.Succeeded, startedAt: now.AddMinutes(-30), durationMs: 100));
        await store.SaveAsync(CreateRecord("s2", status: JobExecutionStatus.Succeeded, startedAt: now.AddMinutes(-20), durationMs: 300));
        await store.SaveAsync(CreateRecord("s3", status: JobExecutionStatus.Failed, startedAt: now.AddMinutes(-10), durationMs: 500));

        var stats = await store.GetStatisticsAsync(new JobExecutionQuery { JobName = "nightly" });

        Assert.Equal(3, stats.Total);
        Assert.Equal(2, stats.Succeeded);
        Assert.Equal(1, stats.Failed);
        Assert.Equal(0, stats.Cancelled);
        Assert.Equal(0, stats.Running);
        Assert.Equal(300, stats.AverageDuration!.Value.TotalMilliseconds, 3);
        Assert.Equal(500, stats.P95Duration!.Value.TotalMilliseconds, 3);
        Assert.Equal(1, stats.ConsecutiveFailures);
        Assert.NotNull(stats.LastSucceededAtUtc);
        Assert.NotNull(stats.LastFailedAtUtc);
    }

    [Fact]
    public async Task Statistics_EmptyWindow_ReturnsZeros()
    {
        var stats = await store.GetStatisticsAsync(new JobExecutionQuery { JobName = "ghost" });

        Assert.Equal(0, stats.Total);
        Assert.Null(stats.AverageDuration);
        Assert.Null(stats.P95Duration);
        Assert.Null(stats.LastSucceededAtUtc);
        Assert.Equal(0, stats.ConsecutiveFailures);
    }

    [Fact]
    public async Task Statistics_ConsecutiveFailures_StopAtSuccess()
    {
        var now = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("ok", status: JobExecutionStatus.Succeeded, startedAt: now.AddMinutes(-10)));
        await store.SaveAsync(CreateRecord("bad1", status: JobExecutionStatus.Failed, startedAt: now.AddMinutes(-5)));
        await store.SaveAsync(CreateRecord("bad2", status: JobExecutionStatus.Failed, startedAt: now.AddMinutes(-1)));

        var stats = await store.GetStatisticsAsync(new JobExecutionQuery { JobName = "nightly" });

        Assert.Equal(2, stats.ConsecutiveFailures);
    }

    [Fact]
    public async Task Retention_DeletesOnlyExpiredRows()
    {
        var now = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("fresh", startedAt: now));
        await store.SaveAsync(CreateRecord("stale", startedAt: now.AddDays(-30)));

        var removed = await store.DeleteOlderThanAsync(now.AddDays(-7));

        Assert.Equal(1, removed);
        Assert.Null(await store.FindAsync("stale"));
        Assert.NotNull(await store.FindAsync("fresh"));
    }

    [Fact]
    public async Task Indexes_AreCreatedByEntityAttributes()
    {
        // 三个索引由 JobExecutionEntity 上的 [Index] 声明，随 CodeFirst 一起创建。
        // 索引丢失只会让查询变慢，功能测试发现不了，所以单独断言。
        var indexes = await database.Fsql.Ado.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'quartz_box_execution';");

        // 索引名里 {TableName} 会被替换成实际表名。
        Assert.Contains(indexes, name => name.Contains("_started", StringComparison.Ordinal));
        Assert.Contains(indexes, name => name.Contains("_job", StringComparison.Ordinal));
        Assert.Contains(indexes, name => name.Contains("_status", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentWrites_AreAllPersisted()
    {
        // 监听器会并发写入（多个任务同时结束），这里并发跑一批确认不丢记录。
        var tasks = Enumerable.Range(0, 20)
            .Select(index => store.SaveAsync(CreateRecord($"c{index}", startedAt: DateTimeOffset.UtcNow)).AsTask())
            .ToArray();

        await Task.WhenAll(tasks);

        var page = await store.QueryAsync(new JobExecutionQuery { PageSize = 100 });
        Assert.Equal(20, page.TotalCount);
    }
}
