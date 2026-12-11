using QuartzBox.Sample.SqliteStore;

using Xunit;

namespace QuartzBox.Tests;

/// <summary>
/// 外部执行历史存储的契约测试。
/// </summary>
/// <remarks>
/// 用 SQLite 真实落库跑一遍，证明「换掉内存存储只需实现接口」这件事在任何数据库上都成立，
/// 而不是只在内存实现里自洽。SQL Server / PostgreSQL 实现应当能通过同一组断言。
/// </remarks>
public sealed class SqliteStoreContractTests : IAsyncLifetime
{
    private readonly string databasePath = Path.Combine(
        Path.GetTempPath(),
        $"quartzbox-contract-{Guid.NewGuid():N}.db");

    private SqliteJobExecutionStore store = null!;

    public Task InitializeAsync()
    {
        store = new SqliteJobExecutionStore($"Data Source={databasePath}");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        try
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }

            // WAL 模式会额外产生 -wal / -shm 文件。
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var extra = databasePath + suffix;

                if (File.Exists(extra))
                {
                    File.Delete(extra);
                }
            }
        }
        catch (IOException)
        {
            // 临时目录里的残留文件不影响测试结论。
        }

        return Task.CompletedTask;
    }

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
            StartedAtUtc = startedAt ?? DateTimeOffset.UtcNow,
            FinishedAtUtc = (startedAt ?? DateTimeOffset.UtcNow).AddMilliseconds(durationMs),
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Status = status,
            JobDataMap = new Dictionary<string, string> { ["Region"] = "eu", ["apiToken"] = "***" },
        };

    [Fact]
    public async Task Save_IsUpsertSoRunningAndFinishedShareOneRow()
    {
        var started = DateTimeOffset.UtcNow;

        await store.SaveAsync(CreateRecord("fire-1", status: JobExecutionStatus.Running, startedAt: started, durationMs: 0));

        var running = await store.FindAsync("fire-1");
        Assert.NotNull(running);
        Assert.Equal(JobExecutionStatus.Running, running.Status);

        // 同一个 Id 再写一次终态：必须覆盖而不是插入第二行。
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
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);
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
        Assert.Equal(original.StartedAtUtc.ToUniversalTime(), restored.StartedAtUtc.ToUniversalTime());
        Assert.Equal(original.Duration, restored.Duration);
        Assert.Equal(original.JobDataMap, restored.JobDataMap);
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

        // 明确晚于循环里的记录，避免与 f0 撞在同一时间点上导致排序不确定。
        await store.SaveAsync(CreateRecord("other", jobName: "other", jobGroup: "maintenance", startedAt: now.AddMinutes(1)));

        var all = await store.QueryAsync(new JobExecutionQuery { PageSize = 100 });
        Assert.Equal(11, all.TotalCount);

        var even = await store.QueryAsync(new JobExecutionQuery { JobName = "even", PageSize = 100 });
        Assert.Equal(5, even.TotalCount);

        var byGroup = await store.QueryAsync(new JobExecutionQuery { JobGroup = "maintenance", PageSize = 100 });
        Assert.Equal(1, byGroup.TotalCount);

        var failed = await store.QueryAsync(new JobExecutionQuery { OnlyFailed = true, PageSize = 100 });
        Assert.Single(failed.Items);

        var byText = await store.QueryAsync(new JobExecutionQuery { Text = "odd", PageSize = 100 });
        Assert.Equal(5, byText.TotalCount);

        var paged = await store.QueryAsync(new JobExecutionQuery { Page = 2, PageSize = 4 });
        Assert.Equal(4, paged.Items.Count);
        Assert.Equal(11, paged.TotalCount);
        Assert.Equal(3, paged.TotalPages);

        // 默认按时间倒序：第一条应是最新的（other）。
        var first = await store.QueryAsync(new JobExecutionQuery { PageSize = 1 });
        Assert.Equal("other", first.Items[0].JobName);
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
        Assert.Equal(300, stats.AverageDuration!.Value.TotalMilliseconds, 3);
        Assert.NotNull(stats.P95Duration);
        Assert.NotNull(stats.LastSucceededAtUtc);
        Assert.NotNull(stats.LastFailedAtUtc);
        Assert.Equal(1, stats.ConsecutiveFailures);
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

    /// <summary>
    /// 端点层：把 SQLite 存储注册进去，Dashboard 的 /api/executions 应当照常工作。
    /// 这条是「换存储不改调用方」的直接证据。
    /// </summary>
    [Fact]
    public async Task DashboardEndpoints_WorkWithSqliteStore()
    {
        await store.SaveAsync(CreateRecord("dash-1", status: JobExecutionStatus.Failed, startedAt: DateTimeOffset.UtcNow));

        await using var server = await SqliteApiServer.StartAsync(store);

        using var list = await server.Client.GetAsync("/quartz/api/executions?onlyFailed=true");
        var listBody = await list.Content.ReadAsStringAsync();

        Assert.True(list.IsSuccessStatusCode, listBody);
        Assert.Contains("dash-1", listBody, StringComparison.Ordinal);

        using var detail = await server.Client.GetAsync("/quartz/api/executions/dash-1");
        Assert.True(detail.IsSuccessStatusCode);

        using var stats = await server.Client.GetAsync("/quartz/api/stats?name=nightly&group=reports");
        var statsBody = await stats.Content.ReadAsStringAsync();

        Assert.Contains("\"supported\":true", statsBody, StringComparison.Ordinal);
    }
}
