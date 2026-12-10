using System.Text.Json;

using Xunit;

namespace QuartzBox.Tests;

/// <summary>
/// 执行历史的 JSON 约定。外部存储要按这个形状落库，
/// 所以这里锁定的是契约而不是实现细节。
/// </summary>
public sealed class HistorySerializationTests
{
    private static JobExecutionRecord CreateRecord() => new()
    {
        Id = "fire-1",
        SchedulerName = "QuartzScheduler",
        InstanceId = "NON_CLUSTERED",
        JobName = "nightly",
        JobGroup = "reports",
        JobType = "Sample.NightlyJob",
        TriggerName = "nightly-trigger",
        TriggerGroup = "reports",
        TriggerType = "Quartz.Impl.Triggers.CronTriggerImpl",
        ScheduledFireTimeUtc = new DateTimeOffset(2026, 12, 11, 2, 0, 0, TimeSpan.Zero),
        FireTimeUtc = new DateTimeOffset(2026, 12, 11, 2, 0, 3, TimeSpan.Zero),
        StartedAtUtc = new DateTimeOffset(2026, 12, 11, 2, 0, 3, TimeSpan.Zero),
        FinishedAtUtc = new DateTimeOffset(2026, 12, 11, 2, 0, 5, TimeSpan.Zero),
        Duration = TimeSpan.FromSeconds(2),
        Status = JobExecutionStatus.Failed,
        Recovering = true,
        RefireCount = 2,
        Result = "partial",
        ExceptionType = "System.InvalidOperationException",
        ExceptionMessage = "boom",
        ExceptionStackTrace = "at Sample.NightlyJob.Execute()",
        JobDataMap = new Dictionary<string, string>
        {
            ["apiToken"] = "***",
            ["Region"] = "eu-west",
        },
    };

    [Fact]
    public void Serialize_UsesCamelCaseAndStringEnums()
    {
        var json = JobExecutionJson.Serialize(CreateRecord());

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("fire-1", root.GetProperty("id").GetString());
        Assert.Equal("nightly", root.GetProperty("jobName").GetString());
        Assert.Equal("reports", root.GetProperty("jobGroup").GetString());

        // 枚举按 camelCase 字符串输出，不是数字。
        Assert.Equal(JsonValueKind.String, root.GetProperty("status").ValueKind);
        Assert.Equal("failed", root.GetProperty("status").GetString());
    }

    [Fact]
    public void Serialize_KeepsJobDataMapKeysVerbatim()
    {
        var json = JobExecutionJson.Serialize(CreateRecord());

        using var document = JsonDocument.Parse(json);
        var map = document.RootElement.GetProperty("jobDataMap");

        // 字典键是用户数据，不能被命名策略改写。
        Assert.True(map.TryGetProperty("Region", out var region), "dictionary key case must be preserved");
        Assert.Equal("eu-west", region.GetString());
        Assert.Equal("***", map.GetProperty("apiToken").GetString());
    }

    [Fact]
    public void Serialize_KeepsUtcTimestamps()
    {
        var json = JobExecutionJson.Serialize(CreateRecord());

        using var document = JsonDocument.Parse(json);
        var startedAt = DateTimeOffset.Parse(document.RootElement.GetProperty("startedAtUtc").GetString()!);

        Assert.Equal(TimeSpan.Zero, startedAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 2, 0, 3, TimeSpan.Zero), startedAt);
    }

    [Fact]
    public void Serialize_OmitsNulls()
    {
        var minimal = new JobExecutionRecord
        {
            Id = "fire-2",
            JobName = "quick",
            JobGroup = "reports",
            StartedAtUtc = DateTimeOffset.UnixEpoch,
        };

        var json = JobExecutionJson.Serialize(minimal);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.False(root.TryGetProperty("exceptionType", out _), "null fields should be omitted");
        Assert.False(root.TryGetProperty("jobDataMap", out _));
        Assert.Equal("running", root.GetProperty("status").GetString());
    }

    [Fact]
    public void RoundTrip_PreservesEveryField()
    {
        var original = CreateRecord();

        var restored = JobExecutionJson.Deserialize(JobExecutionJson.Serialize(original));

        Assert.NotNull(restored);
        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(original.SchedulerName, restored.SchedulerName);
        Assert.Equal(original.InstanceId, restored.InstanceId);
        Assert.Equal(original.JobName, restored.JobName);
        Assert.Equal(original.JobGroup, restored.JobGroup);
        Assert.Equal(original.JobType, restored.JobType);
        Assert.Equal(original.TriggerName, restored.TriggerName);
        Assert.Equal(original.TriggerGroup, restored.TriggerGroup);
        Assert.Equal(original.TriggerType, restored.TriggerType);
        Assert.Equal(original.ScheduledFireTimeUtc, restored.ScheduledFireTimeUtc);
        Assert.Equal(original.FireTimeUtc, restored.FireTimeUtc);
        Assert.Equal(original.StartedAtUtc, restored.StartedAtUtc);
        Assert.Equal(original.FinishedAtUtc, restored.FinishedAtUtc);
        Assert.Equal(original.Duration, restored.Duration);
        Assert.Equal(original.Status, restored.Status);
        Assert.Equal(original.Recovering, restored.Recovering);
        Assert.Equal(original.RefireCount, restored.RefireCount);
        Assert.Equal(original.Result, restored.Result);
        Assert.Equal(original.ExceptionType, restored.ExceptionType);
        Assert.Equal(original.ExceptionMessage, restored.ExceptionMessage);
        Assert.Equal(original.ExceptionStackTrace, restored.ExceptionStackTrace);
        Assert.Equal(original.JobDataMap, restored.JobDataMap);
    }

    [Fact]
    public void RoundTrip_AcceptsEveryStatus()
    {
        foreach (var status in Enum.GetValues<JobExecutionStatus>())
        {
            var record = new JobExecutionRecord
            {
                Id = "x",
                JobName = "job",
                JobGroup = "group",
                StartedAtUtc = DateTimeOffset.UnixEpoch,
                Status = status,
            };

            var restored = JobExecutionJson.Deserialize(JobExecutionJson.Serialize(record));

            Assert.NotNull(restored);
            Assert.Equal(status, restored.Status);
        }
    }

    [Fact]
    public void SharedOptions_AreTheSameInstanceAsTheApi()
    {
        // 落库形状与 API 输出必须来自同一份配置。
        Assert.Same(JobExecutionJson.Options, QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 整个解决方案只用 System.Text.Json：如果哪天有人为了方便挂上 Newtonsoft，
    /// 这条会立刻失败，提醒改回 STJ。
    /// </summary>
    [Fact]
    public void Assembly_DoesNotReferenceNewtonsoftJson()
    {
        var referenced = typeof(JobExecutionJson).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .ToArray();

        Assert.DoesNotContain(referenced, name => name is not null && name.Contains("Newtonsoft", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("System.Text.Json", referenced);
    }
}
