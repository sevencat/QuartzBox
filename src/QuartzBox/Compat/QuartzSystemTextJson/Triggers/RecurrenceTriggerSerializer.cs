#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System.Text.Json;

using Quartz.Util;

namespace Quartz.Triggers;

public sealed class RecurrenceTriggerSerializer : TriggerSerializer<IRecurrenceTrigger>
{
    public override string TriggerTypeForJson => "RecurrenceTrigger";

    public override IScheduleBuilder CreateScheduleBuilder(JsonElement jsonElement, JsonSerializerOptions options)
    {
        var recurrenceRule = jsonElement.GetProperty(options.GetPropertyName("RecurrenceRule")).GetString()!;
        var timeZone = jsonElement.GetProperty(options.GetPropertyName("TimeZone")).GetTimeZone();

        return RecurrenceScheduleBuilder.Create(recurrenceRule)
            .InTimeZone(timeZone);
    }

    protected override void SerializeFields(Utf8JsonWriter writer, IRecurrenceTrigger trigger, JsonSerializerOptions options)
    {
        writer.WriteString(options.GetPropertyName("RecurrenceRule"), trigger.RecurrenceRule);
        writer.WriteTimeZoneInfo(options.GetPropertyName("TimeZone"), trigger.TimeZone);
        writer.WriteNumber(options.GetPropertyName("TimesTriggered"), trigger.TimesTriggered);
    }

    protected override void DeserializeFields(IRecurrenceTrigger trigger, JsonElement jsonElement, JsonSerializerOptions options)
    {
        var timesTriggered = jsonElement.GetPropertyOrNull(options.GetPropertyName("TimesTriggered"))?.GetInt32();
        trigger.TimesTriggered = timesTriggered ?? 0;
    }
}
