using System.Globalization;

namespace AgentAtrium.Core.Domain;

/// <summary>One resolved, half-open working interval in UTC.</summary>
public readonly record struct SupervisorWorkInterval(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset at) => Start <= at && at < End;
}

/// <summary>The kind of a schedule boundary.</summary>
public enum SupervisorScheduleBoundaryKind
{
    Start = 0,
    Stop = 1
}

/// <summary>The next start or stop of a working-hours schedule.</summary>
public sealed record SupervisorScheduleBoundary(
    SupervisorScheduleBoundaryKind Kind,
    DateTimeOffset At);

/// <summary>
/// Pure, deterministic working-hours math. It has no EF or ASP.NET dependency and never reads the
/// clock; callers pass an instant, the persisted windows and the IANA time zone.
/// </summary>
/// <remarks>
/// <para>
/// Windows are local wall-clock intervals with an end-exclusive boundary. Overlapping and touching
/// windows are merged, so a project that runs 06:00-10:00 and 09:00-12:00 is active continuously
/// until 12:00 and has no artificial stop at 10:00.
/// </para>
/// <para>
/// Daylight-saving policy matches <see cref="AutonomyScheduleCalculator"/>: a local time that does
/// not exist is shifted forward by the gap, and an ambiguous local time resolves to the earlier
/// instant. The calculator resolves windows to instants first and then tests membership against
/// those merged intervals, so <see cref="IsActiveAt"/>, <see cref="NextStart"/> and
/// <see cref="NextStop"/> can never disagree about a transition day.
/// </para>
/// <para>
/// There is no overnight window in this phase: the validator rejects a window whose start is not
/// earlier than its end. The search horizon is ten local days, which is more than the weekly mask
/// needs and leaves room for a DST transition.
/// </para>
/// </remarks>
public static class SupervisorScheduleCalculator
{
    private const int DaysBefore = 1;
    private const int DaysAfter = 9;

    /// <summary>Whether <paramref name="now"/> is inside a configured window (end-exclusive).</summary>
    public static bool IsActiveAt(
        DateTimeOffset now,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId)
    {
        var timeZone = ResolveTimeZone(timeZoneId);
        var localDate = TimeZoneInfo.ConvertTime(now, timeZone).Date;
        var intervals = BuildIntervals(localDate.AddDays(-DaysBefore), localDate.AddDays(1), windows, timeZone);
        return intervals.Any(interval => interval.Contains(now));
    }

    /// <summary>
    /// The first instant strictly after <paramref name="now"/> at which an inactive schedule
    /// becomes active. Returns null when no window exists in the search horizon.
    /// </summary>
    public static DateTimeOffset? NextStart(
        DateTimeOffset now,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId)
    {
        var intervals = ResolveAround(now, windows, timeZoneId);
        return intervals
            .Where(interval => interval.Start > now)
            .Select(interval => (DateTimeOffset?)interval.Start)
            .FirstOrDefault();
    }

    /// <summary>
    /// The first instant strictly after <paramref name="now"/> at which the active schedule stops.
    /// If the schedule is inactive now, this is the end of the next active interval; it is the
    /// next moment a running loop would be paused. Returns null when no window exists.
    /// </summary>
    public static DateTimeOffset? NextStop(
        DateTimeOffset now,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId)
    {
        var intervals = ResolveAround(now, windows, timeZoneId);
        return intervals
            .Where(interval => interval.End > now)
            .Select(interval => (DateTimeOffset?)interval.End)
            .FirstOrDefault();
    }

    /// <summary>The nearest start or stop strictly after <paramref name="now"/>.</summary>
    public static SupervisorScheduleBoundary? NextBoundary(
        DateTimeOffset now,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId)
    {
        var intervals = ResolveAround(now, windows, timeZoneId);
        SupervisorScheduleBoundary? next = null;

        foreach (var interval in intervals)
        {
            if (interval.Start > now)
            {
                next = Earliest(next, new SupervisorScheduleBoundary(
                    SupervisorScheduleBoundaryKind.Start,
                    interval.Start));
            }

            if (interval.End > now)
            {
                next = Earliest(next, new SupervisorScheduleBoundary(
                    SupervisorScheduleBoundaryKind.Stop,
                    interval.End));
            }
        }

        return next;
    }

    /// <summary>
    /// Resolves the merged UTC intervals around <paramref name="now"/>. Public for diagnostics and
    /// tests; the intervals are half-open [Start, End).
    /// </summary>
    public static IReadOnlyList<SupervisorWorkInterval> ResolveAround(
        DateTimeOffset now,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        string timeZoneId)
    {
        var timeZone = ResolveTimeZone(timeZoneId);
        var localDate = TimeZoneInfo.ConvertTime(now, timeZone).Date;
        return BuildIntervals(
            localDate.AddDays(-DaysBefore),
            localDate.AddDays(DaysAfter),
            windows,
            timeZone);
    }

    /// <summary>
    /// Resolves one local wall-clock value to an instant with the shared DST policy. Exposed so the
    /// settings panel and tests can explain a boundary without duplicating the policy.
    /// </summary>
    public static DateTimeOffset ResolveLocal(DateTime local, string timeZoneId) =>
        AutonomyScheduleCalculator.ResolveLocal(local, ResolveTimeZone(timeZoneId));

    private static IReadOnlyList<SupervisorWorkInterval> BuildIntervals(
        DateTime startLocalDate,
        DateTime endLocalDateExclusive,
        IReadOnlyList<SupervisorWorkingWindow> windows,
        TimeZoneInfo timeZone)
    {
        if (windows.Count == 0)
        {
            return [];
        }

        var intervals = new List<SupervisorWorkInterval>(Math.Min(windows.Count * 8, 128));
        for (var date = startLocalDate.Date;
             date < endLocalDateExclusive.Date;
             date = date.AddDays(1))
        {
            foreach (var window in windows)
            {
                if (window is null ||
                    window.Days == SupervisorWeekday.None ||
                    (window.Days & ~SupervisorWeekday.EveryDay) != 0 ||
                    !SupervisorScheduleRules.TryGetTimes(window, out var startTime, out var endTime))
                {
                    // A persisted row that cannot be resolved is not treated as an empty
                    // schedule: the scheduler would otherwise pause a loop it cannot explain.
                    // The service catches this exception, logs it and leaves the loop untouched
                    // until a human repairs the row.
                    throw new ArgumentException(
                        "A working-hours window has an invalid day mask or time range.",
                        nameof(windows));
                }

                if (!window.Includes(date.DayOfWeek))
                {
                    continue;
                }

                var start = AutonomyScheduleCalculator.ResolveLocal(
                    date.Add(startTime.ToTimeSpan()),
                    timeZone);
                var end = AutonomyScheduleCalculator.ResolveLocal(
                    date.Add(endTime.ToTimeSpan()),
                    timeZone);

                if (end <= start)
                {
                    // A DST gap can collapse an entire window (for example 02:00-03:00 on the
                    // spring-forward day). It contributes no active time rather than a negative
                    // or inverted interval.
                    continue;
                }

                intervals.Add(new SupervisorWorkInterval(start, end));
            }
        }

        return Merge(intervals);
    }

    private static IReadOnlyList<SupervisorWorkInterval> Merge(
        IReadOnlyList<SupervisorWorkInterval> intervals)
    {
        if (intervals.Count == 0)
        {
            return [];
        }

        var ordered = intervals
            .OrderBy(interval => interval.Start)
            .ThenBy(interval => interval.End)
            .ToArray();

        var merged = new List<SupervisorWorkInterval>(ordered.Length);
        var current = ordered[0];
        for (var index = 1; index < ordered.Length; index++)
        {
            var candidate = ordered[index];
            if (candidate.Start <= current.End)
            {
                // Overlap or touch: the schedule is continuously active across the shared edge.
                // End is exclusive, so a window ending exactly when the next starts has no gap.
                if (candidate.End > current.End)
                {
                    current = current with { End = candidate.End };
                }

                continue;
            }

            merged.Add(current);
            current = candidate;
        }

        merged.Add(current);
        return merged;
    }

    private static SupervisorScheduleBoundary? Earliest(
        SupervisorScheduleBoundary? current,
        SupervisorScheduleBoundary candidate) =>
        current is null || candidate.At < current.At ? candidate : current;

    private static TimeZoneInfo ResolveTimeZone(string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId) ||
            timeZoneId.Length > SupervisorScheduleLimits.MaxTimeZoneIdLength)
        {
            throw new ArgumentException("A valid IANA timezone id is required.", nameof(timeZoneId));
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException exception)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Unknown timezone '{timeZoneId}'."),
                nameof(timeZoneId),
                exception);
        }
        catch (InvalidTimeZoneException exception)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Invalid timezone '{timeZoneId}'."),
                nameof(timeZoneId),
                exception);
        }
    }
}
