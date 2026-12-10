#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
namespace Quartz;

internal sealed class CalendarConfiguration
{
    public CalendarConfiguration(
        string name,
        ICalendar calendar,
        bool replace,
        bool updateTriggers,
        string? optionsName = null)
    {
        Name = name;
        Calendar = calendar;
        Replace = replace;
        UpdateTriggers = updateTriggers;
        OptionsName = optionsName ?? "";
    }

    public string Name { get; }
    public ICalendar Calendar { get; }
    public bool Replace { get; }
    public bool UpdateTriggers { get; }
    public string OptionsName { get; }
}
