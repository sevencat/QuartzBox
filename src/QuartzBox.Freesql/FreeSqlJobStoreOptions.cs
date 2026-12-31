namespace QuartzBox.Freesql;

/// <summary>
/// FreeSql 任务存储（Quartz <see cref="Quartz.Spi.IJobStore"/>）的配置。
/// </summary>
public sealed class FreeSqlJobStoreOptions
{
    private TimeSpan misfireThreshold = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 判定 misfire 的阈值，默认 5 秒（与 Quartz 的 RAMJobStore 一致）。
    /// 触发器的下次触发时间早于「当前时间 - 阈值」时按触发器的 misfire 策略处理。
    /// </summary>
    public TimeSpan MisfireThreshold
    {
        get => misfireThreshold;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "MisfireThreshold 必须大于 0。");
            }

            misfireThreshold = value;
        }
    }

    /// <summary>
    /// 预估释放并重新获取一个触发器所需的时间，默认 1 秒。
    /// </summary>
    public TimeSpan EstimatedTimeToReleaseAndAcquireTrigger { get; set; } = TimeSpan.FromSeconds(1);
}
