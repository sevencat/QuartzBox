namespace QuartzBox.Freesql.Schema;

using FreeSql.DataAnnotations;

// 这些实体对应 Quartz.NET 3.22.9 的 AdoJobStore 表结构。
//
// 为什么字段名必须逐字对齐：Quartz 的 AdoJobStore 用硬编码 SQL 读写这些表
// （见 quartznet 仓库 src/Quartz/Impl/AdoJobStore/Common/DbProvider 与各 *Delegate），
// 列名、可空性、主键顺序都要一致，否则运行时报「列不存在」或读出错值。
//
// 类型说明：Quartz 脚本里写的是各库方言类型（NVARCHAR / BIGINT / BIT / BLOB / NUMERIC），
// 其余列在这里用对应的 CLR 类型表达，由 FreeSql 映射成目标库的类型。

/// <summary>QRTZ_JOB_DETAILS：任务定义。</summary>
[Table(Name = "QRTZ_JOB_DETAILS")]
[Index("IDX_QRTZ_J_REQ_RECOVERY", nameof(SchedName) + ", " + nameof(RequestsRecovery), false)]
[Index("IDX_QRTZ_J_G_N", nameof(SchedName) + ", " + nameof(JobGroup) + ", " + nameof(JobName), false)]
public sealed class QrtzJobDetail
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>JOB_NAME。</summary>
    [Column(Name = "JOB_NAME", StringLength = 150, IsPrimary = true)]
    public string JobName { get; set; } = string.Empty;

    /// <summary>JOB_GROUP。</summary>
    [Column(Name = "JOB_GROUP", StringLength = 150, IsPrimary = true)]
    public string JobGroup { get; set; } = string.Empty;

    /// <summary>DESCRIPTION。</summary>
    [Column(Name = "DESCRIPTION", StringLength = 250, IsNullable = true)]
    public string? Description { get; set; }

    /// <summary>JOB_CLASS_NAME。</summary>
    [Column(Name = "JOB_CLASS_NAME", StringLength = 250)]
    public string JobClassName { get; set; } = string.Empty;

    /// <summary>IS_DURABLE。</summary>
    [Column(Name = "IS_DURABLE")]
    public bool IsDurable { get; set; }

    /// <summary>IS_NONCONCURRENT。</summary>
    [Column(Name = "IS_NONCONCURRENT")]
    public bool IsNonConcurrent { get; set; }

    /// <summary>IS_UPDATE_DATA。</summary>
    [Column(Name = "IS_UPDATE_DATA")]
    public bool IsUpdateData { get; set; }

    /// <summary>REQUESTS_RECOVERY。</summary>
    [Column(Name = "REQUESTS_RECOVERY")]
    public bool RequestsRecovery { get; set; }

    /// <summary>JOB_DATA（序列化后的 JobDataMap）。</summary>
    [Column(Name = "JOB_DATA", IsNullable = true)]
    public byte[]? JobData { get; set; }
}

/// <summary>QRTZ_TRIGGERS：触发器定义。</summary>
[Table(Name = "QRTZ_TRIGGERS")]
[Index("IDX_QRTZ_T_J", nameof(SchedName) + ", " + nameof(JobName) + ", " + nameof(JobGroup), false)]
[Index("IDX_QRTZ_T_C", nameof(SchedName) + ", " + nameof(CalendarName), false)]
[Index("IDX_QRTZ_T_G_N", nameof(SchedName) + ", " + nameof(TriggerGroup) + ", " + nameof(TriggerName), false)]
[Index("IDX_QRTZ_T_NEXT_FIRE_TIME", nameof(SchedName) + ", " + nameof(NextFireTime), false)]
[Index("IDX_QRTZ_T_NFT_ST", nameof(SchedName) + ", " + nameof(TriggerState) + ", " + nameof(NextFireTime), false)]
public sealed class QrtzTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150, IsPrimary = true)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>JOB_NAME。</summary>
    [Column(Name = "JOB_NAME", StringLength = 150)]
    public string JobName { get; set; } = string.Empty;

    /// <summary>JOB_GROUP。</summary>
    [Column(Name = "JOB_GROUP", StringLength = 150)]
    public string JobGroup { get; set; } = string.Empty;

    /// <summary>DESCRIPTION。</summary>
    [Column(Name = "DESCRIPTION", StringLength = 250, IsNullable = true)]
    public string? Description { get; set; }

    /// <summary>NEXT_FIRE_TIME（UTC ticks）。</summary>
    [Column(Name = "NEXT_FIRE_TIME", IsNullable = true)]
    public long? NextFireTime { get; set; }

    /// <summary>PREV_FIRE_TIME（UTC ticks）。</summary>
    [Column(Name = "PREV_FIRE_TIME", IsNullable = true)]
    public long? PrevFireTime { get; set; }

    /// <summary>PRIORITY。</summary>
    [Column(Name = "PRIORITY", IsNullable = true)]
    public int? Priority { get; set; }

    /// <summary>TRIGGER_STATE（WAITING / ACQUIRED / …）。</summary>
    [Column(Name = "TRIGGER_STATE", StringLength = 16)]
    public string TriggerState { get; set; } = string.Empty;

    /// <summary>TRIGGER_TYPE（CRON / SIMPLE / …）。</summary>
    [Column(Name = "TRIGGER_TYPE", StringLength = 8)]
    public string TriggerType { get; set; } = string.Empty;

    /// <summary>START_TIME（UTC ticks）。</summary>
    [Column(Name = "START_TIME")]
    public long StartTime { get; set; }

    /// <summary>END_TIME（UTC ticks）。</summary>
    [Column(Name = "END_TIME", IsNullable = true)]
    public long? EndTime { get; set; }

    /// <summary>CALENDAR_NAME。</summary>
    [Column(Name = "CALENDAR_NAME", StringLength = 200, IsNullable = true)]
    public string? CalendarName { get; set; }

    /// <summary>MISFIRE_INSTR。</summary>
    [Column(Name = "MISFIRE_INSTR", IsNullable = true)]
    public int? MisfireInstr { get; set; }

    /// <summary>MISFIRE_ORIG_FIRE_TIME（UTC ticks）。</summary>
    /// <remarks>
    /// 官方脚本在 SQL Server / PostgreSQL / MySQL 上都写 <c>BIGINT</c>（SQLite 的 INTEGER 也是 64 位），
    /// 用 int 会溢出——UTC ticks 约 6.4e17，远超 int 上限。
    /// </remarks>
    [Column(Name = "MISFIRE_ORIG_FIRE_TIME", IsNullable = true)]
    public long? MisfireOrigFireTime { get; set; }

    /// <summary>EXECUTION_GROUP。</summary>
    [Column(Name = "EXECUTION_GROUP", StringLength = 200, IsNullable = true)]
    public string? ExecutionGroup { get; set; }

    /// <summary>PREFERRED_NODE。</summary>
    [Column(Name = "PREFERRED_NODE", StringLength = 200, IsNullable = true)]
    public string? PreferredNode { get; set; }

    /// <summary>PREFERRED_NODE_AUTO（默认 0）。</summary>
    [Column(Name = "PREFERRED_NODE_AUTO")]
    public bool PreferredNodeAuto { get; set; }

    /// <summary>JOB_DATA（触发器自带的 JobDataMap）。</summary>
    [Column(Name = "JOB_DATA", IsNullable = true)]
    public byte[]? JobData { get; set; }
}

/// <summary>QRTZ_SIMPLE_TRIGGERS：SimpleTrigger 的附加属性。</summary>
[Table(Name = "QRTZ_SIMPLE_TRIGGERS")]
public sealed class QrtzSimpleTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150, IsPrimary = true)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>REPEAT_COUNT。</summary>
    [Column(Name = "REPEAT_COUNT")]
    public long RepeatCount { get; set; }

    /// <summary>REPEAT_INTERVAL（毫秒）。</summary>
    [Column(Name = "REPEAT_INTERVAL")]
    public long RepeatInterval { get; set; }

    /// <summary>TIMES_TRIGGERED。</summary>
    [Column(Name = "TIMES_TRIGGERED")]
    public long TimesTriggered { get; set; }
}

/// <summary>QRTZ_SIMPROP_TRIGGERS：CalendarInterval / DailyTimeInterval 的附加属性。</summary>
[Table(Name = "QRTZ_SIMPROP_TRIGGERS")]
public sealed class QrtzSimpropTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150, IsPrimary = true)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>STR_PROP_1。</summary>
    [Column(Name = "STR_PROP_1", StringLength = 512, IsNullable = true)]
    public string? StrProp1 { get; set; }

    /// <summary>STR_PROP_2。</summary>
    [Column(Name = "STR_PROP_2", StringLength = 512, IsNullable = true)]
    public string? StrProp2 { get; set; }

    /// <summary>STR_PROP_3。</summary>
    [Column(Name = "STR_PROP_3", StringLength = 512, IsNullable = true)]
    public string? StrProp3 { get; set; }

    /// <summary>INT_PROP_1。</summary>
    [Column(Name = "INT_PROP_1", IsNullable = true)]
    public int? IntProp1 { get; set; }

    /// <summary>INT_PROP_2。</summary>
    [Column(Name = "INT_PROP_2", IsNullable = true)]
    public int? IntProp2 { get; set; }

    /// <summary>LONG_PROP_1。</summary>
    [Column(Name = "LONG_PROP_1", IsNullable = true)]
    public long? LongProp1 { get; set; }

    /// <summary>LONG_PROP_2。</summary>
    [Column(Name = "LONG_PROP_2", IsNullable = true)]
    public long? LongProp2 { get; set; }

    /// <summary>DEC_PROP_1。</summary>
    /// <remarks>精度对齐官方脚本的 <c>DECIMAL(13,4)</c>，否则默认精度会截断小数位。</remarks>
    [Column(Name = "DEC_PROP_1", Precision = 13, Scale = 4, IsNullable = true)]
    public decimal? DecProp1 { get; set; }

    /// <summary>DEC_PROP_2。</summary>
    [Column(Name = "DEC_PROP_2", Precision = 13, Scale = 4, IsNullable = true)]
    public decimal? DecProp2 { get; set; }

    /// <summary>BOOL_PROP_1。</summary>
    [Column(Name = "BOOL_PROP_1", IsNullable = true)]
    public bool? BoolProp1 { get; set; }

    /// <summary>BOOL_PROP_2。</summary>
    [Column(Name = "BOOL_PROP_2", IsNullable = true)]
    public bool? BoolProp2 { get; set; }

    /// <summary>TIME_ZONE_ID。</summary>
    [Column(Name = "TIME_ZONE_ID", StringLength = 80, IsNullable = true)]
    public string? TimeZoneId { get; set; }
}

/// <summary>QRTZ_CRON_TRIGGERS：CronTrigger 的附加属性。</summary>
[Table(Name = "QRTZ_CRON_TRIGGERS")]
public sealed class QrtzCronTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150, IsPrimary = true)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>CRON_EXPRESSION。</summary>
    [Column(Name = "CRON_EXPRESSION", StringLength = 250)]
    public string CronExpression { get; set; } = string.Empty;

    /// <summary>TIME_ZONE_ID。</summary>
    [Column(Name = "TIME_ZONE_ID", StringLength = 80, IsNullable = true)]
    public string? TimeZoneId { get; set; }
}

/// <summary>QRTZ_BLOB_TRIGGERS：自定义触发器的序列化数据。</summary>
[Table(Name = "QRTZ_BLOB_TRIGGERS")]
public sealed class QrtzBlobTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150, IsPrimary = true)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>BLOB_DATA。</summary>
    [Column(Name = "BLOB_DATA", IsNullable = true)]
    public byte[]? BlobData { get; set; }
}

/// <summary>QRTZ_CALENDARS：日历的序列化数据。</summary>
[Table(Name = "QRTZ_CALENDARS")]
public sealed class QrtzCalendar
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>CALENDAR_NAME。</summary>
    [Column(Name = "CALENDAR_NAME", StringLength = 200, IsPrimary = true)]
    public string CalendarName { get; set; } = string.Empty;

    /// <summary>CALENDAR（序列化后的日历）。</summary>
    [Column(Name = "CALENDAR")]
    public byte[] Calendar { get; set; } = [];
}

/// <summary>QRTZ_PAUSED_TRIGGER_GRPS：被暂停的触发器分组。</summary>
[Table(Name = "QRTZ_PAUSED_TRIGGER_GRPS")]
public sealed class QrtzPausedTriggerGroup
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150, IsPrimary = true)]
    public string TriggerGroup { get; set; } = string.Empty;
}

/// <summary>QRTZ_FIRED_TRIGGERS：正在执行的 firing（集群下用于故障恢复）。</summary>
[Table(Name = "QRTZ_FIRED_TRIGGERS")]
[Index("IDX_QRTZ_FT_INST_JOB_REQ_RCVRY", nameof(SchedName) + ", " + nameof(InstanceName) + ", " + nameof(RequestsRecovery), false)]
[Index("IDX_QRTZ_FT_J_G", nameof(SchedName) + ", " + nameof(JobName) + ", " + nameof(JobGroup), false)]
[Index("IDX_QRTZ_FT_T_G", nameof(SchedName) + ", " + nameof(TriggerName) + ", " + nameof(TriggerGroup), false)]
public sealed class QrtzFiredTrigger
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>ENTRY_ID。</summary>
    [Column(Name = "ENTRY_ID", StringLength = 140, IsPrimary = true)]
    public string EntryId { get; set; } = string.Empty;

    /// <summary>TRIGGER_NAME。</summary>
    [Column(Name = "TRIGGER_NAME", StringLength = 150)]
    public string TriggerName { get; set; } = string.Empty;

    /// <summary>TRIGGER_GROUP。</summary>
    [Column(Name = "TRIGGER_GROUP", StringLength = 150)]
    public string TriggerGroup { get; set; } = string.Empty;

    /// <summary>INSTANCE_NAME。</summary>
    [Column(Name = "INSTANCE_NAME", StringLength = 200)]
    public string InstanceName { get; set; } = string.Empty;

    /// <summary>FIRED_TIME（UTC ticks）。</summary>
    [Column(Name = "FIRED_TIME")]
    public long FiredTime { get; set; }

    /// <summary>SCHED_TIME（UTC ticks）。</summary>
    [Column(Name = "SCHED_TIME")]
    public long SchedTime { get; set; }

    /// <summary>PRIORITY。</summary>
    [Column(Name = "PRIORITY")]
    public int Priority { get; set; }

    /// <summary>STATE（ACQUIRED / EXECUTING / …）。</summary>
    [Column(Name = "STATE", StringLength = 16)]
    public string State { get; set; } = string.Empty;

    /// <summary>JOB_NAME。</summary>
    [Column(Name = "JOB_NAME", StringLength = 150, IsNullable = true)]
    public string? JobName { get; set; }

    /// <summary>JOB_GROUP。</summary>
    [Column(Name = "JOB_GROUP", StringLength = 150, IsNullable = true)]
    public string? JobGroup { get; set; }

    /// <summary>IS_NONCONCURRENT。</summary>
    [Column(Name = "IS_NONCONCURRENT", IsNullable = true)]
    public bool? IsNonConcurrent { get; set; }

    /// <summary>REQUESTS_RECOVERY。</summary>
    [Column(Name = "REQUESTS_RECOVERY", IsNullable = true)]
    public bool? RequestsRecovery { get; set; }

    /// <summary>EXECUTION_GROUP。</summary>
    [Column(Name = "EXECUTION_GROUP", StringLength = 200, IsNullable = true)]
    public string? ExecutionGroup { get; set; }
}

/// <summary>QRTZ_SCHEDULER_STATE：集群节点心跳。</summary>
[Table(Name = "QRTZ_SCHEDULER_STATE")]
public sealed class QrtzSchedulerState
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>INSTANCE_NAME。</summary>
    [Column(Name = "INSTANCE_NAME", StringLength = 200, IsPrimary = true)]
    public string InstanceName { get; set; } = string.Empty;

    /// <summary>LAST_CHECKIN_TIME（UTC ticks）。</summary>
    [Column(Name = "LAST_CHECKIN_TIME")]
    public long LastCheckinTime { get; set; }

    /// <summary>CHECKIN_INTERVAL（毫秒）。</summary>
    [Column(Name = "CHECKIN_INTERVAL")]
    public long CheckinInterval { get; set; }
}

/// <summary>QRTZ_LOCKS：行锁表（集群与并发控制）。</summary>
[Table(Name = "QRTZ_LOCKS")]
public sealed class QrtzLock
{
    /// <summary>SCHED_NAME。</summary>
    [Column(Name = "SCHED_NAME", StringLength = 120, IsPrimary = true)]
    public string SchedName { get; set; } = string.Empty;

    /// <summary>LOCK_NAME。</summary>
    [Column(Name = "LOCK_NAME", StringLength = 40, IsPrimary = true)]
    public string LockName { get; set; } = string.Empty;
}
