using System.Globalization;
using System.Text.Json;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// A day-of-week mask for one supervisor working-hours window. The mask is stored inside the
/// project's <c>WindowsJson</c> payload; overlapping windows are allowed and merged by the
/// calculator.
/// </summary>
[Flags]
public enum SupervisorWeekday
{
    None = 0,
    Monday = 1 << 0,
    Tuesday = 1 << 1,
    Wednesday = 1 << 2,
    Thursday = 1 << 3,
    Friday = 1 << 4,
    Saturday = 1 << 5,
    Sunday = 1 << 6,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    EveryDay = Weekdays | Saturday | Sunday
}

/// <summary>Day-mask helpers shared by the calculator, the settings service and the UI.</summary>
public static class SupervisorWeekdays
{
    /// <summary>Monday-first display order used by the settings panel.</summary>
    public static readonly IReadOnlyList<SupervisorWeekday> Ordered =
    [
        SupervisorWeekday.Monday,
        SupervisorWeekday.Tuesday,
        SupervisorWeekday.Wednesday,
        SupervisorWeekday.Thursday,
        SupervisorWeekday.Friday,
        SupervisorWeekday.Saturday,
        SupervisorWeekday.Sunday
    ];

    public static SupervisorWeekday From(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => SupervisorWeekday.Monday,
        DayOfWeek.Tuesday => SupervisorWeekday.Tuesday,
        DayOfWeek.Wednesday => SupervisorWeekday.Wednesday,
        DayOfWeek.Thursday => SupervisorWeekday.Thursday,
        DayOfWeek.Friday => SupervisorWeekday.Friday,
        DayOfWeek.Saturday => SupervisorWeekday.Saturday,
        DayOfWeek.Sunday => SupervisorWeekday.Sunday,
        _ => SupervisorWeekday.None
    };

    public static bool Includes(SupervisorWeekday mask, DayOfWeek day) =>
        (mask & From(day)) != 0;
}

/// <summary>
/// One local working-hours window. <see cref="Start"/> and <see cref="End"/> are exact 24-hour
/// <c>HH:mm</c> wall-clock values in the schedule's IANA time zone. A window never crosses
/// midnight in this phase; <see cref="Start"/> must be earlier than <see cref="End"/>.
/// </summary>
public sealed record SupervisorWorkingWindow(
    SupervisorWeekday Days,
    string Start,
    string End)
{
    public bool Includes(DayOfWeek day) => SupervisorWeekdays.Includes(Days, day);
}

/// <summary>
/// One project's durable supervisor working hours. There is exactly one row per project. The
/// service only starts and pauses loops for scheduling (never cancels a run); a human pause/stop,
/// deployment drain, budget, repeated-failure or no-progress stop always wins.
/// </summary>
public sealed class ProjectSupervisorSchedule
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>When false the schedule is ignored and a schedule pause is released.</summary>
    public bool Enabled { get; set; }

    /// <summary>The IANA time zone used to interpret every local window.</summary>
    public string TimeZoneId { get; set; } = SupervisorScheduleLimits.DefaultTimeZoneId;

    /// <summary>
    /// The typed window list; this is the <c>WindowsJson</c> jsonb column. Multiple windows per
    /// day are allowed, and overlapping windows are merged by the calculator.
    /// </summary>
    public List<SupervisorWorkingWindow> Windows { get; set; } = [];

    /// <summary>
    /// At the end of a window the loop is paused so in-flight runs and reviews finish. A hard
    /// stop/cancel is not implemented in this phase; a false value is rejected by validation with
    /// <see cref="SupervisorScheduleError.HardStopNotSupported"/>.
    /// </summary>
    public bool FinishInProgress { get; set; } = true;

    /// <summary>
    /// A bounded human override. While this is in the future the schedule does not pause the loop,
    /// so a manual Start/Run now outside the configured hours can make progress.
    /// </summary>
    public DateTimeOffset? ManualOverrideUntil { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; set; } = SupervisorScheduleActors.System;

    public bool IsManualOverrideActive(DateTimeOffset now) =>
        ManualOverrideUntil is { } until && until > now;
}

/// <summary>The trusted audit actors written to the schedule row.</summary>
public static class SupervisorScheduleActors
{
    /// <summary>Written by the settings service when no account is available.</summary>
    public const string Human = "human";

    /// <summary>Written by internal callers that are not a human action.</summary>
    public const string System = "system";

    /// <summary>Written by the hosted working-hours scheduler.</summary>
    public const string Scheduler = "scheduler";
}

/// <summary>The bounded input and defaults shared by the settings UI and the validation rules.</summary>
public static class SupervisorScheduleLimits
{
    public const int MaxWindows = 14;
    public const string DefaultTimeZoneId = "Europe/Prague";
    public const int MaxTimeZoneIdLength = 100;

    /// <summary>A short curated list for the settings select; any valid IANA id is accepted.</summary>
    public static readonly IReadOnlyList<string> SuggestedTimeZoneIds =
    [
        "Europe/Prague",
        "Europe/Bratislava",
        "Europe/Berlin",
        "Europe/Vienna",
        "Europe/Warsaw",
        "Europe/London",
        "Europe/Paris",
        "Europe/Madrid",
        "Europe/Rome",
        "Europe/Amsterdam",
        "Europe/Brussels",
        "Europe/Budapest",
        "Europe/Bucharest",
        "Europe/Kyiv",
        "UTC",
        "America/New_York",
        "America/Chicago",
        "America/Denver",
        "America/Los_Angeles",
        "America/Sao_Paulo",
        "Asia/Tokyo",
        "Asia/Shanghai",
        "Asia/Singapore",
        "Asia/Kolkata",
        "Australia/Sydney",
        "Pacific/Auckland"
    ];
}

/// <summary>A typed validation failure for a working-hours save.</summary>
public enum SupervisorScheduleError
{
    None = 0,
    NoWindows,
    TooManyWindows,
    InvalidDayMask,
    InvalidStartTime,
    InvalidEndTime,
    StartNotBeforeEnd,
    InvalidTimeZone,
    HardStopNotSupported
}

/// <summary>The validated input persisted by the schedule store and the settings service.</summary>
public sealed record SupervisorScheduleUpdate(
    bool Enabled,
    string TimeZoneId,
    IReadOnlyList<SupervisorWorkingWindow> Windows,
    bool FinishInProgress = true);

/// <summary>The result of validating one working-hours update.</summary>
public sealed record SupervisorScheduleValidation(SupervisorScheduleError Error)
{
    public bool IsValid => Error == SupervisorScheduleError.None;
}

/// <summary>
/// Pure validation for the settings service. It never reads time or the database, so the UI,
/// HTTP caller and store share exactly the same rules.
/// </summary>
public static class SupervisorScheduleRules
{
    private static readonly SupervisorWeekday AllDays = SupervisorWeekday.EveryDay;

    public static SupervisorScheduleValidation Validate(SupervisorScheduleUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return Validate(
            update.Windows,
            update.TimeZoneId,
            update.FinishInProgress,
            update.Enabled);
    }

    public static SupervisorScheduleValidation Validate(
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId,
        bool finishInProgress,
        bool enabled)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (!finishInProgress)
        {
            // A hard stop/cancel is phase 2; accepting false would promise a kill switch that does
            // not exist. The typed error is surfaced by the settings service.
            return new(SupervisorScheduleError.HardStopNotSupported);
        }

        if (string.IsNullOrWhiteSpace(timeZoneId) ||
            timeZoneId.Length > SupervisorScheduleLimits.MaxTimeZoneIdLength)
        {
            return new(SupervisorScheduleError.InvalidTimeZone);
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return new(SupervisorScheduleError.InvalidTimeZone);
        }
        catch (InvalidTimeZoneException)
        {
            return new(SupervisorScheduleError.InvalidTimeZone);
        }

        if (windows.Count > SupervisorScheduleLimits.MaxWindows)
        {
            return new(SupervisorScheduleError.TooManyWindows);
        }

        if (enabled && windows.Count == 0)
        {
            return new(SupervisorScheduleError.NoWindows);
        }

        foreach (var window in windows)
        {
            if (window is null ||
                window.Days == SupervisorWeekday.None ||
                (window.Days & ~AllDays) != 0)
            {
                return new(SupervisorScheduleError.InvalidDayMask);
            }

            if (!TryParseTime(window.Start, out var start))
            {
                return new(SupervisorScheduleError.InvalidStartTime);
            }

            if (!TryParseTime(window.End, out var end))
            {
                return new(SupervisorScheduleError.InvalidEndTime);
            }

            if (start >= end)
            {
                // Equal is a zero-length window; end-before-start is an overnight window. Neither
                // is supported in this phase and both are rejected rather than silently shifted.
                return new(SupervisorScheduleError.StartNotBeforeEnd);
            }
        }

        return new(SupervisorScheduleError.None);
    }

    public static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(
            value,
            "HH:mm",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out time);

    /// <summary>Reads a persisted window defensively; an invalid value returns false.</summary>
    public static bool TryGetTimes(
        SupervisorWorkingWindow window,
        out TimeOnly start,
        out TimeOnly end)
    {
        start = default;
        end = default;
        return window is not null &&
            TryParseTime(window.Start, out start) &&
            TryParseTime(window.End, out end) &&
            start < end;
    }
}

/// <summary>The JSON settings shared by the EF value converter and the store's upsert.</summary>
public static class SupervisorScheduleJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
