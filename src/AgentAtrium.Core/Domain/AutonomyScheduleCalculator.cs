using System.Globalization;

namespace AgentAtrium.Core.Domain;

/// <summary>One resolved occurrence of an autonomy schedule.</summary>
public sealed record AutonomyOccurrence(Guid ScheduleId, DateTimeOffset StartAt, string Key)
{
    public DateTimeOffset StartAtUtc => StartAt.ToUniversalTime();
}

/// <summary>
/// Pure, deterministic occurrence math for autonomy schedules. It has no EF or ASP.NET
/// dependency; callers pass a plain <see cref="AutonomySchedule"/> and an explicit window.
/// </summary>
/// <remarks>
/// <para>
/// The occurrence window is half-open: an occurrence is included when
/// <c>fromUtc &lt;= start &lt; untilUtc</c> and it is also before the schedule's <c>EndAt</c>.
/// </para>
/// <para>
/// Daily and weekly schedules are resolved in the schedule's IANA timezone at the local time of
/// day of <see cref="AutonomySchedule.StartAt"/>. Two daylight-saving cases have a fixed policy:
/// a local time that does not exist is shifted forward by the gap (02:30 becomes 03:30), and a
/// local time that happens twice resolves to the first, earlier instant. Interval schedules count
/// elapsed minutes from the start instant, so they are unaffected by wall-clock changes.
/// </para>
/// </remarks>
public static class AutonomyScheduleCalculator
{
    /// <summary>The stable key for one schedule occurrence. It is safe to persist more than once.</summary>
    public static string OccurrenceKey(Guid scheduleId, DateTimeOffset occurrenceStart) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"autonomy:{scheduleId:N}:{occurrenceStart.UtcTicks:D19}");

    /// <summary>
    /// Resolves every occurrence in the half-open window. The result is capped at
    /// <paramref name="maxOccurrences"/>; the same schedule and window always produce the same
    /// occurrences and keys.
    /// </summary>
    public static IReadOnlyList<AutonomyOccurrence> Resolve(
        AutonomySchedule schedule,
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        int maxOccurrences)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        if (maxOccurrences <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxOccurrences),
                maxOccurrences,
                "The occurrence cap must be greater than zero.");
        }

        if (untilUtc <= fromUtc)
        {
            throw new ArgumentException(
                "The occurrence window must end after it starts.",
                nameof(untilUtc));
        }

        var timeZone = ResolveTimeZone(schedule);

        if (schedule.EndAt is { } scheduleEnd && scheduleEnd <= schedule.StartAt)
        {
            throw new ArgumentException(
                "The schedule end must be after its start.",
                nameof(schedule));
        }

        var windowEnd = untilUtc;
        if (schedule.EndAt is { } end && end < windowEnd)
        {
            windowEnd = end;
        }

        if (windowEnd <= fromUtc || schedule.StartAt >= windowEnd)
        {
            return [];
        }

        return schedule.Recurrence switch
        {
            AutonomyRecurrence.OneOff => ResolveOneOff(schedule, fromUtc, windowEnd),
            AutonomyRecurrence.Daily or AutonomyRecurrence.Weekly =>
                ResolveCalendar(schedule, timeZone, fromUtc, windowEnd, maxOccurrences),
            AutonomyRecurrence.Interval =>
                ResolveInterval(schedule, fromUtc, windowEnd, maxOccurrences),
            _ => throw new ArgumentOutOfRangeException(
                nameof(schedule),
                schedule.Recurrence,
                "Unknown autonomy recurrence.")
        };
    }

    /// <summary>Validates the schedule's static shape without resolving occurrences.</summary>
    public static void Validate(AutonomySchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        if (schedule.EndAt is { } end && end <= schedule.StartAt)
        {
            throw new ArgumentException(
                "The schedule end must be after its start.",
                nameof(schedule));
        }

        ResolveTimeZone(schedule);

        switch (schedule.Recurrence)
        {
            case AutonomyRecurrence.OneOff:
            case AutonomyRecurrence.Daily:
                return;
            case AutonomyRecurrence.Weekly:
                if (schedule.DaysOfWeek == AutonomyWeekday.None)
                {
                    throw new ArgumentException(
                        "A weekly schedule must select at least one weekday.",
                        nameof(schedule));
                }

                return;
            case AutonomyRecurrence.Interval:
                if (schedule.IntervalMinutes is null or <= 0)
                {
                    throw new ArgumentException(
                        "An interval schedule requires a positive interval in minutes.",
                        nameof(schedule));
                }

                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(schedule),
                    schedule.Recurrence,
                    "Unknown autonomy recurrence.");
        }
    }

    private static IReadOnlyList<AutonomyOccurrence> ResolveOneOff(
        AutonomySchedule schedule,
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc)
    {
        var start = schedule.StartAt.ToUniversalTime();
        if (start < fromUtc.ToUniversalTime() || start >= untilUtc.ToUniversalTime())
        {
            return [];
        }

        return [new AutonomyOccurrence(schedule.Id, start, OccurrenceKey(schedule.Id, start))];
    }

    private static IReadOnlyList<AutonomyOccurrence> ResolveCalendar(
        AutonomySchedule schedule,
        TimeZoneInfo timeZone,
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        int maxOccurrences)
    {
        if (schedule.Recurrence == AutonomyRecurrence.Weekly
            && schedule.DaysOfWeek == AutonomyWeekday.None)
        {
            throw new ArgumentException(
                "A weekly schedule must select at least one weekday.",
                nameof(schedule));
        }

        var startLocal = TimeZoneInfo.ConvertTime(schedule.StartAt, timeZone);
        var localTimeOfDay = startLocal.TimeOfDay;
        var lastLocalDate = TimeZoneInfo.ConvertTime(untilUtc, timeZone).Date;
        var startUtc = schedule.StartAt.ToUniversalTime();
        var from = fromUtc.ToUniversalTime();
        var until = untilUtc.ToUniversalTime();
        var occurrences = new List<AutonomyOccurrence>(Math.Min(maxOccurrences, 32));

        for (var date = startLocal.Date; date <= lastLocalDate; date = date.AddDays(1))
        {
            if (schedule.Recurrence == AutonomyRecurrence.Weekly
                && !Includes(schedule.DaysOfWeek, date.DayOfWeek))
            {
                continue;
            }

            var occurrence = ResolveLocal(date.Add(localTimeOfDay), timeZone);
            if (occurrence < startUtc)
            {
                continue;
            }

            if (occurrence >= until)
            {
                break;
            }

            if (occurrence < from)
            {
                continue;
            }

            occurrences.Add(
                new AutonomyOccurrence(
                    schedule.Id,
                    occurrence,
                    OccurrenceKey(schedule.Id, occurrence)));

            if (occurrences.Count == maxOccurrences)
            {
                break;
            }
        }

        return occurrences;
    }

    private static IReadOnlyList<AutonomyOccurrence> ResolveInterval(
        AutonomySchedule schedule,
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        int maxOccurrences)
    {
        var interval = schedule.IntervalMinutes;
        if (interval is null or <= 0)
        {
            throw new ArgumentException(
                "An interval schedule requires a positive interval in minutes.",
                nameof(schedule));
        }

        var start = schedule.StartAt.ToUniversalTime();
        var from = fromUtc.ToUniversalTime();
        var until = untilUtc.ToUniversalTime();
        var step = TimeSpan.FromMinutes(interval.Value);

        var occurrence = start;
        if (from > start)
        {
            var elapsed = from - start;
            var steps = (long)Math.Floor(elapsed.Ticks / (double)step.Ticks);
            occurrence = start.AddTicks(steps * step.Ticks);
            while (occurrence < from)
            {
                occurrence = occurrence.Add(step);
            }
        }

        var occurrences = new List<AutonomyOccurrence>(Math.Min(maxOccurrences, 32));
        while (occurrence < until && occurrences.Count < maxOccurrences)
        {
            occurrences.Add(
                new AutonomyOccurrence(
                    schedule.Id,
                    occurrence,
                    OccurrenceKey(schedule.Id, occurrence)));
            occurrence = occurrence.Add(step);
        }

        return occurrences;
    }

    /// <summary>
    /// Resolves a wall-clock value entered in an IANA timezone to an instant. The same DST policy
    /// as the occurrence resolver applies: a nonexistent value moves forward by the gap, an
    /// ambiguous value takes the earlier instant.
    /// </summary>
    public static DateTimeOffset ResolveLocal(DateTime local, string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            throw new ArgumentException("A timezone id is required.", nameof(timeZoneId));
        }

        return ResolveLocal(local, FindTimeZone(timeZoneId));
    }

    /// <summary>
    /// Resolves a local wall-clock value in a timezone. A nonexistent value moves forward by the
    /// daylight-saving gap; an ambiguous value takes the earliest matching instant.
    /// </summary>
    internal static DateTimeOffset ResolveLocal(DateTime local, TimeZoneInfo timeZone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

        if (timeZone.IsInvalidTime(unspecified))
        {
            // The gap between the offsets on either side of the transition is exactly the amount
            // the wall clock skipped, so shifting by it lands on the first valid local time.
            var before = timeZone.GetUtcOffset(unspecified.AddDays(-1));
            var after = timeZone.GetUtcOffset(unspecified.AddDays(1));
            var gap = after - before;
            if (gap <= TimeSpan.Zero)
            {
                gap = TimeSpan.FromHours(1);
            }

            unspecified = unspecified.Add(gap);
            while (timeZone.IsInvalidTime(unspecified))
            {
                unspecified = unspecified.AddMinutes(1);
            }
        }

        if (timeZone.IsAmbiguousTime(unspecified))
        {
            // The largest offset produces the earlier UTC instant, which is the first of the two
            // wall-clock readings. This is the documented, deterministic choice.
            var offset = timeZone.GetAmbiguousTimeOffsets(unspecified).Max();
            return new DateTimeOffset(unspecified, offset).ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, timeZone), TimeSpan.Zero);
    }

    private static TimeZoneInfo ResolveTimeZone(AutonomySchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.TimeZoneId))
        {
            throw new ArgumentException("The schedule requires an IANA timezone id.", nameof(schedule));
        }

        try
        {
            return FindTimeZone(schedule.TimeZoneId);
        }
        catch (ArgumentException exception)
        {
            // The occurrence resolver reports every schedule-level validation failure against the
            // schedule argument. The standalone ResolveLocal(local, timeZoneId) overload keeps the
            // timezone id as its argument name for callers that only pass the id.
            throw new ArgumentException(exception.Message, nameof(schedule), exception);
        }
    }

    private static TimeZoneInfo FindTimeZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException exception)
        {
            throw new ArgumentException(
                $"Unknown timezone '{timeZoneId}'.",
                nameof(timeZoneId),
                exception);
        }
        catch (InvalidTimeZoneException exception)
        {
            throw new ArgumentException(
                $"Invalid timezone '{timeZoneId}'.",
                nameof(timeZoneId),
                exception);
        }
    }

    private static bool Includes(AutonomyWeekday days, DayOfWeek day) =>
        (days & ToWeekday(day)) != 0;

    private static AutonomyWeekday ToWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => AutonomyWeekday.Sunday,
        DayOfWeek.Monday => AutonomyWeekday.Monday,
        DayOfWeek.Tuesday => AutonomyWeekday.Tuesday,
        DayOfWeek.Wednesday => AutonomyWeekday.Wednesday,
        DayOfWeek.Thursday => AutonomyWeekday.Thursday,
        DayOfWeek.Friday => AutonomyWeekday.Friday,
        DayOfWeek.Saturday => AutonomyWeekday.Saturday,
        _ => AutonomyWeekday.None
    };
}
