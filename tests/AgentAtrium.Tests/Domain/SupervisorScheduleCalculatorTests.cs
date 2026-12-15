using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Domain;

/// <summary>
/// The pure working-hours calculator: multiple windows per day, weekday masks, time zones, DST and
/// the end-exclusive boundary. The tests use fixed instants so no clock or database is involved.
/// </summary>
public sealed class SupervisorScheduleCalculatorTests
{
    private const string Prague = "Europe/Prague";

    private static readonly SupervisorWorkingWindow WeekdayMorning =
        new(SupervisorWeekday.Weekdays, "06:00", "10:00");

    private static readonly SupervisorWorkingWindow WeekdayAfternoon =
        new(SupervisorWeekday.Weekdays, "13:00", "16:00");

    [Fact]
    public void IsActiveAt_MultipleWindowsOnOneDay_IsActiveInEachAndInactiveInTheGap()
    {
        var windows = new[] { WeekdayMorning, WeekdayAfternoon };

        Assert.True(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 2, 7, 0), windows, Prague));
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 2, 11, 0), windows, Prague));
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 2, 14, 0), windows, Prague));
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 2, 17, 0), windows, Prague));
    }

    [Fact]
    public void IsActiveAt_StartIsInclusiveAndEndIsExclusive()
    {
        var windows = new[] { WeekdayMorning };
        var start = PragueAt(2026, 12, 2, 6, 0);
        var end = PragueAt(2026, 12, 2, 10, 0);

        Assert.True(SupervisorScheduleCalculator.IsActiveAt(start, windows, Prague));
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(end, windows, Prague));
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(end.AddTicks(-1), windows, Prague));
    }

    [Fact]
    public void IsActiveAt_UsesTheDayOfWeekMask()
    {
        var windows = new[] { WeekdayMorning };

        // 2026-12-05 is Saturday.
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 5, 9, 0), windows, Prague));
        // 2026-12-06 is Sunday.
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 6, 9, 0), windows, Prague));
        // 2026-12-07 is Monday.
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(PragueAt(2026, 12, 7, 9, 0), windows, Prague));
    }

    [Fact]
    public void IsActiveAt_InterpretsTheWindowInTheScheduleZoneNotUtc()
    {
        var windows = new[] { new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "08:00", "09:00") };
        var instant = new DateTimeOffset(2026, 12, 2, 8, 30, 0, TimeSpan.Zero);

        // 08:30 UTC is 09:30 in Prague, outside 08:00-09:00 local.
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(instant, windows, Prague));
        // The same instant is inside a UTC schedule.
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(instant, windows, "UTC"));
    }

    [Fact]
    public void OverlappingWindows_AreMergedAndDoNotProduceAFalseStop()
    {
        var windows = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "10:00"),
            new SupervisorWorkingWindow(SupervisorWeekday.Monday, "09:00", "12:00")
        };
        var now = PragueAt(2026, 12, 7, 7, 0);

        var nextStop = SupervisorScheduleCalculator.NextStop(now, windows, Prague);

        Assert.Equal(PragueAt(2026, 12, 7, 12, 0), nextStop);
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(
            PragueAt(2026, 12, 7, 11, 30),
            windows,
            Prague));
    }

    [Fact]
    public void NextStart_SkipsTheGapAndFindsTheNextSelectedDay()
    {
        var windows = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "10:00")
        };
        var now = PragueAt(2026, 12, 7, 11, 0);

        Assert.Equal(
            PragueAt(2026, 12, 14, 6, 0),
            SupervisorScheduleCalculator.NextStart(now, windows, Prague));
    }

    [Fact]
    public void NextBoundary_ReturnsTheNearestStartOrStop()
    {
        var windows = new[] { WeekdayMorning };
        var now = PragueAt(2026, 12, 2, 9, 0);

        var boundary = SupervisorScheduleCalculator.NextBoundary(now, windows, Prague);

        Assert.NotNull(boundary);
        Assert.Equal(SupervisorScheduleBoundaryKind.Stop, boundary!.Kind);
        Assert.Equal(PragueAt(2026, 12, 2, 10, 0), boundary.At);
    }

    [Fact]
    public void NextStartAndNextStop_ReturnNullWithoutWindows()
    {
        var now = PragueAt(2026, 12, 2, 9, 0);

        Assert.Null(SupervisorScheduleCalculator.NextStart(now, [], Prague));
        Assert.Null(SupervisorScheduleCalculator.NextStop(now, [], Prague));
        Assert.Null(SupervisorScheduleCalculator.NextBoundary(now, [], Prague));
    }

    [Fact]
    public void SpringForward_NonexistentStartShiftsForwardByTheGap()
    {
        // 2026-03-29: 02:00 CET -> 03:00 CEST. The local 02:00 boundary does not exist.
        var resolved = SupervisorScheduleCalculator.ResolveLocal(
            new DateTime(2026, 3, 29, 2, 0, 0),
            Prague);

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), resolved.ToUniversalTime());
        Assert.Equal(3, TimeZoneInfo.ConvertTime(resolved, TimeZoneInfo.FindSystemTimeZoneById(Prague)).Hour);
    }

    [Fact]
    public void SpringForward_AWindowCollapsedByTheGapContributesNoActiveTime()
    {
        var windows = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Sunday, "02:00", "03:00")
        };

        // Both boundaries resolve to 03:00 local (01:00 UTC), a zero-length interval. The next
        // occurrence is the following Sunday at 02:00 local (00:00 UTC).
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero),
            windows,
            Prague));
        Assert.Equal(
            new DateTimeOffset(2026, 4, 5, 0, 0, 0, TimeSpan.Zero),
            SupervisorScheduleCalculator.NextStart(
                new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero),
                windows,
                Prague));
    }

    [Fact]
    public void SpringForward_AWindowStartingInTheGapRunsFromTheShiftedBoundary()
    {
        var windows = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Sunday, "02:00", "04:00")
        };

        // The start becomes 03:00 CEST (01:00 UTC); the end remains 04:00 CEST (02:00 UTC).
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero),
            windows,
            Prague));
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero),
            windows,
            Prague));
        Assert.Equal(
            new DateTimeOffset(2026, 3, 29, 2, 0, 0, TimeSpan.Zero),
            SupervisorScheduleCalculator.NextStop(
                new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero),
                windows,
                Prague));
    }

    [Fact]
    public void FallBack_AmbiguousBoundaryResolvesToTheEarlierInstant()
    {
        // 2026-10-25: 03:00 CEST -> 02:00 CET. 02:30 exists twice; the earlier CEST instant is
        // 00:30 UTC.
        var resolved = SupervisorScheduleCalculator.ResolveLocal(
            new DateTime(2026, 10, 25, 2, 30, 0),
            Prague);

        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), resolved.ToUniversalTime());
    }

    [Fact]
    public void FallBack_WindowUsesTheEarliestAmbiguousBoundaryConsistently()
    {
        var windows = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Sunday, "01:30", "02:30")
        };

        // Start 01:30 CEST = 23:30 UTC (previous day), end ambiguous 02:30 -> 00:30 UTC.
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 10, 24, 23, 45, 0, TimeSpan.Zero),
            windows,
            Prague));
        Assert.True(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 10, 25, 0, 15, 0, TimeSpan.Zero),
            windows,
            Prague));
        Assert.False(SupervisorScheduleCalculator.IsActiveAt(
            new DateTimeOffset(2026, 10, 25, 0, 45, 0, TimeSpan.Zero),
            windows,
            Prague));
    }

    [Fact]
    public void Validation_AcceptsAnEmptyDisabledScheduleAndOverlappingWindows()
    {
        Assert.True(SupervisorScheduleRules.Validate([], Prague, finishInProgress: true, enabled: false).IsValid);

        var overlapping = new[]
        {
            new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "10:00"),
            new SupervisorWorkingWindow(SupervisorWeekday.Monday, "09:00", "12:00")
        };
        Assert.True(SupervisorScheduleRules.Validate(
            overlapping,
            Prague,
            finishInProgress: true,
            enabled: true).IsValid);
    }

    [Theory]
    [InlineData(SupervisorScheduleError.NoWindows, true, "Europe/Prague", true)]
    [InlineData(SupervisorScheduleError.TooManyWindows, true, "Europe/Prague", true)]
    [InlineData(SupervisorScheduleError.InvalidTimeZone, true, "Not/AZone", true)]
    [InlineData(SupervisorScheduleError.HardStopNotSupported, true, "Europe/Prague", false)]
    public void Validation_ReturnsTheTypedError(
        SupervisorScheduleError expected,
        bool enabled,
        string timeZone,
        bool finishInProgress)
    {
        var windows = expected switch
        {
            SupervisorScheduleError.NoWindows => [],
            SupervisorScheduleError.TooManyWindows => Enumerable
                .Range(0, SupervisorScheduleLimits.MaxWindows + 1)
                .Select(_ => new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "07:00"))
                .ToArray(),
            _ => new[] { new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "10:00") }
        };

        var result = SupervisorScheduleRules.Validate(windows, timeZone, finishInProgress, enabled);

        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public void Validation_RejectsAnEmptyDayMaskInvalidTimesAndOvernightWindows()
    {
        Assert.Equal(
            SupervisorScheduleError.InvalidDayMask,
            SupervisorScheduleRules.Validate(
                [new SupervisorWorkingWindow(SupervisorWeekday.None, "06:00", "10:00")],
                Prague,
                true,
                true).Error);
        Assert.Equal(
            SupervisorScheduleError.InvalidStartTime,
            SupervisorScheduleRules.Validate(
                [new SupervisorWorkingWindow(SupervisorWeekday.Monday, "6:00", "10:00")],
                Prague,
                true,
                true).Error);
        Assert.Equal(
            SupervisorScheduleError.InvalidEndTime,
            SupervisorScheduleRules.Validate(
                [new SupervisorWorkingWindow(SupervisorWeekday.Monday, "06:00", "25:00")],
                Prague,
                true,
                true).Error);
        Assert.Equal(
            SupervisorScheduleError.StartNotBeforeEnd,
            SupervisorScheduleRules.Validate(
                [new SupervisorWorkingWindow(SupervisorWeekday.Monday, "22:00", "06:00")],
                Prague,
                true,
                true).Error);
        Assert.Equal(
            SupervisorScheduleError.StartNotBeforeEnd,
            SupervisorScheduleRules.Validate(
                [new SupervisorWorkingWindow(SupervisorWeekday.Monday, "10:00", "10:00")],
                Prague,
                true,
                true).Error);
    }

    private static DateTimeOffset PragueAt(int year, int month, int day, int hour, int minute) =>
        SupervisorScheduleCalculator.ResolveLocal(
            new DateTime(year, month, day, hour, minute, 0),
            Prague);
}
