#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System.Text.Json;

using Quartz.Impl.Calendar;
using Quartz.Serialization.SystemTextJson;
using Quartz.Util;

namespace Quartz.Calendars;

internal sealed class CronCalendarSerializer : CalendarSerializer<CronCalendar>
{
    public override string CalendarTypeName => "CronCalendar";

    protected override CronCalendar Create(JsonElement jsonElement, JsonSerializerOptions options)
    {
        var cronExpression = jsonElement.GetProperty(options.GetPropertyName("CronExpressionString")).GetString();
        return new CronCalendar(cronExpression!);
    }

    protected override void SerializeFields(Utf8JsonWriter writer, CronCalendar calendar, JsonSerializerOptions options)
    {
        writer.WriteString(options.GetPropertyName("CronExpressionString"), calendar.CronExpression.CronExpressionString);
    }

    protected override void DeserializeFields(CronCalendar value, JsonElement jsonElement, JsonSerializerOptions options)
    {
    }
}
