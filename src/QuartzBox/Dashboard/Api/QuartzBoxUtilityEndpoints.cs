namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Quartz;

/// <summary>杂项只读端点：cron 预览、操作审计、时区列表。</summary>
internal static class QuartzBoxUtilityEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/cron/preview", (Delegate) CronPreviewAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.CronPreview");

        api.MapGet("/actions", (Delegate) ActionsAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Actions");

        api.MapGet("/events", (Delegate) EventsAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.Events");

        api.MapGet("/time-zones", (Delegate) TimeZonesAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.TimeZones");
    }

    /// <summary>
    /// 校验 cron 表达式并预览未来若干次触发。表达式非法时返回 400 并在 detail 里给出原因。
    /// </summary>
    private static IResult CronPreviewAsync(HttpContext http)
    {
        var expression = SchedulerQuery.TrimOrNull(http.Request.Query["expression"]);
        if (expression is null)
        {
            return QuartzBoxApiConventions.Invalid("Query parameter 'expression' is required.");
        }

        var count = Math.Clamp(SchedulerQuery.ParseInt(http.Request.Query["count"], 5), 1, 50);
        var timeZoneId = SchedulerQuery.TrimOrNull(http.Request.Query["timeZone"]);

        CronExpression cron;
        TimeZoneInfo? zone = null;

        try
        {
            cron = new CronExpression(expression);

            if (timeZoneId is not null)
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                cron.TimeZone = zone;
            }
        }
        catch (FormatException exception)
        {
            return QuartzBoxApiConventions.Invalid(exception.Message);
        }
        catch (TimeZoneNotFoundException)
        {
            return QuartzBoxApiConventions.Invalid($"Unknown time zone '{timeZoneId}'.");
        }
        catch (InvalidTimeZoneException)
        {
            return QuartzBoxApiConventions.Invalid($"Time zone '{timeZoneId}' is invalid on this machine.");
        }

        var times = new List<DateTimeOffset>(count);
        var cursor = cron.GetNextValidTimeAfter(DateTimeOffset.UtcNow);

        while (times.Count < count && cursor is { } current)
        {
            times.Add(current);
            cursor = cron.GetNextValidTimeAfter(current);
        }

        // 表达式合法但永不触发（例如 2 月 30 日）时返回空列表并标记 neverFires。
        return Results.Json(
            new
            {
                expression,
                timeZone = zone?.Id,
                fireTimes = times,
                neverFires = times.Count == 0,
            },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>最近的写操作审计（谁在什么时候改了什么）。</summary>
    private static IResult ActionsAsync(HttpContext http)
    {
        var store = http.RequestServices.GetService<IQuartzBoxAuditStore>();
        if (store is null)
        {
            return Results.Json(new { enabled = false, items = Array.Empty<QuartzBoxAuditEntry>() }, QuartzBoxApiConventions.JsonOptions);
        }

        var count = Math.Clamp(SchedulerQuery.ParseInt(http.Request.Query["count"], 100), 1, 250);

        return Results.Json(
            new { enabled = true, items = store.Recent(count) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>调度器生命周期与调度数据变更事件（来自内存环形缓冲）。</summary>
    private static IResult EventsAsync(HttpContext http)
    {
        var log = http.RequestServices.GetService<IQuartzBoxEventLog>();
        if (log is null)
        {
            return Results.Json(new { enabled = false, items = Array.Empty<QuartzBoxEvent>() }, QuartzBoxApiConventions.JsonOptions);
        }

        var count = Math.Clamp(SchedulerQuery.ParseInt(http.Request.Query["count"], 100), 1, 250);

        return Results.Json(
            new { enabled = true, items = log.Recent(count) },
            QuartzBoxApiConventions.JsonOptions);
    }

    /// <summary>
    /// 可用时区。浏览器一般用 IANA id，而 Windows 用另一套；这里返回本机 ID 与显示名。
    /// </summary>
    private static IResult TimeZonesAsync(HttpContext http)
    {
        var items = TimeZoneInfo.GetSystemTimeZones()
            .OrderBy(static zone => zone.BaseUtcOffset)
            .ThenBy(static zone => zone.Id, StringComparer.Ordinal)
            .Select(zone => new
            {
                id = zone.Id,
                displayName = zone.DisplayName,
                baseUtcOffsetMinutes = (int) zone.BaseUtcOffset.TotalMinutes,
                supportsDaylightSaving = zone.SupportsDaylightSavingTime,
            })
            .ToArray();

        return Results.Json(new { items, count = items.Length }, QuartzBoxApiConventions.JsonOptions);
    }
}
