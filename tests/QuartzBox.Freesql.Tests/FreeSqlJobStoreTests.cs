using FreeSql;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;
using Quartz.Impl.Calendar;
using Quartz.Impl.Matchers;
using Quartz.Simpl;
using Quartz.Spi;

using Xunit;

namespace QuartzBox.Freesql.Tests;

/// <summary>
/// FreeSql 任务存储：Quartz 的 <see cref="IJobStore"/> 持久化实现。
/// </summary>
public sealed class FreeSqlJobStoreTests : IDisposable
{
    private readonly TemporaryDatabase database = new();

    public void Dispose() => database.Dispose();

    public sealed class CountingJob : IJob
    {
        public static int Executions;

        public Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref Executions);
            return Task.CompletedTask;
        }
    }

    [DisallowConcurrentExecution]
    public sealed class SlowJob : IJob
    {
        public static int Active;
        public static int MaxActive;
        public static int Executions;

        public async Task Execute(IJobExecutionContext context)
        {
            Interlocked.Increment(ref Executions);
            var active = Interlocked.Increment(ref Active);
            InterlockedMax(ref MaxActive, active);

            await Task.Delay(300, context.CancellationToken);

            Interlocked.Decrement(ref Active);
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private sealed class NoopSignaler : ISchedulerSignaler
    {
        public Task NotifyTriggerListenersMisfired(ITrigger trigger, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifySchedulerListenersFinalized(ITrigger trigger, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifySchedulerListenersJobDeleted(JobKey jobKey, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void SignalSchedulingChange(DateTimeOffset? candidateNewNextFireTimeUtc, CancellationToken cancellationToken = default)
        {
        }

        public Task NotifySchedulerListenersError(string message, SchedulerException jpe, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private async Task<FreeSqlJobStore> CreateStoreAsync(string schedulerName = "test-scheduler")
    {
        var store = new FreeSqlJobStore(database.Fsql);
        store.InstanceName = schedulerName;
        await store.Initialize(new SimpleTypeLoadHelper(), new NoopSignaler());
        return store;
    }

    private static IJobDetail CreateJob(string name = "job", string group = "group") =>
        JobBuilder.Create<CountingJob>()
            .WithIdentity(name, group)
            .UsingJobData("payload", "hello")
            .StoreDurably()
            .Build();

    private ServiceProvider BuildProvider(string schedulerName, Action<FreeSqlJobStoreOptions>? configureStore = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IHostApplicationLifetime, FakeLifetime>();

        services.AddQuartzBoxFreeSql(database.Fsql, ensureQuartzSchema: false, options =>
        {
            options.RegisterHostedService = false;
            options.HistoryFlushInterval = TimeSpan.FromMilliseconds(50);
            options.ConfigureQuartz = quartz =>
            {
                quartz.SetProperty("quartz.scheduler.instanceName", schedulerName);
                quartz.UseFreeSqlJobStore(configureStore);
            };
        });

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task StoreJobAndTrigger_PersistsRowsAndRoundTrips()
    {
        var store = await CreateStoreAsync();

        var job = CreateJob();
        var trigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(30).WithRepeatCount(4))
            .Build();

        await store.StoreJobAndTrigger(job, trigger);

        var jobRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_JOB_DETAILS WHERE JOB_NAME = 'job';");
        Assert.Equal(1, jobRows[0]);

        var triggerRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_TRIGGERS WHERE TRIGGER_NAME = 'trigger';");
        Assert.Equal(1, triggerRows[0]);

        var childRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_SIMPLE_TRIGGERS WHERE TRIGGER_NAME = 'trigger';");
        Assert.Equal(1, childRows[0]);

        var roundTrippedJob = await store.RetrieveJob(job.Key);
        Assert.NotNull(roundTrippedJob);
        Assert.Equal("hello", roundTrippedJob.JobDataMap.GetString("payload"));

        var roundTrippedTrigger = await store.RetrieveTrigger(trigger.Key);
        Assert.NotNull(roundTrippedTrigger);
        var simple = Assert.IsAssignableFrom<ISimpleTrigger>(roundTrippedTrigger);
        Assert.Equal(4, simple.RepeatCount);
        Assert.Equal(TimeSpan.FromSeconds(30), simple.RepeatInterval);

        // 重复 key 不允许覆盖。
        await Assert.ThrowsAsync<ObjectAlreadyExistsException>(() => store.StoreJob(job, replaceExisting: false));
    }

    [Fact]
    public async Task TriggerTypes_RoundTripThroughChildTables()
    {
        var store = await CreateStoreAsync();
        var job = CreateJob();
        await store.StoreJob(job, replaceExisting: false);

        var cron = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("cron", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithCronSchedule("0 0/5 * * * ?", x => x.InTimeZone(TimeZoneInfo.Utc))
            .Build();

        var interval = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("interval", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithCalendarIntervalSchedule(x => x.WithIntervalInHours(3))
            .Build();

        var daily = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("daily", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithDailyTimeIntervalSchedule(x => x
                .StartingDailyAt(TimeOfDay.HourMinuteAndSecondOfDay(9, 30, 15))
                .EndingDailyAt(TimeOfDay.HourMinuteAndSecondOfDay(17, 45, 30))
                .WithIntervalInMinutes(5)
                .OnDaysOfTheWeek(DayOfWeek.Monday, DayOfWeek.Friday))
            .Build();

        await store.StoreTrigger(cron, replaceExisting: false);
        await store.StoreTrigger(interval, replaceExisting: false);
        await store.StoreTrigger(daily, replaceExisting: false);

        var cronRoundTrip = await store.RetrieveTrigger(cron.Key);
        var cronImpl = Assert.IsType<Quartz.Impl.Triggers.CronTriggerImpl>(cronRoundTrip);
        Assert.Equal("0 0/5 * * * ?", cronImpl.CronExpressionString);
        Assert.Equal("UTC", cronImpl.TimeZone.Id);

        var intervalRoundTrip = await store.RetrieveTrigger(interval.Key);
        var intervalImpl = Assert.IsAssignableFrom<ICalendarIntervalTrigger>(intervalRoundTrip);
        Assert.Equal(IntervalUnit.Hour, intervalImpl.RepeatIntervalUnit);
        Assert.Equal(3, intervalImpl.RepeatInterval);

        var dailyRoundTrip = await store.RetrieveTrigger(daily.Key);
        var dailyImpl = Assert.IsAssignableFrom<IDailyTimeIntervalTrigger>(dailyRoundTrip);
        Assert.Equal(IntervalUnit.Minute, dailyImpl.RepeatIntervalUnit);
        Assert.Equal(5, dailyImpl.RepeatInterval);
        Assert.Equal(9, dailyImpl.StartTimeOfDay.Hour);
        Assert.Equal(30, dailyImpl.StartTimeOfDay.Minute);
        Assert.Equal(15, dailyImpl.StartTimeOfDay.Second);
        Assert.Equal(17, dailyImpl.EndTimeOfDay.Hour);
        Assert.Equal(45, dailyImpl.EndTimeOfDay.Minute);
        Assert.Equal(30, dailyImpl.EndTimeOfDay.Second);
        Assert.Contains(DayOfWeek.Monday, dailyImpl.DaysOfWeek);
        Assert.Contains(DayOfWeek.Friday, dailyImpl.DaysOfWeek);

        var cronRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_CRON_TRIGGERS WHERE TRIGGER_NAME = 'cron';");
        Assert.Equal(1, cronRows[0]);

        var simpropRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_SIMPROP_TRIGGERS WHERE TRIGGER_NAME IN ('interval', 'daily');");
        Assert.Equal(2, simpropRows[0]);
    }

    [Fact]
    public async Task PauseAndResume_PersistAcrossStoreInstances()
    {
        var store = await CreateStoreAsync();
        var job = CreateJob();
        var trigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(5).RepeatForever())
            .Build();

        await store.StoreJobAndTrigger(job, trigger);

        var pausedGroups = await store.PauseTriggers(GroupMatcher<TriggerKey>.GroupEquals("group"));
        Assert.Contains("group", pausedGroups);
        Assert.Equal(TriggerState.Paused, await store.GetTriggerState(trigger.Key));
        Assert.True(await store.IsTriggerGroupPaused("group"));

        // 新实例读取同一个库：暂停状态与暂停组都还在。
        var reopened = await CreateStoreAsync();
        Assert.Equal(TriggerState.Paused, await reopened.GetTriggerState(trigger.Key));
        Assert.True(await reopened.IsTriggerGroupPaused("group"));
        Assert.Contains("group", await reopened.GetPausedTriggerGroups());

        await reopened.ResumeAll();
        Assert.Equal(TriggerState.Normal, await reopened.GetTriggerState(trigger.Key));
        Assert.False(await reopened.IsTriggerGroupPaused("group"));
    }

    [Fact]
    public async Task Calendar_RoundTripAndReferenceCheck()
    {
        var store = await CreateStoreAsync();
        var job = CreateJob();
        var calendar = new CronCalendar("0 0 0 * * ?");
        await store.StoreCalendar("cal", calendar, replaceExisting: false, updateTriggers: false);

        Assert.True(await store.CalendarExists("cal"));
        var retrieved = await store.RetrieveCalendar("cal");
        Assert.IsType<CronCalendar>(retrieved);

        var trigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity("trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .ModifiedByCalendar("cal")
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(5).RepeatForever())
            .Build();

        await store.StoreJobAndTrigger(job, trigger);

        await Assert.ThrowsAsync<JobPersistenceException>(() => store.RemoveCalendar("cal"));
        Assert.True(await store.RemoveTrigger(trigger.Key));
        Assert.True(await store.RemoveCalendar("cal"));
        Assert.False(await store.CalendarExists("cal"));
    }

    [Fact]
    public async Task Scheduler_WithFreeSqlJobStore_FiresJobAndPersists()
    {
        var schedulerName = "qb-freesql-store-" + Guid.NewGuid().ToString("N");
        CountingJob.Executions = 0;

        using var provider = BuildProvider(schedulerName);
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var metadata = await scheduler.GetMetaData();
        Assert.True(metadata.JobStoreSupportsPersistence);
        Assert.Equal(typeof(FreeSqlJobStore), metadata.JobStoreType);

        await scheduler.AddJob(CreateJob("durable", "group"), replace: false);

        var job = JobBuilder.Create<CountingJob>()
            .WithIdentity("once", "group")
            .Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("once-trigger", "group")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, trigger);
        await scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (CountingJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);

        Assert.True(CountingJob.Executions > 0, "the job should have fired from FreeSqlJobStore");

        var jobRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_JOB_DETAILS WHERE JOB_NAME = 'durable';");
        Assert.Equal(1, jobRows[0]);

        // 一次性触发器执行完会被清理。
        var triggerRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_TRIGGERS WHERE TRIGGER_NAME = 'once-trigger';");
        Assert.Equal(0, triggerRows[0]);

        // 退出后 firing 记录也已删除。
        var firedRows = await database.Fsql.Ado.QueryAsync<long>(
            "SELECT COUNT(*) FROM QRTZ_FIRED_TRIGGERS;");
        Assert.Equal(0, firedRows[0]);
    }

    [Fact]
    public async Task Scheduler_Restart_ReadsPersistedJobAndTrigger()
    {
        var schedulerName = "qb-freesql-restart-" + Guid.NewGuid().ToString("N");
        var scheduledFor = DateTimeOffset.UtcNow.AddDays(1);

        using (var provider = BuildProvider(schedulerName))
        {
            var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

            var job = CreateJob("persisted", "group");
            var trigger = TriggerBuilder.Create()
                .WithIdentity("persisted-trigger", "group")
                .ForJob(job)
                .StartAt(scheduledFor)
                .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(10).RepeatForever())
                .Build();

            await scheduler.ScheduleJob(job, trigger);
            await scheduler.Shutdown(waitForJobsToComplete: false);
        }

        using (var provider = BuildProvider(schedulerName))
        {
            var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

            var job = await scheduler.GetJobDetail(new JobKey("persisted", "group"));
            Assert.NotNull(job);
            Assert.Equal("hello", job.JobDataMap.GetString("payload"));

            var triggers = await scheduler.GetTriggersOfJob(job.Key);
            var trigger = Assert.Single(triggers);
            Assert.Equal(new TriggerKey("persisted-trigger", "group"), trigger.Key);

            var simple = Assert.IsAssignableFrom<ISimpleTrigger>(trigger);
            Assert.Equal(TimeSpan.FromMinutes(10), simple.RepeatInterval);
            Assert.Equal(scheduledFor, trigger.StartTimeUtc);

            await scheduler.Shutdown(waitForJobsToComplete: false);
        }
    }

    [Fact]
    public async Task StoreJobAndTrigger_IsAtomicWhenTriggerAlreadyExists()
    {
        var store = await CreateStoreAsync();
        var sameTriggerKey = new TriggerKey("shared", "group");

        var firstJob = CreateJob("first", "group");
        var firstTrigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity(sameTriggerKey)
            .ForJob(firstJob)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await store.StoreJobAndTrigger(firstJob, firstTrigger);

        var secondJob = CreateJob("second", "group");
        var secondTrigger = (IOperableTrigger)TriggerBuilder.Create()
            .WithIdentity(sameTriggerKey)
            .ForJob(secondJob)
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await Assert.ThrowsAsync<ObjectAlreadyExistsException>(() => store.StoreJobAndTrigger(secondJob, secondTrigger));

        Assert.Null(await store.RetrieveJob(secondJob.Key));
        Assert.NotNull(await store.RetrieveJob(firstJob.Key));
    }

    [Fact]
    public async Task Scheduler_RescheduleJob_ReplacesPersistedTrigger()
    {
        var schedulerName = "qb-freesql-reschedule-" + Guid.NewGuid().ToString("N");

        using var provider = BuildProvider(schedulerName);
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var job = CreateJob();
        var trigger = TriggerBuilder.Create()
            .WithIdentity("trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddDays(1))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(5).RepeatForever())
            .Build();

        await scheduler.ScheduleJob(job, trigger);

        var replacement = TriggerBuilder.Create()
            .WithIdentity("trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddDays(2))
            .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(15).RepeatForever())
            .Build();

        var replaced = await scheduler.RescheduleJob(trigger.Key, replacement);
        Assert.NotNull(replaced);

        var stored = await scheduler.GetTrigger(trigger.Key);
        Assert.NotNull(stored);
        var simple = Assert.IsAssignableFrom<ISimpleTrigger>(stored);
        Assert.Equal(TimeSpan.FromMinutes(15), simple.RepeatInterval);

        await scheduler.Shutdown(waitForJobsToComplete: false);
    }

    [Fact]
    public async Task Scheduler_AppliesMisfirePolicyForOverdueTrigger()
    {
        var schedulerName = "qb-freesql-misfire-" + Guid.NewGuid().ToString("N");
        CountingJob.Executions = 0;

        using var provider = BuildProvider(schedulerName, storeOptions =>
            storeOptions.MisfireThreshold = TimeSpan.FromSeconds(1));
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var job = JobBuilder.Create<CountingJob>()
            .WithIdentity("misfire-job", "group")
            .Build();

        var trigger = (IMutableTrigger)TriggerBuilder.Create()
            .WithIdentity("misfire-trigger", "group")
            .ForJob(job)
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(-5))
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();
        trigger.MisfireInstruction = MisfireInstruction.SimpleTrigger.FireNow;

        await scheduler.ScheduleJob(job, trigger);
        await scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (CountingJob.Executions == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);

        Assert.True(CountingJob.Executions > 0, "an overdue trigger with FireNow should fire");
    }

    [Fact]
    public async Task Scheduler_NonConcurrentJob_RunsTriggersSequentially()
    {
        var schedulerName = "qb-freesql-nonconcurrent-" + Guid.NewGuid().ToString("N");

        SlowJob.Active = 0;
        SlowJob.MaxActive = 0;
        SlowJob.Executions = 0;

        using var provider = BuildProvider(schedulerName);
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var job = JobBuilder.Create<SlowJob>()
            .WithIdentity("slow", "group")
            .Build();

        var first = TriggerBuilder.Create()
            .WithIdentity("slow-1", "group")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        var second = TriggerBuilder.Create()
            .WithIdentity("slow-2", "group")
            .ForJob(job)
            .StartNow()
            .WithSimpleSchedule(schedule => schedule.WithRepeatCount(0))
            .Build();

        await scheduler.ScheduleJob(job, first);
        await scheduler.ScheduleJob(second);

        await scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (SlowJob.Executions < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false);

        Assert.Equal(2, SlowJob.Executions);
        Assert.Equal(1, SlowJob.MaxActive);
    }
}
