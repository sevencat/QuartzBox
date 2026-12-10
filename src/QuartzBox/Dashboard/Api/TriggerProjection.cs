namespace QuartzBox;

using System.Globalization;

using Quartz;
using Quartz.Spi;

/// <summary>把 Quartz 的触发器转成可读的描述与 DTO。</summary>
internal static class TriggerProjection
{
    /// <summary>把触发器转成列表项。</summary>
    /// <param name="trigger">触发器。</param>
    /// <param name="state">触发器状态。</param>
    /// <param name="pauseReason">暂停原因；没有传入时为空。</param>
    internal static ApiContracts.TriggerSummary ToSummary(ITrigger trigger, TriggerState state, PauseReason? pauseReason = null) =>
        new(
            trigger.Key.Name,
            trigger.Key.Group,
            trigger.JobKey.Name,
            trigger.JobKey.Group,
            ToTriggerTypeName(trigger),
            Describe(trigger),
            (trigger as ICronTrigger)?.CronExpressionString,
            state.ToString(),
            trigger.StartTimeUtc,
            trigger.EndTimeUtc,
            trigger.GetNextFireTimeUtc(),
            trigger.GetPreviousFireTimeUtc(),
            trigger.FinalFireTimeUtc,
            GetPriority(trigger),
            trigger.CalendarName,
            trigger.MisfireInstruction,
            trigger.Description,
            pauseReason);

    /// <summary>
    /// 展示用的触发器类型名。用户关心的是“逻辑类型”（Cron / Simple / …），
    /// 而不是 Quartz 的实现类名（<c>CronTriggerImpl</c>）。
    /// </summary>
    internal static string ToTriggerTypeName(ITrigger trigger) => trigger switch
    {
        ICronTrigger => "Cron",
        IDailyTimeIntervalTrigger => "DailyTimeInterval",
        ICalendarIntervalTrigger => "CalendarInterval",
        ISimpleTrigger => "Simple",
        _ => ToFriendlyTypeName(trigger.GetType().Name),
    };

    /// <summary>去掉实现类名里的 <c>Impl</c> 后缀。</summary>
    internal static string ToFriendlyTypeName(string typeName) =>
        typeName.EndsWith("Impl", StringComparison.Ordinal)
            ? typeName[..^"Impl".Length]
            : typeName;

    /// <summary>生成人类可读的调度描述。Quartz 3 没有官方实现，这里按触发器类型拼装。</summary>
    internal static string Describe(ITrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        return trigger switch
        {
            ICronTrigger cron => DescribeCron(cron),
            ISimpleTrigger simple => DescribeSimple(simple),
            ICalendarIntervalTrigger interval => DescribeCalendarInterval(interval),
            IDailyTimeIntervalTrigger daily => DescribeDailyTimeInterval(daily),
            _ => trigger.GetType().Name,
        };
    }

    /// <summary>取触发器优先级（接口上没有暴露，通过可变触发器读取）。</summary>
    internal static int GetPriority(ITrigger trigger) =>
        trigger is IMutableTrigger mutable ? mutable.Priority : 5;

    private static string DescribeCron(ICronTrigger cron)
    {
        var zone = cron.TimeZone?.Id;
        var expression = cron.CronExpressionString ?? "";
        return string.IsNullOrEmpty(zone) ? $"Cron: {expression}" : $"Cron: {expression} ({zone})";
    }

    private static string DescribeSimple(ISimpleTrigger simple)
    {
        var interval = FormatInterval(simple.RepeatInterval);

        // RepeatCount 是“重复次数”，总次数 = 重复次数 + 1；-1 表示无限。
        return simple.RepeatCount switch
        {
            -1 => $"Every {interval}, forever",
            0 => "Once",
            var count => $"Every {interval}, {count + 1} times",
        };
    }

    private static string DescribeCalendarInterval(ICalendarIntervalTrigger interval)
    {
        var unit = interval.RepeatIntervalUnit.ToString().ToLowerInvariant();
        var plural = interval.RepeatInterval == 1 ? unit : unit + "s";
        return $"Every {interval.RepeatInterval} {plural}";
    }

    private static string DescribeDailyTimeInterval(IDailyTimeIntervalTrigger daily)
    {
        var unit = daily.RepeatIntervalUnit.ToString().ToLowerInvariant();
        var plural = daily.RepeatInterval == 1 ? unit : unit + "s";
        var start = FormatTimeOfDay(daily.StartTimeOfDay);
        var end = FormatTimeOfDay(daily.EndTimeOfDay);
        var days = daily.DaysOfWeek.Count == 0
            ? "every day"
            : string.Join(", ", daily.DaysOfWeek.Select(day => day.ToString()[..3]));

        var repeats = daily.RepeatCount == -1 ? "forever" : $"{daily.RepeatCount + 1} times";
        return $"Every {daily.RepeatInterval} {plural} between {start} and {end} ({days}, {repeats})";
    }

    private static string FormatTimeOfDay(TimeOfDay time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:00}:{time.Minute:00}:{time.Second:00}");

    private static string FormatInterval(TimeSpan interval) => interval.TotalSeconds switch
    {
        < 60 and var seconds when Math.Abs(seconds % 1) < double.Epsilon => $"{seconds:0}s",
        < 3600 => $"{interval.TotalMinutes:0.##}m",
        < 86400 => $"{interval.TotalHours:0.##}h",
        _ => $"{interval.TotalDays:0.##}d",
    };
}
