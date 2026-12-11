namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;
using Quartz.Impl.Calendar;
using Quartz.Impl.Matchers;

/// <summary>日历（Calendar）的只读端点。</summary>
internal static class QuartzBoxCalendarEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/calendars", (Delegate) ListAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Calendars");

        api.MapGet("/calendars/detail", (Delegate) DetailAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.CalendarDetail");
    }

    private static async Task<IResult> ListAsync(HttpContext http)
    {
        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var names = await scheduler.GetCalendarNames(http.RequestAborted).ConfigureAwait(false);

        // 一个日历可能被多个触发器引用；这里建一次索引，避免每个日历各扫一遍触发器。
        var usage = await BuildUsageIndexAsync(scheduler, http.RequestAborted).ConfigureAwait(false);

        var items = new List<ApiContracts.CalendarSummary>(names.Count);

        foreach (var name in names.OrderBy(static item => item, StringComparer.Ordinal))
        {
            var calendar = await scheduler.GetCalendar(name, http.RequestAborted).ConfigureAwait(false);
            if (calendar is null)
            {
                continue;
            }

            items.Add(new ApiContracts.CalendarSummary(
                name,
                TriggerProjection.ToFriendlyTypeName(calendar.GetType().Name),
                calendar.Description,
                usage.TryGetValue(name, out var triggers) ? triggers.Count : 0));
        }

        return Results.Json(items, QuartzBoxApiConventions.JsonOptions);
    }

    private static async Task<IResult> DetailAsync(HttpContext http)
    {
        var name = SchedulerQuery.TrimOrNull(http.Request.Query["name"]);
        if (name is null)
        {
            return QuartzBoxApiConventions.Invalid("Query parameter 'name' is required.");
        }

        var scheduler = await SchedulerQuery.GetSchedulerAsync(http, http.RequestAborted).ConfigureAwait(false);
        var calendar = await scheduler.GetCalendar(name, http.RequestAborted).ConfigureAwait(false);

        if (calendar is null)
        {
            return QuartzBoxApiConventions.NotFound("Calendar", name);
        }

        var usage = await BuildUsageIndexAsync(scheduler, http.RequestAborted).ConfigureAwait(false);
        var usedBy = usage.TryGetValue(name, out var triggers)
            ? triggers.Select(static key => $"{key.Group}.{key.Name}").ToArray()
            : [];

        var (kind, dates, weekdays, days, cron) = Describe(calendar);

        return Results.Json(
            new ApiContracts.CalendarDetailDto(
                name,
                TriggerProjection.ToFriendlyTypeName(calendar.GetType().Name),
                kind,
                calendar.Description,
                (calendar as BaseCalendar)?.TimeZone.Id,
                dates,
                weekdays,
                days,
                cron,
                usedBy),
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>把日历反解成可编辑字段，前端据此渲染表单。</summary>
    private static (string Kind, IReadOnlyList<string> Dates, IReadOnlyList<string> Weekdays, IReadOnlyList<int> Days, string? Cron)
        Describe(ICalendar calendar)
    {
        switch (calendar)
        {
            case HolidayCalendar holiday:
                return (
                    QuartzBoxCalendarMutationEndpoints.Kinds.Holiday,
                    [.. holiday.ExcludedDates.Order().Select(static date => date.ToString("yyyy-MM-dd"))],
                    [],
                    [],
                    null);

            case AnnualCalendar annual:
                return (
                    QuartzBoxCalendarMutationEndpoints.Kinds.Annual,
                    // 只比较月日，统一用 2000 年表示。
                    [.. annual.DaysExcluded.Order().Select(static date => date.ToString("MM-dd"))],
                    [],
                    [],
                    null);

            case WeeklyCalendar weekly:
                return (
                    QuartzBoxCalendarMutationEndpoints.Kinds.Weekly,
                    [],
                    [.. Enumerable.Range(0, 7)
                        .Where(index => weekly.DaysExcluded[index])
                        .Select(static index => ((DayOfWeek) index).ToString())],
                    [],
                    null);

            case MonthlyCalendar monthly:
                return (
                    QuartzBoxCalendarMutationEndpoints.Kinds.Monthly,
                    [],
                    [],
                    // DaysExcluded[0] 对应 1 号。
                    [.. Enumerable.Range(1, 31).Where(day => monthly.DaysExcluded[day - 1])],
                    null);

            case CronCalendar cron:
                return (
                    QuartzBoxCalendarMutationEndpoints.Kinds.Cron,
                    [],
                    [],
                    [],
                    cron.CronExpression.CronExpressionString);

            default:
                return (calendar.GetType().Name, [], [], [], null);
        }
    }

    private static async Task<Dictionary<string, List<TriggerKey>>> BuildUsageIndexAsync(
        IScheduler scheduler,
        CancellationToken cancellationToken)
    {
        var index = new Dictionary<string, List<TriggerKey>>(StringComparer.Ordinal);
        var keys = await scheduler
            .GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), cancellationToken)
            .ConfigureAwait(false);

        foreach (var key in keys)
        {
            var trigger = await scheduler.GetTrigger(key, cancellationToken).ConfigureAwait(false);
            if (trigger?.CalendarName is not { } calendarName)
            {
                continue;
            }

            if (!index.TryGetValue(calendarName, out var list))
            {
                list = [];
                index[calendarName] = list;
            }

            list.Add(key);
        }

        return index;
    }
}
