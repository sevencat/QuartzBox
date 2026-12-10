namespace QuartzBox;

using Quartz;

/// <summary>
/// 前端的调度描述。只保留创建与重排触发器需要的最小字段；
/// <see cref="Kind"/> 决定读哪一组属性。
/// </summary>
/// <param name="Kind"><c>cron</c> / <c>simple</c> / <c>interval</c> / <c>daily</c> / <c>once</c>。</param>
/// <param name="Cron">cron 表达式（<c>kind=cron</c>）。</param>
/// <param name="TimeZone">时区 ID（可空）。</param>
/// <param name="IntervalSeconds">间隔秒数（<c>kind=simple</c>）。</param>
/// <param name="RepeatCount">重复次数（<c>simple</c>）；<c>-1</c> 表示无限。</param>
/// <param name="Interval">间隔数值（<c>kind=interval</c>/<c>daily</c>）。</param>
/// <param name="Unit">间隔单位：<c>second</c>/<c>minute</c>/<c>hour</c>/<c>day</c>/<c>week</c>/<c>month</c>/<c>year</c>。</param>
/// <param name="StartHour">每日起始小时（<c>kind=daily</c>）。</param>
/// <param name="StartMinute">每日起始分钟（<c>kind=daily</c>）。</param>
/// <param name="EndHour">每日结束小时（<c>kind=daily</c>）。</param>
/// <param name="EndMinute">每日结束分钟（<c>kind=daily</c>）。</param>
/// <param name="DaysOfWeek">生效的星期（<c>kind=daily</c>），取 <c>1</c>..<c>7</c> 或名称。</param>
/// <param name="RunAtUtc">一次性触发的时间（<c>kind=once</c>）。</param>
internal sealed record ScheduleSpec(
    string? Kind,
    string? Cron,
    string? TimeZone,
    int? IntervalSeconds,
    int? RepeatCount,
    int? Interval,
    string? Unit,
    int? StartHour,
    int? StartMinute,
    int? EndHour,
    int? EndMinute,
    IReadOnlyList<string>? DaysOfWeek,
    DateTimeOffset? RunAtUtc);

/// <summary>把 <see cref="ScheduleSpec"/> 转换成 Quartz 的 <see cref="IScheduleBuilder"/>。</summary>
internal static class TriggerScheduleBuilder
{
    /// <summary>
    /// 构建调度。失败时返回 <see langword="false"/>，并通过 <paramref name="error"/> 给出可读原因。
    /// </summary>
    /// <param name="spec">调度描述。</param>
    /// <param name="schedule">构建结果。</param>
    /// <param name="error">错误原因。</param>
    internal static bool TryBuild(ScheduleSpec? spec, out IScheduleBuilder schedule, out string? error)
    {
        schedule = null!;
        error = null;

        if (spec is null)
        {
            error = "Body field 'schedule' is required.";
            return false;
        }

        var kind = (spec.Kind ?? string.Empty).Trim().ToLowerInvariant();

        try
        {
            switch (kind)
            {
                case "cron":
                    if (string.IsNullOrWhiteSpace(spec.Cron))
                    {
                        error = "schedule.cron is required when kind is 'cron'.";
                        return false;
                    }

                    var cron = CronScheduleBuilder.CronSchedule(spec.Cron);

                    if (FindTimeZone(spec.TimeZone) is { } cronZone)
                    {
                        cron.InTimeZone(cronZone);
                    }

                    schedule = cron;
                    return true;

                case "simple":
                    var seconds = spec.IntervalSeconds ?? 60;
                    if (seconds < 0)
                    {
                        error = "schedule.intervalSeconds must not be negative.";
                        return false;
                    }

                    schedule = SimpleScheduleBuilder.Create()
                        .WithInterval(TimeSpan.FromSeconds(seconds))
                        .WithRepeatCount(spec.RepeatCount ?? -1);
                    return true;

                case "interval":
                    if (TryParseUnit(spec.Unit, out var intervalUnit, out var unitError) is false)
                    {
                        error = unitError;
                        return false;
                    }

                    var intervalBuilder = CalendarIntervalScheduleBuilder.Create()
                        .WithInterval(Math.Max(1, spec.Interval ?? 1), intervalUnit);

                    if (FindTimeZone(spec.TimeZone) is { } intervalZone)
                    {
                        intervalBuilder.InTimeZone(intervalZone);
                    }

                    schedule = intervalBuilder;
                    return true;

                case "daily":
                    if (TryParseUnit(spec.Unit, out var dailyUnit, out var dailyError) is false)
                    {
                        error = dailyError;
                        return false;
                    }

                    var daily = DailyTimeIntervalScheduleBuilder.Create()
                        .WithInterval(Math.Max(1, spec.Interval ?? 1), dailyUnit)
                        .StartingDailyAt(TimeOfDay.HourAndMinuteOfDay(spec.StartHour ?? 0, spec.StartMinute ?? 0))
                        .EndingDailyAt(TimeOfDay.HourAndMinuteOfDay(spec.EndHour ?? 23, spec.EndMinute ?? 59))
                        .WithRepeatCount(spec.RepeatCount ?? -1);

                    var days = ParseDays(spec.DaysOfWeek);
                    if (days.Count > 0)
                    {
                        daily.OnDaysOfTheWeek(days);
                    }

                    schedule = daily;
                    return true;

                case "once":
                    schedule = SimpleScheduleBuilder.Create().WithRepeatCount(0);
                    return true;

                default:
                    error = $"Unsupported schedule kind '{spec.Kind}'. Use cron, simple, interval, daily or once.";
                    return false;
            }
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>把一次性触发的时间应用为 StartAt；非一次性返回 <see langword="null"/>。</summary>
    internal static DateTimeOffset? GetStartAt(ScheduleSpec? spec) =>
        string.Equals(spec?.Kind, "once", StringComparison.OrdinalIgnoreCase) ? spec?.RunAtUtc : null;

    private static TimeZoneInfo? FindTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return TimeZoneInfo.FindSystemTimeZoneById(id);
    }

    private static bool TryParseUnit(string? unit, out IntervalUnit parsed, out string? error)
    {
        error = null;

        var normalized = (unit ?? "minute").Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "second":
            case "seconds":
                parsed = IntervalUnit.Second;
                return true;
            case "minute":
            case "minutes":
                parsed = IntervalUnit.Minute;
                return true;
            case "hour":
            case "hours":
                parsed = IntervalUnit.Hour;
                return true;
            case "day":
            case "days":
                parsed = IntervalUnit.Day;
                return true;
            case "week":
            case "weeks":
                parsed = IntervalUnit.Week;
                return true;
            case "month":
            case "months":
                parsed = IntervalUnit.Month;
                return true;
            case "year":
            case "years":
                parsed = IntervalUnit.Year;
                return true;
            default:
                parsed = IntervalUnit.Minute;
                error = $"Unsupported interval unit '{unit}'.";
                return false;
        }
    }

    private static IReadOnlyList<DayOfWeek> ParseDays(IReadOnlyList<string>? days)
    {
        if (days is not { Count: > 0 })
        {
            return Array.Empty<DayOfWeek>();
        }

        var result = new List<DayOfWeek>(days.Count);

        foreach (var day in days)
        {
            var trimmed = day.Trim();

            if (int.TryParse(trimmed, out var number) && number is >= 1 and <= 7)
            {
                // 1 = 周一 … 7 = 周日（与 ISO 一致，也是前端最容易展示的顺序）。
                result.Add(number == 7 ? DayOfWeek.Sunday : (DayOfWeek) number);
                continue;
            }

            if (Enum.TryParse<DayOfWeek>(trimmed, ignoreCase: true, out var parsed))
            {
                result.Add(parsed);
            }
        }

        return result;
    }
}
