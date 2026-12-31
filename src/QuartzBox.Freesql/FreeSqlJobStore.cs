namespace QuartzBox.Freesql;

using System.Globalization;

using FreeSql;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;
using Quartz.Impl.Matchers;
using Quartz.Impl.Triggers;
using Quartz.Simpl;
using Quartz.Spi;

using QuartzBox.Freesql.Schema;

/// <summary>
/// 用 FreeSql 持久化 Quartz 调度数据（任务、触发器、日历、暂停组、执行中的 firing）。
/// </summary>
/// <remarks>
/// <para>
/// 对应 Quartz 的 <see cref="IJobStore"/>，地位相当于内置的 <c>RAMJobStore</c>（内存）与
/// <c>AdoJobStore</c>（ADO.NET 直写 SQL），但读写全部通过 FreeSql 的实体映射完成。
/// 它复用 <see cref="QuartzSchemaInitializer"/> 建出的 <c>QRTZ_*</c> 表，列含义与
/// AdoJobStore 保持一致（时间列为 UTC ticks，触发器类型判别符为 SIMPLE / CRON / CAL_INT / DAILY_I / RECUR / BLOB），
/// 以便与 AdoJobStore 共用同一套表结构和建表流程。
/// </para>
/// <para>
/// <b>单节点实现</b>：<see cref="Clustered"/> 恒为 <c>false</c>，内部用一个异步信号量串行化所有操作，
/// 不参与 Quartz 的集群心跳/行锁协议。任务与触发器数据在重启后仍然存在；
/// <see cref="SchedulerStarted"/> 会清理上次异常退出遗留的 firing 记录并把被阻塞的触发器恢复为可调度状态。
/// </para>
/// <para>
/// 通过 <c>UseFreeSqlJobStore</c> 注册，或直接实例化后交给 Quartz；首次初始化时自动确保
/// <c>QRTZ_*</c> 表存在（与 <see cref="QuartzSchemaInitializer.EnsureAsync"/> 相同，只建不删）。
/// 目前 SQLite 已做端到端验证（调度、触发、暂停/恢复、重启读回）；MySQL / PostgreSQL 沿用
/// <see cref="QuartzSchemaInitializer"/> 的建表约定，但运行期读写尚未在真实服务器上验证。
/// </para>
/// </remarks>
public sealed class FreeSqlJobStore : IJobStore
{
    private const string StateWaiting = "WAITING";
    private const string StateAcquired = "ACQUIRED";
    private const string StateExecuting = "EXECUTING";
    private const string StateComplete = "COMPLETE";
    private const string StateBlocked = "BLOCKED";
    private const string StateError = "ERROR";
    private const string StatePaused = "PAUSED";
    private const string StatePausedBlocked = "PAUSED_BLOCKED";
    private const string AllGroupsPaused = "_$_ALL_GROUPS_PAUSED_$_";

    private const string TriggerTypeSimple = "SIMPLE";
    private const string TriggerTypeCron = "CRON";
    private const string TriggerTypeCalendarInterval = "CAL_INT";
    private const string TriggerTypeDailyTimeInterval = "DAILY_I";
    private const string TriggerTypeRecurrence = "RECUR";
    private const string TriggerTypeBlob = "BLOB";

    private readonly IFreeSql fsql;
    private readonly IObjectSerializer serializer;
    private readonly FreeSqlJobStoreOptions options;
    private readonly ILogger logger;
    private readonly SemaphoreSlim gate = new(1, 1);

    private ITypeLoadHelper? typeLoadHelper;
    private ISchedulerSignaler? signaler;
    private string instanceName = "QuartzScheduler";
    private string instanceId = "NON_CLUSTERED";
    private int threadPoolSize = 10;
    private long firedTriggerCounter = DateTime.UtcNow.Ticks;

    /// <summary>创建存储；不会在构造期访问数据库（建表发生在 <see cref="Initialize"/>）。</summary>
    /// <param name="fsql">FreeSql 实例（应为单例）。</param>
    /// <param name="options">存储配置。</param>
    /// <param name="serializer">对象序列化器；为空时使用内置的 <see cref="SystemTextJsonObjectSerializer"/>。</param>
    /// <param name="loggerFactory">日志工厂。</param>
    public FreeSqlJobStore(
        IFreeSql fsql,
        FreeSqlJobStoreOptions? options = null,
        IObjectSerializer? serializer = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(fsql);

        this.fsql = fsql;
        this.options = options ?? new FreeSqlJobStoreOptions();
        logger = loggerFactory?.CreateLogger<FreeSqlJobStore>() ?? NullLogger<FreeSqlJobStore>.Instance;

        if (serializer is null)
        {
            var jsonSerializer = new SystemTextJsonObjectSerializer();
            jsonSerializer.Initialize();
            this.serializer = jsonSerializer;
        }
        else
        {
            serializer.Initialize();
            this.serializer = serializer;
        }
    }

    /// <inheritdoc />
    public bool SupportsPersistence => true;

    /// <inheritdoc />
    public long EstimatedTimeToReleaseAndAcquireTrigger =>
        (long)options.EstimatedTimeToReleaseAndAcquireTrigger.TotalMilliseconds;

    /// <inheritdoc />
    public bool Clustered => false;

    /// <inheritdoc />
    public string InstanceId
    {
        set => instanceId = value;
    }

    /// <inheritdoc />
    public string InstanceName
    {
        set => instanceName = string.IsNullOrWhiteSpace(value) ? "QuartzScheduler" : value;
    }

    /// <inheritdoc />
    public int ThreadPoolSize
    {
        set => threadPoolSize = value;
    }

    /// <summary>
    /// 兼容 Quartz 的持久化存储配置项（<c>quartz.jobStore.useProperties</c>）。
    /// 本实现统一用 <see cref="IObjectSerializer"/> 序列化 JobDataMap，不区分该模式。
    /// </summary>
    public bool UseProperties
    {
        set { }
    }

    /// <summary>兼容 Quartz 的持久化存储配置项（<c>quartz.jobStore.performSchemaValidation</c>）。</summary>
    public bool PerformSchemaValidation
    {
        set { }
    }

    /// <summary>兼容 Quartz 的持久化存储配置项；表名固定为 <c>QRTZ_</c> 前缀，忽略该设置。</summary>
    public string TablePrefix
    {
        set { }
    }

    /// <inheritdoc />
    public async Task Initialize(
        ITypeLoadHelper typeLoadHelper,
        ISchedulerSignaler signaler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeLoadHelper);
        ArgumentNullException.ThrowIfNull(signaler);

        this.typeLoadHelper = typeLoadHelper;
        this.signaler = signaler;

        await QuartzSchemaInitializer.EnsureAsync(fsql, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task SchedulerStarted(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            // 单节点：重启时清掉上次遗留的 firing，并把被阻塞的触发器恢复出来。
            DeleteFiredRowsForScheduler();
            _ = ResetStateFromTo(StateAcquired, StateWaiting);
            _ = ResetStateFromTo(StateBlocked, StateWaiting);
            _ = ResetStateFromTo(StatePausedBlocked, StatePaused);

            SaveSchedulerState(DateTimeOffset.UtcNow);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task SchedulerPaused(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task SchedulerResumed(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task Shutdown(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            fsql.Delete<QrtzSchedulerState>()
                .Where(s => s.SchedName == instanceName && s.InstanceName == instanceId)
                .ExecuteAffrows();
            return true;
        }, cancellationToken);

    // ---------- 任务 ----------

    /// <inheritdoc />
    public Task StoreJobAndTrigger(
        IJobDetail newJob,
        IOperableTrigger newTrigger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newJob);
        ArgumentNullException.ThrowIfNull(newTrigger);

        return RunAsync(() =>
        {
            fsql.Transaction(() =>
            {
                StoreJobCore(newJob, replaceExisting: false);
                StoreTriggerCore(newTrigger, replaceExisting: false, knownJob: newJob);
            });
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task StoreJob(IJobDetail newJob, bool replaceExisting, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newJob);

        return RunAsync(() =>
        {
            StoreJobCore(newJob, replaceExisting);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task StoreJobsAndTriggers(
        IReadOnlyDictionary<IJobDetail, IReadOnlyCollection<ITrigger>> triggersAndJobs,
        bool replace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(triggersAndJobs);

        return RunAsync(() =>
        {
            fsql.Transaction(() =>
            {
                foreach (var pair in triggersAndJobs)
                {
                    StoreJobCore(pair.Key, replace);

                    foreach (var trigger in pair.Value)
                    {
                        StoreTriggerCore((IOperableTrigger)trigger, replace, knownJob: pair.Key);
                    }
                }
            });
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> RemoveJob(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RunAsync(() => RemoveJobCore(jobKey), cancellationToken);

    /// <inheritdoc />
    public Task<bool> RemoveJobs(IReadOnlyCollection<JobKey> jobKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobKeys);

        return RunAsync(() =>
        {
            var allRemoved = true;

            foreach (var key in jobKeys)
            {
                allRemoved = RemoveJobCore(key) && allRemoved;
            }

            return allRemoved;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IJobDetail?> RetrieveJob(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RunAsync(() => RetrieveJobCore(jobKey), cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsJobGroupPaused(string groupName, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> IsTriggerGroupPaused(string groupName, CancellationToken cancellationToken = default) =>
        RunAsync(() => IsTriggerGroupPausedCore(groupName), cancellationToken);

    /// <inheritdoc />
    public Task<bool> CheckExists(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RunAsync(() => FindJobRow(jobKey) is not null, cancellationToken);

    /// <inheritdoc />
    public Task<int> GetNumberOfJobs(CancellationToken cancellationToken = default) =>
        RunAsync(() => (int)fsql.Select<QrtzJobDetail>().Where(j => j.SchedName == instanceName).Count(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<JobKey>> GetJobKeys(
        GroupMatcher<JobKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<JobKey>>(() =>
        {
            var rows = fsql.Select<QrtzJobDetail>().Where(j => j.SchedName == instanceName).ToList();
            var keys = new List<JobKey>();

            foreach (var row in rows)
            {
                var key = new JobKey(row.JobName, row.JobGroup);
                if (matcher.IsMatch(key))
                {
                    keys.Add(key);
                }
            }

            return keys;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> GetJobGroupNames(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyCollection<string>>(() =>
            fsql.Select<QrtzJobDetail>()
                .Where(j => j.SchedName == instanceName)
                .ToList()
                .Select(static j => j.JobGroup)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken);

    // ---------- 触发器 ----------

    /// <inheritdoc />
    public Task StoreTrigger(
        IOperableTrigger newTrigger,
        bool replaceExisting,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newTrigger);

        return RunAsync(() =>
        {
            StoreTriggerCore(newTrigger, replaceExisting, knownJob: null);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> RemoveTrigger(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() => RemoveTriggerCore(triggerKey, removeOrphanedJob: true), cancellationToken);

    /// <inheritdoc />
    public Task<bool> RemoveTriggers(
        IReadOnlyCollection<TriggerKey> triggerKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(triggerKeys);

        return RunAsync(() =>
        {
            var allRemoved = true;

            foreach (var key in triggerKeys)
            {
                allRemoved = RemoveTriggerCore(key, removeOrphanedJob: true) && allRemoved;
            }

            return allRemoved;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ReplaceTrigger(
        TriggerKey triggerKey,
        IOperableTrigger newTrigger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newTrigger);

        return RunAsync(() =>
        {
            var oldRow = FindTriggerRow(triggerKey);

            if (oldRow is null)
            {
                return false;
            }

            if (!newTrigger.JobKey.Equals(new JobKey(oldRow.JobName, oldRow.JobGroup)))
            {
                throw new JobPersistenceException("New trigger is not related to the same job as the old trigger.");
            }

            var keepPause = KeepsPauseOnReplace(newTrigger)
                && oldRow.TriggerState is StatePaused or StatePausedBlocked;

            DeleteTriggerRow(oldRow.SchedName, oldRow.TriggerName, oldRow.TriggerGroup, deleteFiredRows: false);

            StoreTriggerCore(
                newTrigger,
                replaceExisting: false,
                knownJob: null,
                initialState: keepPause ? StatePaused : StateWaiting,
                forceState: keepPause);

            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IOperableTrigger?> RetrieveTrigger(
        TriggerKey triggerKey,
        CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            var row = FindTriggerRow(triggerKey);
            return row is null ? null : ReadTrigger(row);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<bool> CheckExists(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() => FindTriggerRow(triggerKey) is not null, cancellationToken);

    /// <inheritdoc />
    public Task<TriggerState> GetTriggerState(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            var row = FindTriggerRow(triggerKey);

            if (row is null)
            {
                return TriggerState.None;
            }

            return row.TriggerState switch
            {
                StateComplete => IsTriggerExecuting(triggerKey) ? TriggerState.Blocked : TriggerState.Complete,
                StatePaused or StatePausedBlocked => TriggerState.Paused,
                StateBlocked => TriggerState.Blocked,
                StateError => TriggerState.Error,
                _ => TriggerState.Normal,
            };
        }, cancellationToken);

    /// <inheritdoc />
    public Task ResetTriggerFromErrorState(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            var row = FindTriggerRow(triggerKey);

            if (row is null || row.TriggerState != StateError)
            {
                return true;
            }

            var newState = IsTriggerGroupPausedCore(row.TriggerGroup) ? StatePaused : StateWaiting;
            UpdateTriggerState(triggerKey, newState);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<IOperableTrigger>> GetTriggersForJob(
        JobKey jobKey,
        CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyCollection<IOperableTrigger>>(() =>
            fsql.Select<QrtzTrigger>()
                .Where(t => t.SchedName == instanceName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
                .ToList()
                .Select(ReadTrigger)
                .ToList(),
            cancellationToken);

    /// <inheritdoc />
    public Task<int> GetNumberOfTriggers(CancellationToken cancellationToken = default) =>
        RunAsync(() => (int)fsql.Select<QrtzTrigger>().Where(t => t.SchedName == instanceName).Count(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<TriggerKey>> GetTriggerKeys(
        GroupMatcher<TriggerKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<TriggerKey>>(() =>
        {
            var rows = fsql.Select<QrtzTrigger>().Where(t => t.SchedName == instanceName).ToList();
            var keys = new List<TriggerKey>();

            foreach (var row in rows)
            {
                var key = new TriggerKey(row.TriggerName, row.TriggerGroup);
                if (matcher.IsMatch(key))
                {
                    keys.Add(key);
                }
            }

            return keys;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> GetTriggerGroupNames(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyCollection<string>>(() =>
            fsql.Select<QrtzTrigger>()
                .Where(t => t.SchedName == instanceName)
                .ToList()
                .Select(static t => t.TriggerGroup)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken);

    // ---------- 暂停 / 恢复 ----------

    /// <inheritdoc />
    public Task PauseTrigger(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            PauseTriggerCore(triggerKey);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> PauseTriggers(
        GroupMatcher<TriggerKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<string>>(() =>
        {
            var groups = GetTriggerGroupNamesCore()
                .Where(group => matcher.IsMatch(new TriggerKey("_", group)))
                .ToList();

            foreach (var group in groups)
            {
                PauseGroupCore(group);
            }

            return groups;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task PauseJob(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            PauseJobCore(jobKey);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> PauseJobs(
        GroupMatcher<JobKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<string>>(() =>
        {
            var pausedGroups = new HashSet<string>(StringComparer.Ordinal);

            foreach (var job in FindJobRowsMatching(matcher))
            {
                PauseJobCore(new JobKey(job.JobName, job.JobGroup));
                pausedGroups.Add(job.JobGroup);
            }

            return pausedGroups.ToList();
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task ResumeTrigger(TriggerKey triggerKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            ResumeTriggerCore(triggerKey, checkGroupPaused: false);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> ResumeTriggers(
        GroupMatcher<TriggerKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<string>>(() =>
        {
            var groups = GetTriggerGroupNamesCore()
                .Where(group => matcher.IsMatch(new TriggerKey("_", group)))
                .ToList();

            foreach (var group in groups)
            {
                DeletePausedGroupRow(group);

                var rows = fsql.Select<QrtzTrigger>()
                    .Where(t => t.SchedName == instanceName && t.TriggerGroup == group)
                    .ToList();

                foreach (var row in rows)
                {
                    ResumeTriggerCore(new TriggerKey(row.TriggerName, row.TriggerGroup), checkGroupPaused: false);
                }
            }

            return groups;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> GetPausedTriggerGroups(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyCollection<string>>(() =>
            fsql.Select<QrtzPausedTriggerGroup>()
                .Where(g => g.SchedName == instanceName && g.TriggerGroup != AllGroupsPaused)
                .ToList()
                .Select(static g => g.TriggerGroup)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken);

    /// <inheritdoc />
    public Task ResumeJob(JobKey jobKey, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            ResumeJobCore(jobKey);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> ResumeJobs(
        GroupMatcher<JobKey> matcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);

        return RunAsync<IReadOnlyCollection<string>>(() =>
        {
            var resumedGroups = new HashSet<string>(StringComparer.Ordinal);

            foreach (var job in FindJobRowsMatching(matcher))
            {
                ResumeJobCore(new JobKey(job.JobName, job.JobGroup));
                resumedGroups.Add(job.JobGroup);
            }

            return resumedGroups.ToList();
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task PauseAll(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            if (!PausedGroupRowExists(AllGroupsPaused))
            {
                fsql.Insert(new QrtzPausedTriggerGroup
                {
                    SchedName = instanceName,
                    TriggerGroup = AllGroupsPaused,
                }).ExecuteAffrows();
            }

            foreach (var group in GetTriggerGroupNamesCore())
            {
                if (!PausedGroupRowExists(group))
                {
                    fsql.Insert(new QrtzPausedTriggerGroup
                    {
                        SchedName = instanceName,
                        TriggerGroup = group,
                    }).ExecuteAffrows();
                }
            }

            foreach (var row in fsql.Select<QrtzTrigger>().Where(t => t.SchedName == instanceName).ToList())
            {
                PauseRow(row);
            }

            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task ResumeAll(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            fsql.Delete<QrtzPausedTriggerGroup>().Where(g => g.SchedName == instanceName).ExecuteAffrows();

            var rows = fsql.Select<QrtzTrigger>()
                .Where(t => t.SchedName == instanceName)
                .ToList();

            foreach (var row in rows)
            {
                if (row.TriggerState is StatePaused or StatePausedBlocked)
                {
                    ResumeTriggerCore(new TriggerKey(row.TriggerName, row.TriggerGroup), checkGroupPaused: false);
                }
            }

            return true;
        }, cancellationToken);

    // ---------- 日历 ----------

    /// <inheritdoc />
    public Task StoreCalendar(
        string name,
        ICalendar calendar,
        bool replaceExisting,
        bool updateTriggers,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(calendar);

        return RunAsync(() =>
        {
            var existing = FindCalendarRow(name);

            if (existing is not null && !replaceExisting)
            {
                throw new ObjectAlreadyExistsException($"Calendar '{name}' already exists.");
            }

            var updatedTriggers = new List<(QrtzTrigger Row, IOperableTrigger Trigger)>();

            if (updateTriggers)
            {
                try
                {
                    var rows = fsql.Select<QrtzTrigger>()
                        .Where(t => t.SchedName == instanceName && t.CalendarName == name)
                        .ToList();

                    foreach (var row in rows)
                    {
                        var trigger = ReadTrigger(row);
                        trigger.UpdateWithNewCalendar(calendar, options.MisfireThreshold);
                        updatedTriggers.Add((row, trigger));
                    }
                }
                catch (Exception ex) when (ex is not JobPersistenceException)
                {
                    throw new JobPersistenceException("Couldn't store calendar: " + ex.Message, ex);
                }
            }

            var calendarRow = new QrtzCalendar
            {
                SchedName = instanceName,
                CalendarName = name,
                Calendar = serializer.Serialize<ICalendar>(calendar),
            };

            fsql.Delete<QrtzCalendar>()
                .Where(c => c.SchedName == instanceName && c.CalendarName == name)
                .ExecuteAffrows();
            fsql.Insert(calendarRow).ExecuteAffrows();

            foreach (var (row, trigger) in updatedTriggers)
            {
                SaveTrigger(trigger, row.TriggerState);
            }

            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> RemoveCalendar(string calName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(calName);

        return RunAsync(() =>
        {
            if (FindCalendarRow(calName) is null)
            {
                return false;
            }

            var referenced = fsql.Select<QrtzTrigger>()
                .Where(t => t.SchedName == instanceName && t.CalendarName == calName)
                .Count() > 0;

            if (referenced)
            {
                throw new JobPersistenceException("Calender cannot be removed if referenced by a Trigger!");
            }

            fsql.Delete<QrtzCalendar>()
                .Where(c => c.SchedName == instanceName && c.CalendarName == calName)
                .ExecuteAffrows();

            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ICalendar?> RetrieveCalendar(string calName, CancellationToken cancellationToken = default) =>
        RunAsync(() => RetrieveCalendarCore(calName), cancellationToken);

    /// <inheritdoc />
    public Task<bool> CalendarExists(string calName, CancellationToken cancellationToken = default) =>
        RunAsync(() => FindCalendarRow(calName) is not null, cancellationToken);

    /// <inheritdoc />
    public Task<int> GetNumberOfCalendars(CancellationToken cancellationToken = default) =>
        RunAsync(() => (int)fsql.Select<QrtzCalendar>().Where(c => c.SchedName == instanceName).Count(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> GetCalendarNames(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyCollection<string>>(() =>
            fsql.Select<QrtzCalendar>()
                .Where(c => c.SchedName == instanceName)
                .ToList()
                .Select(static c => c.CalendarName)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken);

    // ---------- 清理 ----------

    /// <inheritdoc />
    public Task ClearAllSchedulingData(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            fsql.Delete<QrtzSimpleTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzSimpropTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzCronTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzBlobTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzJobDetail>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzCalendar>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzPausedTriggerGroup>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            fsql.Delete<QrtzFiredTrigger>().Where(x => x.SchedName == instanceName).ExecuteAffrows();
            return true;
        }, cancellationToken);

    // ---------- 调度核心 ----------

    /// <inheritdoc />
    public Task<IReadOnlyCollection<IOperableTrigger>> AcquireNextTriggers(
        DateTimeOffset noLaterThan,
        int maxCount,
        TimeSpan timeWindow,
        CancellationToken cancellationToken = default)
    {
        if (maxCount <= 0)
        {
            return Task.FromResult<IReadOnlyCollection<IOperableTrigger>>([]);
        }

        return RunAsync<IReadOnlyCollection<IOperableTrigger>>(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var effectiveNoLaterThan = noLaterThan < now ? now : noLaterThan;

            var candidates = fsql.Select<QrtzTrigger>()
                .Where(t => t.SchedName == instanceName
                    && t.TriggerState == StateWaiting
                    && t.NextFireTime != null
                    && t.NextFireTime <= effectiveNoLaterThan.UtcTicks)
                .ToList();

            candidates.Sort(CompareTriggerRows);

            var acquired = new List<IOperableTrigger>();
            var acquiredJobs = new HashSet<JobKey>();
            var excluded = new HashSet<TriggerKey>();
            DateTimeOffset? batchEnd = null;
            var guard = 0;

            while (acquired.Count < maxCount && candidates.Count > 0 && guard++ < 10000)
            {
                var row = candidates[0];
                candidates.RemoveAt(0);

                var key = new TriggerKey(row.TriggerName, row.TriggerGroup);

                if (excluded.Contains(key))
                {
                    continue;
                }

                var trigger = ReadTrigger(row);
                var nextFireTime = trigger.GetNextFireTimeUtc();

                if (!nextFireTime.HasValue)
                {
                    UpdateTriggerState(key, StateComplete);
                    continue;
                }

                var misfire = ApplyMisfire(row, trigger);

                if (misfire == MisfireOutcome.Failed)
                {
                    excluded.Add(key);
                    continue;
                }

                if (misfire == MisfireOutcome.Completed)
                {
                    continue;
                }

                if (misfire == MisfireOutcome.Updated)
                {
                    // 已按 misfire 策略算出新的触发时间，放回候选队列重新参与本轮获取。
                    row.NextFireTime = trigger.GetNextFireTimeUtc()?.UtcTicks;
                    row.PrevFireTime = trigger.GetPreviousFireTimeUtc()?.UtcTicks;
                    candidates.Add(row);
                    candidates.Sort(CompareTriggerRows);
                    continue;
                }

                var limit = batchEnd.HasValue && batchEnd.Value < effectiveNoLaterThan
                    ? batchEnd.Value
                    : effectiveNoLaterThan;

                if (nextFireTime.Value > limit)
                {
                    break;
                }

                var jobKey = trigger.JobKey;
                var jobRow = FindJobRow(jobKey);

                if (jobRow is null)
                {
                    logger.LogWarning(
                        "Trigger {TriggerKey} references missing job {JobKey}; skipping.",
                        key, jobKey);
                    continue;
                }

                if (jobRow.IsNonConcurrent)
                {
                    if (!acquiredJobs.Add(jobKey) || IsJobBusy(jobKey))
                    {
                        excluded.Add(key);
                        continue;
                    }
                }

                var fireInstanceId = NextFiredTriggerId();

                trigger.FireInstanceId = fireInstanceId;
                UpdateTriggerState(key, StateAcquired);
                SaveFiredRow(row, trigger, jobRow, fireInstanceId, now, nextFireTime.Value, StateAcquired);

                if (!batchEnd.HasValue)
                {
                    var max = now > nextFireTime.Value ? now : nextFireTime.Value;
                    batchEnd = max + timeWindow;
                }

                acquired.Add(trigger);
            }

            return acquired;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task ReleaseAcquiredTrigger(
        IOperableTrigger trigger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        return RunAsync(() =>
        {
            var row = FindTriggerRow(trigger.Key);

            if (row is not null && row.TriggerState == StateAcquired)
            {
                UpdateTriggerState(trigger.Key, StateWaiting);
            }

            DeleteFiredRowsForTrigger(trigger.Key, trigger.FireInstanceId);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<TriggerFiredResult>> TriggersFired(
        IReadOnlyCollection<IOperableTrigger> triggers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(triggers);

        return RunAsync<IReadOnlyCollection<TriggerFiredResult>>(() =>
        {
            var results = new List<TriggerFiredResult>(triggers.Count);

            foreach (var trigger in triggers)
            {
                try
                {
                    results.Add(FireTrigger(trigger));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Fire of trigger {TriggerKey} failed.", trigger.Key);
                    results.Add(new TriggerFiredResult(ex));
                }
            }

            return results;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task TriggeredJobComplete(
        IOperableTrigger trigger,
        IJobDetail jobDetail,
        SchedulerInstruction triggerInstCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(jobDetail);

        return RunAsync(() =>
        {
            var jobRow = FindJobRow(jobDetail.Key);

            if (jobRow is not null)
            {
                if (jobDetail.PersistJobDataAfterExecution)
                {
                    var data = SerializeJobDataMap(jobDetail.JobDataMap);
                    fsql.Update<QrtzJobDetail>()
                        .Set(j => j.JobData, data)
                        .Where(j => j.SchedName == instanceName && j.JobName == jobRow.JobName && j.JobGroup == jobRow.JobGroup)
                        .ExecuteAffrows();
                }

                if (jobRow.IsNonConcurrent)
                {
                    UnblockJobTriggers(new JobKey(jobRow.JobName, jobRow.JobGroup));
                }
            }

            DeleteFiredRowsForTrigger(trigger.Key, trigger.FireInstanceId);

            var row = FindTriggerRow(trigger.Key);

            if (row is not null)
            {
                switch (triggerInstCode)
                {
                    case SchedulerInstruction.DeleteTrigger:
                        if (trigger.GetNextFireTimeUtc().HasValue)
                        {
                            RemoveTriggerCore(trigger.Key, removeOrphanedJob: true);
                            SignalSchedulingChange();
                        }
                        else
                        {
                            var current = FindTriggerRow(trigger.Key);

                            if (current is null || !current.NextFireTime.HasValue)
                            {
                                RemoveTriggerCore(trigger.Key, removeOrphanedJob: true);
                                SignalSchedulingChange();
                            }
                        }

                        break;

                    case SchedulerInstruction.SetTriggerComplete:
                        UpdateTriggerState(trigger.Key, StateComplete);
                        SignalSchedulingChange();
                        break;

                    case SchedulerInstruction.SetTriggerError:
                        UpdateTriggerState(trigger.Key, StateError);
                        SignalSchedulingChange();
                        break;

                    case SchedulerInstruction.SetAllJobTriggersError:
                        UpdateJobTriggerStates(new JobKey(row.JobName, row.JobGroup), StateError);
                        SignalSchedulingChange();
                        break;

                    case SchedulerInstruction.SetAllJobTriggersComplete:
                        UpdateJobTriggerStates(new JobKey(row.JobName, row.JobGroup), StateComplete);
                        SignalSchedulingChange();
                        break;

                    default:
                        if (!row.NextFireTime.HasValue)
                        {
                            RemoveTriggerCore(trigger.Key, removeOrphanedJob: true);
                        }

                        break;
                }
            }

            return true;
        }, cancellationToken);
    }

    // ---------- 核心实现 ----------

    private async Task<T> RunAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }
        finally
        {
            gate.Release();
        }
    }

    private string SchedName => instanceName;

    private static int CompareTriggerRows(QrtzTrigger left, QrtzTrigger right)
    {
        var byTime = Nullable.Compare(left.NextFireTime, right.NextFireTime);

        if (byTime != 0)
        {
            return byTime;
        }

        return (right.Priority ?? 5).CompareTo(left.Priority ?? 5);
    }

    private QrtzJobDetail? FindJobRow(JobKey key) =>
        fsql.Select<QrtzJobDetail>()
            .Where(j => j.SchedName == SchedName && j.JobName == key.Name && j.JobGroup == key.Group)
            .First();

    private List<QrtzJobDetail> FindJobRowsMatching(GroupMatcher<JobKey> matcher) =>
        fsql.Select<QrtzJobDetail>()
            .Where(j => j.SchedName == SchedName)
            .ToList()
            .Where(j => matcher.IsMatch(new JobKey(j.JobName, j.JobGroup)))
            .ToList();

    private QrtzTrigger? FindTriggerRow(TriggerKey key) =>
        fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.TriggerName == key.Name && t.TriggerGroup == key.Group)
            .First();

    private QrtzCalendar? FindCalendarRow(string name) =>
        fsql.Select<QrtzCalendar>()
            .Where(c => c.SchedName == SchedName && c.CalendarName == name)
            .First();

    private void StoreJobCore(IJobDetail job, bool replaceExisting)
    {
        var existing = FindJobRow(job.Key);

        if (existing is not null && !replaceExisting)
        {
            throw new ObjectAlreadyExistsException(job);
        }

        var row = ToJobEntity(job);
        fsql.Delete<QrtzJobDetail>()
            .Where(j => j.SchedName == SchedName && j.JobName == job.Key.Name && j.JobGroup == job.Key.Group)
            .ExecuteAffrows();
        fsql.Insert(row).ExecuteAffrows();
    }

    private bool RemoveJobCore(JobKey jobKey)
    {
        var jobRow = FindJobRow(jobKey);

        if (jobRow is null)
        {
            return false;
        }

        var triggers = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ToList();

        foreach (var trigger in triggers)
        {
            DeleteTriggerRow(trigger.SchedName, trigger.TriggerName, trigger.TriggerGroup, deleteFiredRows: true);
        }

        DeleteFiredRowsForJob(jobKey);
        fsql.Delete<QrtzJobDetail>()
            .Where(j => j.SchedName == SchedName && j.JobName == jobKey.Name && j.JobGroup == jobKey.Group)
            .ExecuteAffrows();

        NotifyJobDeleted(jobKey);
        return true;
    }

    private IJobDetail? RetrieveJobCore(JobKey jobKey)
    {
        var row = FindJobRow(jobKey);
        return row is null ? null : ToJobDetail(row);
    }

    private void StoreTriggerCore(
        IOperableTrigger newTrigger,
        bool replaceExisting,
        IJobDetail? knownJob,
        string initialState = StateWaiting,
        bool forceState = false)
    {
        var existing = FindTriggerRow(newTrigger.Key);

        if (existing is not null && !replaceExisting)
        {
            throw new ObjectAlreadyExistsException(newTrigger);
        }

        var state = initialState;

        if (!forceState)
        {
            if (IsTriggerGroupPausedCore(newTrigger.Key.Group))
            {
                if (state is StateWaiting or StateAcquired)
                {
                    state = StatePaused;
                }
            }
            else if (PausedGroupRowExists(AllGroupsPaused))
            {
                if (!PausedGroupRowExists(newTrigger.Key.Group))
                {
                    fsql.Insert(new QrtzPausedTriggerGroup
                    {
                        SchedName = SchedName,
                        TriggerGroup = newTrigger.Key.Group,
                    }).ExecuteAffrows();
                }

                if (state is StateWaiting or StateAcquired)
                {
                    state = StatePaused;
                }
            }
        }

        var job = knownJob ?? RetrieveJobCore(newTrigger.JobKey);

        if (job is null)
        {
            throw new JobPersistenceException(
                $"The job ({newTrigger.JobKey}) referenced by the trigger does not exist.");
        }

        if (job.ConcurrentExecutionDisallowed && IsJobBusy(job.Key))
        {
            state = state == StatePaused ? StatePausedBlocked : StateBlocked;
        }

        if (existing is not null && newTrigger.GetPreviousFireTimeUtc() is null)
        {
            var existingTrigger = ReadTrigger(existing);
            var previous = existingTrigger.GetPreviousFireTimeUtc();

            if (previous.HasValue)
            {
                newTrigger.SetPreviousFireTimeUtc(previous);
            }
        }

        SaveTrigger(newTrigger, state);
    }

    private bool RemoveTriggerCore(TriggerKey triggerKey, bool removeOrphanedJob)
    {
        var row = FindTriggerRow(triggerKey);

        if (row is null)
        {
            return false;
        }

        var jobKey = new JobKey(row.JobName, row.JobGroup);
        DeleteTriggerRow(row.SchedName, row.TriggerName, row.TriggerGroup, deleteFiredRows: true);

        if (removeOrphanedJob)
        {
            var job = FindJobRow(jobKey);

            if (job is not null && !job.IsDurable)
            {
                var remaining = fsql.Select<QrtzTrigger>()
                    .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
                    .Count();

                if (remaining == 0)
                {
                    DeleteFiredRowsForJob(jobKey);
                    fsql.Delete<QrtzJobDetail>()
                        .Where(j => j.SchedName == SchedName && j.JobName == jobKey.Name && j.JobGroup == jobKey.Group)
                        .ExecuteAffrows();
                    NotifyJobDeleted(jobKey);
                }
            }
        }

        return true;
    }

    private void DeleteTriggerRow(string schedName, string triggerName, string triggerGroup, bool deleteFiredRows)
    {
        fsql.Delete<QrtzSimpleTrigger>()
            .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
            .ExecuteAffrows();
        fsql.Delete<QrtzSimpropTrigger>()
            .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
            .ExecuteAffrows();
        fsql.Delete<QrtzCronTrigger>()
            .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
            .ExecuteAffrows();
        fsql.Delete<QrtzBlobTrigger>()
            .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
            .ExecuteAffrows();

        if (deleteFiredRows)
        {
            fsql.Delete<QrtzFiredTrigger>()
                .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
                .ExecuteAffrows();
        }

        fsql.Delete<QrtzTrigger>()
            .Where(x => x.SchedName == schedName && x.TriggerName == triggerName && x.TriggerGroup == triggerGroup)
            .ExecuteAffrows();
    }

    private void SaveTrigger(IOperableTrigger trigger, string state)
    {
        var row = ToTriggerEntity(trigger, state);
        var existing = FindTriggerRow(trigger.Key);

        if (existing is not null)
        {
            fsql.Delete<QrtzSimpleTrigger>()
                .Where(x => x.SchedName == SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                .ExecuteAffrows();
            fsql.Delete<QrtzSimpropTrigger>()
                .Where(x => x.SchedName == SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                .ExecuteAffrows();
            fsql.Delete<QrtzCronTrigger>()
                .Where(x => x.SchedName == SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                .ExecuteAffrows();
            fsql.Delete<QrtzBlobTrigger>()
                .Where(x => x.SchedName == SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                .ExecuteAffrows();
            fsql.Delete<QrtzTrigger>()
                .Where(x => x.SchedName == SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                .ExecuteAffrows();
        }

        fsql.Insert(row).ExecuteAffrows();
        InsertTriggerChild(row, trigger);
    }

    private void InsertTriggerChild(QrtzTrigger row, IOperableTrigger trigger)
    {
        switch (row.TriggerType)
        {
            case TriggerTypeSimple when trigger is ISimpleTrigger simple:
                fsql.Insert(new QrtzSimpleTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    RepeatCount = simple.RepeatCount,
                    RepeatInterval = (long)simple.RepeatInterval.TotalMilliseconds,
                    TimesTriggered = simple.TimesTriggered,
                }).ExecuteAffrows();
                break;

            case TriggerTypeCron when trigger is ICronTrigger cron:
                fsql.Insert(new QrtzCronTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    CronExpression = cron.CronExpressionString ?? string.Empty,
                    TimeZoneId = cron.TimeZone?.Id,
                }).ExecuteAffrows();
                break;

            case TriggerTypeCalendarInterval when trigger is ICalendarIntervalTrigger calendarInterval:
                fsql.Insert(new QrtzSimpropTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    StrProp1 = calendarInterval.RepeatIntervalUnit.ToString(),
                    IntProp1 = calendarInterval.RepeatInterval,
                    IntProp2 = calendarInterval.TimesTriggered,
                    BoolProp1 = calendarInterval.PreserveHourOfDayAcrossDaylightSavings,
                    BoolProp2 = calendarInterval.SkipDayIfHourDoesNotExist,
                    TimeZoneId = calendarInterval.TimeZone?.Id,
                }).ExecuteAffrows();
                break;

            case TriggerTypeDailyTimeInterval when trigger is IDailyTimeIntervalTrigger daily:
                fsql.Insert(new QrtzSimpropTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    StrProp1 = daily.RepeatIntervalUnit.ToString(),
                    StrProp2 = string.Join(",", daily.DaysOfWeek.Select(static d => ((int)d).ToString(CultureInfo.InvariantCulture))),
                    StrProp3 = string.Join(
                        ",",
                        daily.StartTimeOfDay.Hour,
                        daily.StartTimeOfDay.Minute,
                        daily.StartTimeOfDay.Second,
                        daily.EndTimeOfDay.Hour,
                        daily.EndTimeOfDay.Minute,
                        daily.EndTimeOfDay.Second),
                    IntProp1 = daily.RepeatInterval,
                    IntProp2 = daily.TimesTriggered,
                    LongProp1 = daily.RepeatCount,
                    TimeZoneId = daily.TimeZone?.Id,
                }).ExecuteAffrows();
                break;

            case TriggerTypeRecurrence when trigger is RecurrenceTriggerImpl recurrence:
                fsql.Insert(new QrtzSimpropTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    StrProp1 = recurrence.RecurrenceRule,
                    IntProp1 = recurrence.TimesTriggered,
                    TimeZoneId = recurrence.TimeZone?.Id,
                }).ExecuteAffrows();
                break;

            default:
                fsql.Insert(new QrtzBlobTrigger
                {
                    SchedName = row.SchedName,
                    TriggerName = row.TriggerName,
                    TriggerGroup = row.TriggerGroup,
                    BlobData = serializer.Serialize<IOperableTrigger>(trigger),
                }).ExecuteAffrows();
                break;
        }
    }

    private QrtzTrigger ToTriggerEntity(IOperableTrigger trigger, string state)
    {
        var row = new QrtzTrigger
        {
            SchedName = SchedName,
            TriggerName = trigger.Key.Name,
            TriggerGroup = trigger.Key.Group,
            JobName = trigger.JobKey.Name,
            JobGroup = trigger.JobKey.Group,
            Description = trigger.Description,
            NextFireTime = trigger.GetNextFireTimeUtc()?.UtcTicks,
            PrevFireTime = trigger.GetPreviousFireTimeUtc()?.UtcTicks,
            Priority = trigger.Priority,
            TriggerState = state,
            TriggerType = GetTriggerType(trigger),
            StartTime = trigger.StartTimeUtc.UtcTicks,
            EndTime = trigger.EndTimeUtc?.UtcTicks,
            CalendarName = trigger.CalendarName,
            MisfireInstr = trigger.MisfireInstruction,
            JobData = SerializeJobDataMap(trigger.JobDataMap),
        };

        if (trigger is AbstractTrigger abstractTrigger)
        {
            row.ExecutionGroup = abstractTrigger.ExecutionGroup;
            row.PreferredNode = abstractTrigger.PreferredNode;
            row.PreferredNodeAuto = abstractTrigger.IsPreferredNodeAuto;
        }

        return row;
    }

    private static string GetTriggerType(IOperableTrigger trigger) => trigger switch
    {
        SimpleTriggerImpl => TriggerTypeSimple,
        CronTriggerImpl => TriggerTypeCron,
        CalendarIntervalTriggerImpl => TriggerTypeCalendarInterval,
        DailyTimeIntervalTriggerImpl => TriggerTypeDailyTimeInterval,
        RecurrenceTriggerImpl => TriggerTypeRecurrence,
        _ => TriggerTypeBlob,
    };

    private IOperableTrigger ReadTrigger(QrtzTrigger row)
    {
        IOperableTrigger trigger;

        switch (row.TriggerType)
        {
            case TriggerTypeSimple:
            {
                var child = fsql.Select<QrtzSimpleTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                var simple = new SimpleTriggerImpl();
                FillCommonTrigger(simple, row);
                simple.RepeatCount = (int)child.RepeatCount;
                simple.RepeatInterval = TimeSpan.FromMilliseconds(child.RepeatInterval);
                simple.TimesTriggered = (int)child.TimesTriggered;
                trigger = simple;
                break;
            }

            case TriggerTypeCron:
            {
                var child = fsql.Select<QrtzCronTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                var cron = new CronTriggerImpl();
                FillCommonTrigger(cron, row);
                cron.CronExpressionString = child.CronExpression;
                cron.TimeZone = ResolveTimeZone(child.TimeZoneId);
                trigger = cron;
                break;
            }

            case TriggerTypeCalendarInterval:
            {
                var child = fsql.Select<QrtzSimpropTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                var interval = new CalendarIntervalTriggerImpl();
                FillCommonTrigger(interval, row);
                interval.RepeatIntervalUnit = ParseEnum<IntervalUnit>(child.StrProp1);
                interval.RepeatInterval = child.IntProp1 ?? 0;
                interval.TimesTriggered = child.IntProp2 ?? 0;
                interval.PreserveHourOfDayAcrossDaylightSavings = child.BoolProp1 ?? false;
                interval.SkipDayIfHourDoesNotExist = child.BoolProp2 ?? false;
                interval.TimeZone = ResolveTimeZone(child.TimeZoneId);
                trigger = interval;
                break;
            }

            case TriggerTypeDailyTimeInterval:
            {
                var child = fsql.Select<QrtzSimpropTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                var daily = new DailyTimeIntervalTriggerImpl();
                FillCommonTrigger(daily, row);
                daily.RepeatIntervalUnit = ParseEnum<IntervalUnit>(child.StrProp1);
                daily.RepeatInterval = child.IntProp1 ?? 0;
                daily.TimesTriggered = child.IntProp2 ?? 0;
                daily.RepeatCount = (int)(child.LongProp1 ?? 0);
                daily.TimeZone = ResolveTimeZone(child.TimeZoneId);

                if (!string.IsNullOrWhiteSpace(child.StrProp2))
                {
                    daily.DaysOfWeek = child.StrProp2
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(static value => (DayOfWeek)int.Parse(value, CultureInfo.InvariantCulture))
                        .ToList();
                }

                if (!string.IsNullOrWhiteSpace(child.StrProp3))
                {
                    var parts = child.StrProp3.Split(',');
                    if (parts.Length == 6)
                    {
                        daily.StartTimeOfDay = new TimeOfDay(
                            int.Parse(parts[0], CultureInfo.InvariantCulture),
                            int.Parse(parts[1], CultureInfo.InvariantCulture),
                            int.Parse(parts[2], CultureInfo.InvariantCulture));
                        daily.EndTimeOfDay = new TimeOfDay(
                            int.Parse(parts[3], CultureInfo.InvariantCulture),
                            int.Parse(parts[4], CultureInfo.InvariantCulture),
                            int.Parse(parts[5], CultureInfo.InvariantCulture));
                    }
                }

                trigger = daily;
                break;
            }

            case TriggerTypeRecurrence:
            {
                var child = fsql.Select<QrtzSimpropTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                var recurrence = new RecurrenceTriggerImpl();
                FillCommonTrigger(recurrence, row);
                recurrence.RecurrenceRule = child.StrProp1 ?? string.Empty;
                recurrence.TimesTriggered = child.IntProp1 ?? 0;
                recurrence.TimeZone = ResolveTimeZone(child.TimeZoneId);
                trigger = recurrence;
                break;
            }

            case TriggerTypeBlob:
            {
                var child = fsql.Select<QrtzBlobTrigger>()
                    .Where(x => x.SchedName == row.SchedName && x.TriggerName == row.TriggerName && x.TriggerGroup == row.TriggerGroup)
                    .First()
                    ?? throw MissingChild(row);

                trigger = child.BlobData is { Length: > 0 }
                    ? serializer.DeSerialize<IOperableTrigger>(child.BlobData)
                        ?? throw new JobPersistenceException($"Couldn't deserialize trigger '{row.TriggerName}'.")
                    : throw new JobPersistenceException($"Blob trigger '{row.TriggerName}' has no data.");

                trigger.SetNextFireTimeUtc(FromTicks(row.NextFireTime));
                trigger.SetPreviousFireTimeUtc(FromTicks(row.PrevFireTime));
                break;
            }

            default:
                throw new JobPersistenceException($"Unknown trigger type '{row.TriggerType}'.");
        }

        return trigger;
    }

    private static JobPersistenceException MissingChild(QrtzTrigger row) =>
        new($"Trigger '{row.TriggerName}' ({row.TriggerType}) is missing its extended properties row.");

    private void FillCommonTrigger(AbstractTrigger trigger, QrtzTrigger row)
    {
        trigger.Name = row.TriggerName;
        trigger.Group = row.TriggerGroup;
        trigger.JobName = row.JobName;
        trigger.JobGroup = row.JobGroup;
        trigger.Description = row.Description;
        trigger.CalendarName = row.CalendarName;
        trigger.JobDataMap = DeserializeJobDataMap(row.JobData);
        trigger.Priority = row.Priority ?? 5;
        trigger.StartTimeUtc = FromTicks(row.StartTime) ?? DateTimeOffset.UtcNow;
        trigger.EndTimeUtc = FromTicks(row.EndTime);

        if (row.MisfireInstr.HasValue)
        {
            trigger.MisfireInstruction = row.MisfireInstr.Value;
        }

        if (!string.IsNullOrEmpty(row.ExecutionGroup))
        {
            trigger.ExecutionGroup = row.ExecutionGroup;
        }

        if (!string.IsNullOrEmpty(row.PreferredNode))
        {
            trigger.PreferredNode = row.PreferredNode;
        }

        trigger.SetNextFireTimeUtc(FromTicks(row.NextFireTime));
        trigger.SetPreviousFireTimeUtc(FromTicks(row.PrevFireTime));
    }

    private static DateTimeOffset? FromTicks(long? ticks) =>
        ticks.HasValue && ticks.Value > 0
            ? new DateTimeOffset(ticks.Value, TimeSpan.Zero)
            : null;

    private static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private static TEnum ParseEnum<TEnum>(string? value) where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) ? parsed : default;

    private QrtzJobDetail ToJobEntity(IJobDetail job) => new()
    {
        SchedName = SchedName,
        JobName = job.Key.Name,
        JobGroup = job.Key.Group,
        Description = job.Description,
        JobClassName = job.JobType.AssemblyQualifiedName ?? job.JobType.FullName ?? job.JobType.Name,
        IsDurable = job.Durable,
        IsNonConcurrent = job.ConcurrentExecutionDisallowed,
        IsUpdateData = job.PersistJobDataAfterExecution,
        RequestsRecovery = job.RequestsRecovery,
        JobData = SerializeJobDataMap(job.JobDataMap),
    };

    private IJobDetail ToJobDetail(QrtzJobDetail row)
    {
        var type = LoadType(row.JobClassName);
        var builder = JobBuilder.Create(type)
            .WithIdentity(row.JobName, row.JobGroup)
            .StoreDurably(row.IsDurable)
            .RequestRecovery(row.RequestsRecovery)
            .PersistJobDataAfterExecution(row.IsUpdateData)
            .DisallowConcurrentExecution(row.IsNonConcurrent);

        if (!string.IsNullOrEmpty(row.Description))
        {
            builder = builder.WithDescription(row.Description);
        }

        var data = DeserializeJobDataMap(row.JobData);

        if (!data.IsEmpty)
        {
            builder = builder.UsingJobData(data);
        }

        return builder.Build();
    }

    private Type LoadType(string className)
    {
        var type = typeLoadHelper?.LoadType(className) ?? Type.GetType(className, throwOnError: false);

        if (type is null)
        {
            throw new JobPersistenceException($"Couldn't load job type '{className}'.");
        }

        return type;
    }

    private byte[]? SerializeJobDataMap(JobDataMap? data)
    {
        if (data is null || data.IsEmpty)
        {
            return null;
        }

        return serializer.Serialize(data);
    }

    private JobDataMap DeserializeJobDataMap(byte[]? data)
    {
        if (data is null || data.Length == 0)
        {
            return new JobDataMap();
        }

        return serializer.DeSerialize<JobDataMap>(data) ?? new JobDataMap();
    }

    // ---------- 暂停 / 恢复辅助 ----------

    private void PauseTriggerCore(TriggerKey key)
    {
        var row = FindTriggerRow(key);

        if (row is null)
        {
            return;
        }

        PauseRow(row);
    }

    private void PauseRow(QrtzTrigger row)
    {
        if (row.TriggerState == StateWaiting)
        {
            UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StatePaused);
        }
        else if (row.TriggerState == StateBlocked)
        {
            UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StatePausedBlocked);
        }
    }

    private void PauseJobCore(JobKey jobKey)
    {
        var rows = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ToList();

        foreach (var row in rows)
        {
            PauseRow(row);
        }
    }

    private void PauseGroupCore(string group)
    {
        if (!PausedGroupRowExists(group))
        {
            fsql.Insert(new QrtzPausedTriggerGroup
            {
                SchedName = SchedName,
                TriggerGroup = group,
            }).ExecuteAffrows();
        }

        var rows = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.TriggerGroup == group)
            .ToList();

        foreach (var row in rows)
        {
            PauseRow(row);
        }
    }

    private void ResumeTriggerCore(TriggerKey key, bool checkGroupPaused)
    {
        var row = FindTriggerRow(key);

        if (row is null || row.TriggerState is not (StatePaused or StatePausedBlocked))
        {
            return;
        }

        if (checkGroupPaused && IsTriggerGroupPausedCore(row.TriggerGroup))
        {
            return;
        }

        var jobKey = new JobKey(row.JobName, row.JobGroup);
        var job = FindJobRow(jobKey);
        var blocked = job is not null && job.IsNonConcurrent && IsJobBusy(jobKey);

        UpdateTriggerState(key, blocked ? StateBlocked : StateWaiting);

        if (!blocked)
        {
            ApplyMisfireIfNeeded(key);
        }
    }

    private void ResumeJobCore(JobKey jobKey)
    {
        var rows = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ToList();

        foreach (var row in rows)
        {
            ResumeTriggerCore(new TriggerKey(row.TriggerName, row.TriggerGroup), checkGroupPaused: true);
        }
    }

    private void UnblockJobTriggers(JobKey jobKey)
    {
        var rows = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ToList();

        foreach (var row in rows)
        {
            if (row.TriggerState == StateBlocked)
            {
                UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StateWaiting);
            }
            else if (row.TriggerState == StatePausedBlocked)
            {
                UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StatePaused);
            }
        }

        SignalSchedulingChange();
    }

    private bool PausedGroupRowExists(string group) =>
        fsql.Select<QrtzPausedTriggerGroup>()
            .Where(g => g.SchedName == SchedName && g.TriggerGroup == group)
            .Count() > 0;

    private bool IsTriggerGroupPausedCore(string group) =>
        fsql.Select<QrtzPausedTriggerGroup>()
            .Where(g => g.SchedName == SchedName && (g.TriggerGroup == group || g.TriggerGroup == AllGroupsPaused))
            .Count() > 0;

    private void DeletePausedGroupRow(string group)
    {
        fsql.Delete<QrtzPausedTriggerGroup>()
            .Where(g => g.SchedName == SchedName && g.TriggerGroup == group)
            .ExecuteAffrows();
    }

    private List<string> GetTriggerGroupNamesCore() =>
        fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName)
            .ToList()
            .Select(static t => t.TriggerGroup)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    // ---------- misfire / 触发 / 状态更新 ----------

    private enum MisfireOutcome
    {
        NotMisfired,
        Updated,
        Completed,
        Failed,
    }

    private void ApplyMisfireIfNeeded(TriggerKey key)
    {
        var row = FindTriggerRow(key);

        if (row is null || row.TriggerState != StateWaiting)
        {
            return;
        }

        var trigger = ReadTrigger(row);
        _ = ApplyMisfire(row, trigger);
    }

    private MisfireOutcome ApplyMisfire(QrtzTrigger row, IOperableTrigger trigger)
    {
        var now = DateTimeOffset.UtcNow;
        var nextFireTime = trigger.GetNextFireTimeUtc();

        if (!nextFireTime.HasValue)
        {
            return MisfireOutcome.NotMisfired;
        }

        if (nextFireTime.Value > now - options.MisfireThreshold)
        {
            return MisfireOutcome.NotMisfired;
        }

        if (trigger.MisfireInstruction == MisfireInstruction.IgnoreMisfirePolicy)
        {
            return MisfireOutcome.NotMisfired;
        }

        var calendar = row.CalendarName is null ? null : RetrieveCalendarCore(row.CalendarName);
        NotifyMisfired(trigger);

        try
        {
            trigger.UpdateAfterMisfire(calendar);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't apply misfire instruction for trigger {TriggerKey}.", trigger.Key);
            return MisfireOutcome.Failed;
        }

        var newNext = trigger.GetNextFireTimeUtc();

        if (!newNext.HasValue)
        {
            SaveTrigger(trigger, StateComplete);
            NotifyFinalized(trigger);
            return MisfireOutcome.Completed;
        }

        SaveTrigger(trigger, StateWaiting);
        return MisfireOutcome.Updated;
    }

    private TriggerFiredResult FireTrigger(IOperableTrigger input)
    {
        var row = FindTriggerRow(input.Key);

        if (row is null || row.TriggerState != StateAcquired)
        {
            return new TriggerFiredResult((TriggerFiredBundle?)null);
        }

        ICalendar? calendar = null;

        if (row.CalendarName is not null)
        {
            calendar = RetrieveCalendarCore(row.CalendarName);

            if (calendar is null)
            {
                logger.LogWarning(
                    "Trigger {TriggerKey} references calendar '{CalendarName}', which does not exist; fire skipped.",
                    input.Key, row.CalendarName);
                return new TriggerFiredResult((TriggerFiredBundle?)null);
            }
        }

        var jobRow = FindJobRow(input.JobKey);

        if (jobRow is null)
        {
            throw new JobPersistenceException($"Job '{input.JobKey}' for trigger '{input.Key}' does not exist.");
        }

        var jobDetail = ToJobDetail(jobRow);
        var stored = ReadTrigger(row);
        var previousFireTime = stored.GetPreviousFireTimeUtc();
        var scheduledFireTime = stored.GetNextFireTimeUtc();
        var fireTime = DateTimeOffset.UtcNow;

        stored.Triggered(calendar);
        input.Triggered(calendar);

        var nextFireTime = stored.GetNextFireTimeUtc();
        SaveTrigger(stored, nextFireTime.HasValue ? StateWaiting : StateComplete);

        var jobKey = jobRow.JobName is not null ? new JobKey(jobRow.JobName, jobRow.JobGroup) : input.JobKey;

        if (jobRow.IsNonConcurrent)
        {
            BlockJobTriggers(jobKey);
        }

        var entryId = input.FireInstanceId ?? stored.FireInstanceId ?? NextFiredTriggerId();
        input.FireInstanceId = entryId;

        RemoveFiredRow(entryId);
        fsql.Insert(new QrtzFiredTrigger
        {
            SchedName = SchedName,
            EntryId = entryId,
            TriggerName = row.TriggerName,
            TriggerGroup = row.TriggerGroup,
            InstanceName = instanceId,
            FiredTime = fireTime.UtcTicks,
            SchedTime = (scheduledFireTime ?? fireTime).UtcTicks,
            Priority = row.Priority ?? 5,
            State = StateExecuting,
            JobName = row.JobName,
            JobGroup = row.JobGroup,
            IsNonConcurrent = jobRow.IsNonConcurrent,
            RequestsRecovery = jobRow.RequestsRecovery,
            ExecutionGroup = row.ExecutionGroup,
        }).ExecuteAffrows();

        var bundle = new TriggerFiredBundle(
            jobDetail,
            input,
            calendar,
            false,
            fireTime,
            scheduledFireTime,
            previousFireTime,
            input.GetNextFireTimeUtc());

        return new TriggerFiredResult(bundle);
    }

    private void BlockJobTriggers(JobKey jobKey)
    {
        var rows = fsql.Select<QrtzTrigger>()
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ToList();

        foreach (var row in rows)
        {
            if (row.TriggerState == StateWaiting)
            {
                UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StateBlocked);
            }
            else if (row.TriggerState == StatePaused)
            {
                UpdateTriggerState(new TriggerKey(row.TriggerName, row.TriggerGroup), StatePausedBlocked);
            }
        }
    }

    private bool IsJobBusy(JobKey jobKey) =>
        fsql.Select<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName
                && f.JobName == jobKey.Name
                && f.JobGroup == jobKey.Group
                && (f.State == StateAcquired || f.State == StateExecuting))
            .Count() > 0;

    private bool IsTriggerExecuting(TriggerKey triggerKey) =>
        fsql.Select<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName
                && f.TriggerName == triggerKey.Name
                && f.TriggerGroup == triggerKey.Group
                && (f.State == StateAcquired || f.State == StateExecuting))
            .Count() > 0;

    private void UpdateTriggerState(TriggerKey key, string state)
    {
        fsql.Update<QrtzTrigger>()
            .Set(t => t.TriggerState, state)
            .Where(t => t.SchedName == SchedName && t.TriggerName == key.Name && t.TriggerGroup == key.Group)
            .ExecuteAffrows();
    }

    private void UpdateJobTriggerStates(JobKey jobKey, string state)
    {
        fsql.Update<QrtzTrigger>()
            .Set(t => t.TriggerState, state)
            .Where(t => t.SchedName == SchedName && t.JobName == jobKey.Name && t.JobGroup == jobKey.Group)
            .ExecuteAffrows();
    }

    private int ResetStateFromTo(string fromState, string toState) =>
        fsql.Update<QrtzTrigger>()
            .Set(t => t.TriggerState, toState)
            .Where(t => t.SchedName == SchedName && t.TriggerState == fromState)
            .ExecuteAffrows();

    // ---------- 日历 / fired / 调度器状态辅助 ----------

    private ICalendar? RetrieveCalendarCore(string name)
    {
        var row = FindCalendarRow(name);

        if (row is null || row.Calendar.Length == 0)
        {
            return null;
        }

        return serializer.DeSerialize<ICalendar>(row.Calendar);
    }

    private void SaveFiredRow(
        QrtzTrigger triggerRow,
        IOperableTrigger trigger,
        QrtzJobDetail jobRow,
        string entryId,
        DateTimeOffset firedTime,
        DateTimeOffset scheduledTime,
        string state)
    {
        RemoveFiredRow(entryId);
        fsql.Insert(new QrtzFiredTrigger
        {
            SchedName = SchedName,
            EntryId = entryId,
            TriggerName = triggerRow.TriggerName,
            TriggerGroup = triggerRow.TriggerGroup,
            InstanceName = instanceId,
            FiredTime = firedTime.UtcTicks,
            SchedTime = scheduledTime.UtcTicks,
            Priority = triggerRow.Priority ?? 5,
            State = state,
            JobName = jobRow.JobName,
            JobGroup = jobRow.JobGroup,
            IsNonConcurrent = jobRow.IsNonConcurrent,
            RequestsRecovery = jobRow.RequestsRecovery,
            ExecutionGroup = triggerRow.ExecutionGroup,
        }).ExecuteAffrows();
    }

    private void RemoveFiredRow(string entryId)
    {
        fsql.Delete<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName && f.EntryId == entryId)
            .ExecuteAffrows();
    }

    private void DeleteFiredRowsForTrigger(TriggerKey key, string? entryId)
    {
        if (!string.IsNullOrWhiteSpace(entryId))
        {
            RemoveFiredRow(entryId);
        }

        fsql.Delete<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName && f.TriggerName == key.Name && f.TriggerGroup == key.Group)
            .ExecuteAffrows();
    }

    private void DeleteFiredRowsForJob(JobKey jobKey)
    {
        fsql.Delete<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName && f.JobName == jobKey.Name && f.JobGroup == jobKey.Group)
            .ExecuteAffrows();
    }

    private void DeleteFiredRowsForScheduler()
    {
        fsql.Delete<QrtzFiredTrigger>()
            .Where(f => f.SchedName == SchedName)
            .ExecuteAffrows();
    }

    private void SaveSchedulerState(DateTimeOffset now)
    {
        fsql.Delete<QrtzSchedulerState>()
            .Where(s => s.SchedName == SchedName && s.InstanceName == instanceId)
            .ExecuteAffrows();
        fsql.Insert(new QrtzSchedulerState
        {
            SchedName = SchedName,
            InstanceName = instanceId,
            LastCheckinTime = now.UtcTicks,
            CheckinInterval = 10000,
        }).ExecuteAffrows();
    }

    private string NextFiredTriggerId() =>
        instanceId + "-" + Interlocked.Increment(ref firedTriggerCounter).ToString(CultureInfo.InvariantCulture);

    private static bool KeepsPauseOnReplace(IOperableTrigger trigger) =>
        trigger.GetType()
            .GetProperty("KeepsPauseOnReplace", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?.GetValue(trigger) is true;

    // ---------- signaler ----------

    private void NotifyMisfired(ITrigger trigger)
    {
        if (signaler is not null)
        {
            signaler.NotifyTriggerListenersMisfired(trigger, CancellationToken.None)
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }

    private void NotifyFinalized(ITrigger trigger)
    {
        if (signaler is not null)
        {
            signaler.NotifySchedulerListenersFinalized(trigger, CancellationToken.None)
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }

    private void NotifyJobDeleted(JobKey jobKey)
    {
        if (signaler is not null)
        {
            signaler.NotifySchedulerListenersJobDeleted(jobKey, CancellationToken.None)
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }

    private void SignalSchedulingChange()
    {
        signaler?.SignalSchedulingChange(null, CancellationToken.None);
    }
}
