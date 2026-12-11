namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Calendar;
using Quartz.Impl.Matchers;

/// <summary>日历的写操作端点：新增/替换与删除。</summary>
/// <remarks>
/// 内置 5 种类型（Holiday / Annual / Weekly / Monthly / Cron）。保存前会统计受影响的触发器数量，
/// 删除时同样返回解绑数量，避免「改完不知道影响了谁」。
/// </remarks>
internal static class QuartzBoxCalendarMutationEndpoints
{
    /// <summary>支持的日历类型标识。</summary>
    internal static class Kinds
    {
        public const string Holiday = "holiday";
        public const string Annual = "annual";
        public const string Weekly = "weekly";
        public const string Monthly = "monthly";
        public const string Cron = "cron";
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapPost("/calendars", (Delegate) UpsertAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.CalendarUpsert");

        api.MapDelete("/calendars", (Delegate) DeleteAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Write)
            .WithName("QuartzBox.CalendarDelete");
    }

    private static async Task<IResult> UpsertAsync(HttpContext http, CalendarRequest request)
    {
        var cancellationToken = http.RequestAborted;

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return QuartzBoxApiConventions.Invalid("Body field 'name' is required.");
        }

        var name = request.Name.Trim();

        if (!TryBuild(request, out var calendar, out var buildError))
        {
            return QuartzBoxApiConventions.Invalid(buildError!);
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);
        var existed = await scheduler.GetCalendar(name, cancellationToken).ConfigureAwait(false);

        if (existed is not null && !request.Replace)
        {
            return QuartzBoxApiConventions.Conflict(
                $"Calendar '{name}' already exists. Send \"replace\": true to overwrite it.");
        }

        var affected = await CountTriggersAsync(scheduler, name, cancellationToken).ConfigureAwait(false);

        try
        {
            // updateTriggers=true：让绑定了该日历的触发器重新计算下次触发时间。
            await scheduler.AddCalendar(name, calendar, replace: request.Replace, updateTriggers: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchedulerException exception)
        {
            MutationSupport.Audit(http, "calendar.upsert", $"calendar:{name}", succeeded: false, exception.Message);
            return MutationSupport.MapSchedulerException(exception, $"calendar:{name}");
        }

        MutationSupport.Audit(http, "calendar.upsert", $"calendar:{name}", succeeded: true, calendar.GetType().Name);

        return Results.Json(
            new
            {
                name,
                calendarType = TriggerProjection.ToFriendlyTypeName(calendar.GetType().Name),
                created = existed is null,
                affectedTriggerCount = affected,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> DeleteAsync(HttpContext http)
    {
        var cancellationToken = http.RequestAborted;
        var name = SchedulerQuery.TrimOrNull(http.Request.Query["name"]);

        if (name is null)
        {
            return QuartzBoxApiConventions.Invalid("Query parameter 'name' is required.");
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, cancellationToken).ConfigureAwait(false);

        if (await scheduler.GetCalendar(name, cancellationToken).ConfigureAwait(false) is null)
        {
            return QuartzBoxApiConventions.NotFound("Calendar", name);
        }

        // 先数一遍：Quartz 不允许删除仍被触发器引用的日历，需要把数量告诉调用方。
        var affected = await CountTriggersAsync(scheduler, name, cancellationToken).ConfigureAwait(false);

        bool deleted;

        try
        {
            deleted = await scheduler.DeleteCalendar(name, cancellationToken).ConfigureAwait(false);
        }
        catch (JobPersistenceException exception)
        {
            MutationSupport.Audit(http, "calendar.delete", $"calendar:{name}", succeeded: false, exception.Message);

            return QuartzBoxApiConventions.Conflict(
                $"Calendar '{name}' is still used by {affected} trigger(s); unbind it from them first. "
                + "Quartz refuses to delete a referenced calendar.");
        }

        MutationSupport.Audit(http, "calendar.delete", $"calendar:{name}", deleted);

        return Results.Json(
            new { name, deleted, affectedTriggerCount = affected },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>统计绑定了指定日历的触发器数量。</summary>
    private static async Task<int> CountTriggersAsync(
        IScheduler scheduler,
        string calendarName,
        CancellationToken cancellationToken)
    {
        var keys = await scheduler
            .GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), cancellationToken)
            .ConfigureAwait(false);

        var count = 0;

        foreach (var key in keys)
        {
            var trigger = await scheduler.GetTrigger(key, cancellationToken).ConfigureAwait(false);

            if (trigger is not null && string.Equals(trigger.CalendarName, calendarName, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>按请求体构建日历对象。</summary>
    internal static bool TryBuild(CalendarRequest request, out ICalendar calendar, out string? error)
    {
        calendar = null!;
        error = null;

        var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
        var timeZone = ResolveTimeZone(request.TimeZone, out var timeZoneError);

        if (timeZoneError is not null)
        {
            error = timeZoneError;
            return false;
        }

        switch (kind)
        {
            case Kinds.Holiday:
                var holiday = new HolidayCalendar
                {
                    Description = request.Description,
                };

                if (timeZone is not null)
                {
                    holiday.TimeZone = timeZone;
                }

                foreach (var day in request.Dates ?? Array.Empty<string>())
                {
                    if (!DateTime.TryParse(day, out var parsed))
                    {
                        error = $"'{day}' is not a valid date.";
                        return false;
                    }

                    holiday.AddExcludedDate(parsed.Date);
                }

                calendar = holiday;
                return true;

            case Kinds.Annual:
                var annual = new AnnualCalendar
                {
                    Description = request.Description,
                };

                if (timeZone is not null)
                {
                    annual.TimeZone = timeZone;
                }

                foreach (var day in request.Dates ?? Array.Empty<string>())
                {
                    if (!DateTime.TryParse(day, out var parsed))
                    {
                        error = $"'{day}' is not a valid date.";
                        return false;
                    }

                    // AnnualCalendar 只比较月与日。
                    annual.SetDayExcluded(new DateTime(2000, parsed.Month, parsed.Day), exclude: true);
                }

                calendar = annual;
                return true;

            case Kinds.Weekly:
                var weekly = new WeeklyCalendar
                {
                    Description = request.Description,
                };

                if (timeZone is not null)
                {
                    weekly.TimeZone = timeZone;
                }

                foreach (var day in request.Weekdays ?? Array.Empty<string>())
                {
                    if (!TryParseDayOfWeek(day, out var weekday))
                    {
                        error = $"'{day}' is not a valid day of week.";
                        return false;
                    }

                    weekly.SetDayExcluded(weekday, exclude: true);
                }

                calendar = weekly;
                return true;

            case Kinds.Monthly:
                var monthly = new MonthlyCalendar
                {
                    Description = request.Description,
                };

                if (timeZone is not null)
                {
                    monthly.TimeZone = timeZone;
                }

                foreach (var day in request.Days ?? Array.Empty<int>())
                {
                    if (day is < 1 or > 31)
                    {
                        error = $"Day of month {day} is out of range 1..31.";
                        return false;
                    }

                    monthly.SetDayExcluded(day, exclude: true);
                }

                calendar = monthly;
                return true;

            case Kinds.Cron:
                if (string.IsNullOrWhiteSpace(request.Cron))
                {
                    error = "Body field 'cron' is required when kind is 'cron'.";
                    return false;
                }

                try
                {
                    // CronCalendar 没有 (expression, timeZone) 重载，基础日历传 null。
                    var cronCalendar = new CronCalendar(null, request.Cron, timeZone)
                    {
                        Description = request.Description,
                    };

                    calendar = cronCalendar;
                    return true;
                }
                catch (FormatException exception)
                {
                    error = exception.Message;
                    return false;
                }

            default:
                error = $"Unsupported calendar kind '{request.Kind}'. Use holiday, annual, weekly, monthly or cron.";
                return false;
        }
    }

    private static TimeZoneInfo? ResolveTimeZone(string? id, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            error = $"Unknown time zone '{id}'.";
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            error = $"Time zone '{id}' is invalid on this machine.";
            return null;
        }
    }

    private static bool TryParseDayOfWeek(string value, out DayOfWeek day)
    {
        day = DayOfWeek.Sunday;

        var trimmed = value.Trim();

        // 也接受 1..7（1 = 周一，与前端保持一致）。
        if (int.TryParse(trimmed, out var number) && number is >= 1 and <= 7)
        {
            day = number == 7 ? DayOfWeek.Sunday : (DayOfWeek) number;
            return true;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out day);
    }

    /// <summary>日历写入请求体。</summary>
    /// <param name="Name">日历名称。</param>
    /// <param name="Kind">类型：holiday / annual / weekly / monthly / cron。</param>
    /// <param name="Description">描述。</param>
    /// <param name="TimeZone">时区 ID；为空时用服务器本地时区。</param>
    /// <param name="Dates">排除的日期（holiday、annual）。</param>
    /// <param name="Weekdays">排除的星期（weekly）。</param>
    /// <param name="Days">排除的日（monthly）。</param>
    /// <param name="Cron">cron 表达式（cron）。</param>
    /// <param name="Replace">已存在时是否覆盖。</param>
    internal sealed record CalendarRequest(
        string? Name,
        string? Kind,
        string? Description,
        string? TimeZone,
        IReadOnlyList<string>? Dates,
        IReadOnlyList<string>? Weekdays,
        IReadOnlyList<int>? Days,
        string? Cron,
        bool Replace);
}
