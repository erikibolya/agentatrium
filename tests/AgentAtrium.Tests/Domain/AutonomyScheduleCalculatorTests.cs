using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Domain;

public sealed class AutonomyScheduleCalculatorTests
{
    private static readonly TimeZoneInfo Prague = TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [Fact]
    public void Resolve_OneOff_ReturnsTheStartInstantInsideTheWindow()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.OneOff,
            "Asia/Tokyo",
            Utc(2026, 6, 1, 12, 0));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 6, 1, 0, 0),
            Utc(2026, 6, 2, 0, 0),
            10);

        var occurrence = Assert.Single(occurrences);
        Assert.Equal(schedule.Id, occurrence.ScheduleId);
        Assert.Equal(Utc(2026, 6, 1, 12, 0), occurrence.StartAt);
        Assert.Equal(
            AutonomyScheduleCalculator.OccurrenceKey(schedule.Id, Utc(2026, 6, 1, 12, 0)),
            occurrence.Key);
    }

    [Fact]
    public void Resolve_OneOff_OutsideTheWindow_IsEmpty()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.OneOff,
            "UTC",
            Utc(2026, 6, 1, 12, 0));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 6, 2, 0, 0),
            Utc(2026, 6, 3, 0, 0),
            10);

        Assert.Empty(occurrences);
    }

    [Fact]
    public void Resolve_Daily_AcrossTheSpringGap_ShiftsTheMissingLocalTimeForward()
    {
        // 02:30 Europe/Prague. 2026-03-29 is the spring-forward day: 02:30 does not exist.
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "Europe/Prague",
            Utc(2026, 3, 27, 1, 30));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 3, 27, 0, 0),
            Utc(2026, 3, 30, 2, 0),
            10);

        Assert.Equal(
            [
                Utc(2026, 3, 27, 1, 30),
                Utc(2026, 3, 28, 1, 30),
                Utc(2026, 3, 29, 1, 30),
                Utc(2026, 3, 30, 0, 30)
            ],
            occurrences.Select(item => item.StartAtUtc));

        // The gap occurrence lands on 03:30 local, the first time that exists that day.
        var gapLocal = TimeZoneInfo.ConvertTime(occurrences[2].StartAtUtc, Prague);
        Assert.Equal(new TimeSpan(3, 30, 0), gapLocal.TimeOfDay);
        Assert.Equal(TimeSpan.FromHours(2), gapLocal.Offset);
    }

    [Fact]
    public void Resolve_Daily_AcrossTheAutumnOverlap_TakesTheFirstAmbiguousInstant()
    {
        // 01:30 America/New_York happens twice on 2026-11-01. The first (EDT) instant wins.
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "America/New_York",
            Utc(2026, 10, 31, 5, 30));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 10, 31, 0, 0),
            Utc(2026, 11, 3, 0, 0),
            10);

        Assert.Equal(
            [
                Utc(2026, 10, 31, 5, 30),
                Utc(2026, 11, 1, 5, 30),
                Utc(2026, 11, 2, 6, 30)
            ],
            occurrences.Select(item => item.StartAtUtc));

        var overlapLocal = TimeZoneInfo.ConvertTime(occurrences[1].StartAtUtc, NewYork);
        Assert.Equal(new TimeSpan(1, 30, 0), overlapLocal.TimeOfDay);
        Assert.Equal(TimeSpan.FromHours(-4), overlapLocal.Offset);
    }

    [Fact]
    public void Resolve_Weekly_OnlyProducesTheSelectedLocalWeekdays()
    {
        // Monday 2026-01-05 09:00 Europe/Prague, repeating Monday and Wednesday.
        var schedule = NewSchedule(
            AutonomyRecurrence.Weekly,
            "Europe/Prague",
            Utc(2026, 1, 5, 8, 0),
            days: AutonomyWeekday.Monday | AutonomyWeekday.Wednesday);

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 1, 1, 0, 0),
            Utc(2026, 1, 15, 0, 0),
            20);

        Assert.Equal(
            [
                Utc(2026, 1, 5, 8, 0),
                Utc(2026, 1, 7, 8, 0),
                Utc(2026, 1, 12, 8, 0),
                Utc(2026, 1, 14, 8, 0)
            ],
            occurrences.Select(item => item.StartAtUtc));

        Assert.All(
            occurrences,
            occurrence =>
            {
                var local = TimeZoneInfo.ConvertTime(occurrence.StartAtUtc, Prague);
                Assert.Equal(new TimeSpan(9, 0, 0), local.TimeOfDay);
                Assert.Contains(
                    local.DayOfWeek,
                    new[] { DayOfWeek.Monday, DayOfWeek.Wednesday });
            });
    }

    [Fact]
    public void Resolve_Weekly_AcrossTheSpringGap_KeepsTheLocalTimeOfDay()
    {
        // Monday 2026-03-23 09:00 Europe/Prague (08:00 UTC), before the spring transition.
        var schedule = NewSchedule(
            AutonomyRecurrence.Weekly,
            "Europe/Prague",
            Utc(2026, 3, 23, 8, 0),
            days: AutonomyWeekday.Monday);

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 3, 20, 0, 0),
            Utc(2026, 4, 7, 0, 0),
            10);

        Assert.Equal(
            [
                Utc(2026, 3, 23, 8, 0),
                Utc(2026, 3, 30, 7, 0),
                Utc(2026, 4, 6, 7, 0)
            ],
            occurrences.Select(item => item.StartAtUtc));

        Assert.All(
            occurrences,
            occurrence => Assert.Equal(
                new TimeSpan(9, 0, 0),
                TimeZoneInfo.ConvertTime(occurrence.StartAtUtc, Prague).TimeOfDay));
    }

    [Fact]
    public void Resolve_Interval_AcrossTheSpringGap_KeepsElapsedSpacing()
    {
        // The interval counts elapsed minutes, so the wall-clock jump must not add or skip one.
        var schedule = NewSchedule(
            AutonomyRecurrence.Interval,
            "Europe/Prague",
            Utc(2026, 3, 28, 22, 0),
            intervalMinutes: 60);

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 3, 28, 22, 0),
            Utc(2026, 3, 29, 3, 0),
            10);

        Assert.Equal(
            [
                Utc(2026, 3, 28, 22, 0),
                Utc(2026, 3, 28, 23, 0),
                Utc(2026, 3, 29, 0, 0),
                Utc(2026, 3, 29, 1, 0),
                Utc(2026, 3, 29, 2, 0)
            ],
            occurrences.Select(item => item.StartAtUtc));
    }

    [Fact]
    public void Resolve_StopsAtTheScheduleEndBeforeTheResolutionWindow()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "UTC",
            Utc(2026, 1, 1, 9, 0),
            end: Utc(2026, 1, 3, 9, 0));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 1, 1, 0, 0),
            Utc(2026, 1, 10, 0, 0),
            10);

        Assert.Equal(
            [Utc(2026, 1, 1, 9, 0), Utc(2026, 1, 2, 9, 0)],
            occurrences.Select(item => item.StartAtUtc));
    }

    [Fact]
    public void OccurrenceKey_IsStableAcrossEquivalentOffsets()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.OneOff,
            "Asia/Tokyo",
            new DateTimeOffset(2026, 6, 1, 21, 0, 0, TimeSpan.FromHours(9)));

        var occurrence = Assert.Single(
            AutonomyScheduleCalculator.Resolve(
                schedule,
                Utc(2026, 6, 1, 0, 0),
                Utc(2026, 6, 2, 0, 0),
                10));

        Assert.Equal(
            AutonomyScheduleCalculator.OccurrenceKey(
                schedule.Id,
                new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)),
            occurrence.Key);
        Assert.Equal(
            AutonomyScheduleCalculator.OccurrenceKey(
                schedule.Id,
                new DateTimeOffset(2026, 6, 1, 7, 0, 0, TimeSpan.FromHours(-5))),
            occurrence.Key);
    }

    [Fact]
    public void Resolve_Interval_CountsElapsedMinutesFromTheStart()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Interval,
            "Europe/Prague",
            Utc(2026, 1, 1, 0, 0),
            intervalMinutes: 45);

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 1, 1, 0, 0),
            Utc(2026, 1, 1, 2, 0),
            10);

        Assert.Equal(
            [
                Utc(2026, 1, 1, 0, 0),
                Utc(2026, 1, 1, 0, 45),
                Utc(2026, 1, 1, 1, 30)
            ],
            occurrences.Select(item => item.StartAtUtc));
    }

    [Fact]
    public void Resolve_Interval_AlignsToTheGridWhenTheWindowStartsLater()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Interval,
            "UTC",
            Utc(2026, 1, 1, 0, 0),
            intervalMinutes: 45);

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 1, 1, 0, 50),
            Utc(2026, 1, 1, 2, 16),
            10);

        Assert.Equal(
            [
                Utc(2026, 1, 1, 1, 30),
                Utc(2026, 1, 1, 2, 15)
            ],
            occurrences.Select(item => item.StartAtUtc));
    }

    [Fact]
    public void Resolve_UsesAHalfOpenWindowAndCapsTheResult()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "UTC",
            Utc(2026, 1, 1, 12, 0));

        var occurrences = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 1, 2, 0, 0),
            Utc(2026, 1, 4, 0, 0),
            1);

        Assert.Equal([Utc(2026, 1, 2, 12, 0)], occurrences.Select(item => item.StartAtUtc));
    }

    [Fact]
    public void Resolve_IsIdempotent_AndKeysAreStableAndUnique()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "Europe/Prague",
            Utc(2026, 3, 27, 1, 30));

        var first = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 3, 27, 0, 0),
            Utc(2026, 3, 31, 0, 0),
            10);
        var second = AutonomyScheduleCalculator.Resolve(
            schedule,
            Utc(2026, 3, 27, 0, 0),
            Utc(2026, 3, 31, 0, 0),
            10);

        Assert.Equal(first, second);
        Assert.Equal(first.Count, first.Select(item => item.Key).Distinct().Count());
        Assert.All(first, item => Assert.StartsWith($"autonomy:{schedule.Id:N}:", item.Key));
        Assert.All(first, item => Assert.True(item.Key.Length <= 120));

        var otherSchedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "Europe/Prague",
            Utc(2026, 3, 27, 1, 30));
        Assert.NotEqual(
            first[0].Key,
            AutonomyScheduleCalculator.OccurrenceKey(otherSchedule.Id, first[0].StartAtUtc));
    }

    [Fact]
    public void Resolve_RejectsANonPositiveCap()
    {
        var schedule = NewSchedule(AutonomyRecurrence.OneOff, "UTC", Utc(2026, 1, 1, 0, 0));

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => AutonomyScheduleCalculator.Resolve(
                schedule,
                Utc(2026, 1, 1, 0, 0),
                Utc(2026, 1, 2, 0, 0),
                0));

        Assert.Equal("maxOccurrences", exception.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Resolve_RejectsAWindowWhoseEndIsNotAfterItsStart(int minutes)
    {
        var schedule = NewSchedule(AutonomyRecurrence.OneOff, "UTC", Utc(2026, 1, 1, 0, 0));
        var from = Utc(2026, 1, 2, 0, 0);

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Resolve(
                schedule,
                from,
                from.AddMinutes(minutes),
                10));

        Assert.Equal("untilUtc", exception.ParamName);
    }

    [Fact]
    public void Validate_RejectsAScheduleWhoseEndIsNotAfterItsStart()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "UTC",
            Utc(2026, 1, 1, 0, 0),
            end: Utc(2026, 1, 1, 0, 0));

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Validate(schedule));

        Assert.Equal("schedule", exception.ParamName);
    }

    [Fact]
    public void Resolve_RejectsAScheduleWhoseEndIsNotAfterItsStart()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Daily,
            "UTC",
            Utc(2026, 1, 1, 0, 0),
            end: Utc(2025, 12, 31, 23, 0));

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Resolve(
                schedule,
                Utc(2025, 12, 31, 0, 0),
                Utc(2026, 1, 2, 0, 0),
                10));

        Assert.Equal("schedule", exception.ParamName);
    }

    [Fact]
    public void Validate_RejectsAWeeklyScheduleWithoutDays()
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Weekly,
            "UTC",
            Utc(2026, 1, 1, 0, 0));

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Validate(schedule));

        Assert.Equal("schedule", exception.ParamName);
        Assert.Contains("weekday", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-15)]
    public void Validate_RejectsAnIntervalScheduleWithoutAPositiveInterval(int? intervalMinutes)
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.Interval,
            "UTC",
            Utc(2026, 1, 1, 0, 0),
            intervalMinutes: intervalMinutes);

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Validate(schedule));

        Assert.Equal("schedule", exception.ParamName);
        Assert.Contains("interval", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public void Validate_RejectsAnUnknownTimezone(string timeZoneId)
    {
        var schedule = NewSchedule(
            AutonomyRecurrence.OneOff,
            timeZoneId,
            Utc(2026, 1, 1, 0, 0));

        var exception = Assert.Throws<ArgumentException>(
            () => AutonomyScheduleCalculator.Validate(schedule));

        Assert.Equal("schedule", exception.ParamName);
        Assert.Contains("timezone", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static AutonomySchedule NewSchedule(
        AutonomyRecurrence recurrence,
        string timeZoneId,
        DateTimeOffset startAt,
        DateTimeOffset? end = null,
        AutonomyWeekday days = AutonomyWeekday.None,
        int? intervalMinutes = null) => new()
    {
        ProjectId = Guid.NewGuid(),
        Name = $"schedule-{Guid.NewGuid():N}",
        Objective = "test",
        Recurrence = recurrence,
        TimeZoneId = timeZoneId,
        StartAt = startAt,
        EndAt = end,
        DaysOfWeek = days,
        IntervalMinutes = intervalMinutes
    };

    private static DateTimeOffset Utc(
        int year,
        int month,
        int day,
        int hour,
        int minute) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);
}
