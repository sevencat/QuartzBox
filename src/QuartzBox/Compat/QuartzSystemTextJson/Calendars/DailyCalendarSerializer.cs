#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System.Text.Json;

using Quartz.Impl.Calendar;
using Quartz.Serialization.SystemTextJson;
using Quartz.Util;

namespace Quartz.Calendars;

internal sealed class DailyCalendarSerializer : CalendarSerializer<DailyCalendar>
{
    public override string CalendarTypeName => "DailyCalendar";

    protected override DailyCalendar Create(JsonElement jsonElement, JsonSerializerOptions options)
    {
        var rangeStartingTime = jsonElement.GetProperty(options.GetPropertyName("RangeStartingTime")).GetString()!;
        var rangeEndingTime = jsonElement.GetProperty(options.GetPropertyName("RangeEndingTime")).GetString()!;
        return new DailyCalendar(rangeStartingTime, rangeEndingTime);
    }

    protected override void SerializeFields(Utf8JsonWriter writer, DailyCalendar calendar, JsonSerializerOptions options)
    {
        writer.WriteBoolean(options.GetPropertyName("InvertTimeRange"), calendar.InvertTimeRange);
        writer.WriteString(options.GetPropertyName("RangeStartingTime"), calendar.RangeStartingTime);
        writer.WriteString(options.GetPropertyName("RangeEndingTime"), calendar.RangeEndingTime);
    }

    protected override void DeserializeFields(DailyCalendar calendar, JsonElement jsonElement, JsonSerializerOptions options)
    {
        calendar.InvertTimeRange = jsonElement.GetProperty(options.GetPropertyName("InvertTimeRange")).GetBoolean();
    }
}
