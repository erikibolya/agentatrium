using AgentAtrium.Core.Domain;

namespace AgentAtrium.Web.Models;

/// <summary>
/// The persisted working-hours view. The next start/stop values are computed from the persisted
/// row at read time; the editable draft is <see cref="SupervisorScheduleInput"/>.
/// </summary>
public sealed record SupervisorScheduleView(
    bool HasRow,
    bool Enabled,
    string TimeZoneId,
    IReadOnlyList<SupervisorWorkingWindow> Windows,
    bool FinishInProgress,
    DateTimeOffset? ManualOverrideUntil,
    bool ManualOverrideActive,
    DateTimeOffset? NextStartAt,
    DateTimeOffset? NextStopAt,
    bool PausedBySchedule,
    string? UpdatedBy,
    DateTimeOffset? UpdatedAt)
{
    public static SupervisorScheduleView Empty { get; } = new(
        HasRow: false,
        Enabled: false,
        TimeZoneId: SupervisorScheduleLimits.DefaultTimeZoneId,
        Windows: [],
        FinishInProgress: true,
        ManualOverrideUntil: null,
        ManualOverrideActive: false,
        NextStartAt: null,
        NextStopAt: null,
        PausedBySchedule: false,
        UpdatedBy: null,
        UpdatedAt: null);
}

/// <summary>One editable window in the settings panel.</summary>
public sealed class SupervisorScheduleWindowInput
{
    public bool Monday { get; set; }
    public bool Tuesday { get; set; }
    public bool Wednesday { get; set; }
    public bool Thursday { get; set; }
    public bool Friday { get; set; }
    public bool Saturday { get; set; }
    public bool Sunday { get; set; }
    public string Start { get; set; } = "09:00";
    public string End { get; set; } = "17:00";

    public SupervisorWeekday ToMask()
    {
        var mask = SupervisorWeekday.None;
        if (Monday) mask |= SupervisorWeekday.Monday;
        if (Tuesday) mask |= SupervisorWeekday.Tuesday;
        if (Wednesday) mask |= SupervisorWeekday.Wednesday;
        if (Thursday) mask |= SupervisorWeekday.Thursday;
        if (Friday) mask |= SupervisorWeekday.Friday;
        if (Saturday) mask |= SupervisorWeekday.Saturday;
        if (Sunday) mask |= SupervisorWeekday.Sunday;
        return mask;
    }

    public SupervisorWorkingWindow ToWindow() => new(ToMask(), Start.Trim(), End.Trim());

    public static SupervisorScheduleWindowInput From(SupervisorWorkingWindow window) => new()
    {
        Monday = window.Days.HasFlag(SupervisorWeekday.Monday),
        Tuesday = window.Days.HasFlag(SupervisorWeekday.Tuesday),
        Wednesday = window.Days.HasFlag(SupervisorWeekday.Wednesday),
        Thursday = window.Days.HasFlag(SupervisorWeekday.Thursday),
        Friday = window.Days.HasFlag(SupervisorWeekday.Friday),
        Saturday = window.Days.HasFlag(SupervisorWeekday.Saturday),
        Sunday = window.Days.HasFlag(SupervisorWeekday.Sunday),
        Start = window.Start,
        End = window.End
    };

    /// <summary>A useful starting point for "Add window": Monday-Friday 09:00-17:00.</summary>
    public static SupervisorScheduleWindowInput Default() => new()
    {
        Monday = true,
        Tuesday = true,
        Wednesday = true,
        Thursday = true,
        Friday = true,
        Start = "09:00",
        End = "17:00"
    };
}

/// <summary>The mutable form model for the Working hours section.</summary>
public sealed class SupervisorScheduleInput
{
    public bool Enabled { get; set; }
    public string TimeZoneId { get; set; } = SupervisorScheduleLimits.DefaultTimeZoneId;
    public bool FinishInProgress { get; set; } = true;
    public List<SupervisorScheduleWindowInput> Windows { get; set; } = [];

    public SupervisorScheduleUpdate ToUpdate() =>
        new(
            Enabled,
            TimeZoneId.Trim(),
            Windows.Select(window => window.ToWindow()).ToArray(),
            FinishInProgress);

    public static SupervisorScheduleInput From(SupervisorScheduleView? view)
    {
        view ??= SupervisorScheduleView.Empty;
        return new SupervisorScheduleInput
        {
            Enabled = view.Enabled,
            TimeZoneId = view.TimeZoneId,
            FinishInProgress = view.FinishInProgress,
            Windows = view.Windows
                .Select(SupervisorScheduleWindowInput.From)
                .ToList()
        };
    }
}
