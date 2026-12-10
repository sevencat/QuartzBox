using Quartz;
using Quartz.Simpl;
using Quartz.Spi;
using Xunit;

namespace QuartzBox.Tests;

public sealed class SystemTextJsonSerializationTests
{
    [Fact]
    public void CronTrigger_RoundTripsThroughSystemTextJson()
    {
        var serializer = new SystemTextJsonObjectSerializer();
        serializer.Initialize();

        var trigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("nightly", "reports")
            .ForJob("report", "reports")
            .WithCronSchedule("0 0 2 * * ?")
            .WithPriority(3)
            .UsingJobData("format", "pdf")
            .Build();

        trigger.SetNextFireTimeUtc(new DateTimeOffset(2026, 12, 11, 2, 0, 0, TimeSpan.Zero));

        var payload = serializer.Serialize(trigger);
        var restored = serializer.DeSerialize<IOperableTrigger>(payload);

        Assert.NotNull(restored);
        Assert.Equal(trigger.Key, restored.Key);
        Assert.Equal(trigger.JobKey, restored.JobKey);
        Assert.Equal(3, restored.Priority);
        Assert.Equal("pdf", restored.JobDataMap.GetString("format"));
        Assert.Equal(trigger.GetNextFireTimeUtc(), restored.GetNextFireTimeUtc());
        Assert.Equal("0 0 2 * * ?", Assert.IsAssignableFrom<ICronTrigger>(restored).CronExpressionString);
    }

    [Fact]
    public void JobDataMap_RoundTripsTypedValues()
    {
        var serializer = new SystemTextJsonObjectSerializer();
        serializer.Initialize();

        var map = new JobDataMap
        {
            ["count"] = 42,
            ["enabled"] = true,
            ["name"] = "demo",
        };

        var restored = serializer.DeSerialize<JobDataMap>(serializer.Serialize(map));

        Assert.NotNull(restored);
        Assert.Equal(42, restored.GetInt("count"));
        Assert.True(restored.GetBoolean("enabled"));
        Assert.Equal("demo", restored.GetString("name"));
    }

    [Fact]
    public void UseSystemTextJsonSerializer_ConfiguresJobStoreSerializer()
    {
        var builder = SchedulerBuilder.Create();

        builder.UsePersistentStore(store => store.UseSystemTextJsonSerializer());

        var serializerType = builder.Properties["quartz.serializer.type"];
        Assert.StartsWith("Quartz.Simpl.SystemTextJsonObjectSerializer", serializerType, StringComparison.Ordinal);
    }
}
