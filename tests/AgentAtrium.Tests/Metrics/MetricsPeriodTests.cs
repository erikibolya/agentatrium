using AgentAtrium.Core.Metrics;

namespace AgentAtrium.Tests.Metrics;

public sealed class MetricsPeriodTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private const string Prague = "Europe/Prague";

    [Fact]
    public void Today_UsesLocalMidnightBoundariesInTheUsersTimeZone()
    {
        // 2026-12-06 23:30 UTC is 2026-12-07 00:30 in Prague (winter, UTC+1).
        var now = new DateTimeOffset(2026, 12, 6, 23, 30, 0, TimeSpan.Zero);
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.Today, Prague, now);

        Assert.Equal(new DateOnly(2026, 12, 7), range.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 12, 8), range.LocalEndDate);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 23, 0, 0, TimeSpan.Zero), range.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 23, 0, 0, TimeSpan.Zero), range.EndUtc);
        Assert.Equal(TimeSpan.FromHours(24), range.Duration);
        Assert.Contains("Europe/Prague", range.RangeLabel);
    }

    [Fact]
    public void ThisWeek_StartsOnMonday()
    {
        // 2026-12-06 is a Sunday. Monday is 2026-11-30.
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.ThisWeek, Prague, Now);

        Assert.Equal(new DateOnly(2026, 11, 30), range.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 12, 7), range.LocalEndDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 23, 0, 0, TimeSpan.Zero), range.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 23, 0, 0, TimeSpan.Zero), range.EndUtc);
        Assert.Equal(TimeSpan.FromDays(7), range.Duration);
    }

    [Fact]
    public void ThisWeek_OnAMonday_StartsThatSameDay()
    {
        var monday = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.ThisWeek, Prague, monday);

        Assert.Equal(new DateOnly(2026, 12, 7), range.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 12, 14), range.LocalEndDate);
    }

    [Fact]
    public void ThisMonth_UsesTheFirstAndNextFirstInTheUsersTimeZone()
    {
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.ThisMonth, Prague, Now);

        Assert.Equal(new DateOnly(2026, 12, 1), range.LocalStartDate);
        Assert.Equal(new DateOnly(2027, 1, 1), range.LocalEndDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero), range.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero), range.EndUtc);
    }

    [Fact]
    public void Custom_IncludesBothSelectedDaysAndSwapsAnInvertedRange()
    {
        var forward = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            Prague,
            Now,
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 3));

        Assert.Equal(new DateOnly(2026, 11, 1), forward.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 11, 4), forward.LocalEndDate);
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 23, 0, 0, TimeSpan.Zero), forward.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 23, 0, 0, TimeSpan.Zero), forward.EndUtc);

        var inverted = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            Prague,
            Now,
            new DateOnly(2026, 11, 3),
            new DateOnly(2026, 11, 1));

        Assert.Equal(forward.StartUtc, inverted.StartUtc);
        Assert.Equal(forward.EndUtc, inverted.EndUtc);
    }

    [Fact]
    public void Custom_WithOneBoundary_MeansThatSingleDay()
    {
        var range = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            Prague,
            Now,
            customFrom: new DateOnly(2026, 11, 15));

        Assert.Equal(new DateOnly(2026, 11, 15), range.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 11, 16), range.LocalEndDate);
    }

    [Fact]
    public void Today_AcrossTheSpringForwardDay_IsTwentyThreeHoursLong()
    {
        // Czech DST starts on 2026-03-29 at 02:00 local time.
        var now = new DateTimeOffset(2026, 3, 29, 12, 0, 0, TimeSpan.Zero);
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.Today, Prague, now);

        Assert.Equal(new DateOnly(2026, 3, 29), range.LocalStartDate);
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 23, 0, 0, TimeSpan.Zero), range.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 22, 0, 0, TimeSpan.Zero), range.EndUtc);
        Assert.Equal(TimeSpan.FromHours(23), range.Duration);
    }

    [Fact]
    public void UnknownTimeZone_FallsBackToUtcInsteadOfThrowing()
    {
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.Today, "Mars/Olympus", Now);

        Assert.Equal(TimeZoneInfo.Utc.Id, range.TimeZoneId);
        Assert.Equal(new DateOnly(2026, 12, 6), range.LocalStartDate);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), range.StartUtc);
    }

    [Fact]
    public void WindowsTimeZoneId_ResolvesAndKeepsItsOwnId()
    {
        var range = MetricsPeriodResolver.Resolve(MetricsPeriodPreset.Today, "Central Europe Standard Time", Now);

        Assert.Equal("Central Europe Standard Time", range.TimeZoneId);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 23, 0, 0, TimeSpan.Zero), range.StartUtc);
        Assert.Equal(TimeSpan.FromHours(1), TimeZoneInfo.FindSystemTimeZoneById(range.TimeZoneId).BaseUtcOffset);
    }

    [Fact]
    public void Buckets_AreDailyForShortRangesAndWeeklyForLongRanges()
    {
        var shortRange = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            "UTC",
            Now,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 6));
        var daily = MetricsBuckets.Build(shortRange);
        Assert.Equal(6, daily.Count);
        Assert.Equal("01 Dec", daily[0].Label);

        var longRange = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            "UTC",
            Now,
            new DateOnly(2026, 10, 1),
            new DateOnly(2026, 12, 6));
        var weekly = MetricsBuckets.Build(longRange);
        Assert.True(weekly.Count < 20);
        Assert.All(weekly, bucket => Assert.StartsWith("w/c ", bucket.Label));
        Assert.Equal(longRange.StartUtc, weekly[0].StartUtc);
        Assert.Equal(longRange.EndUtc, weekly[^1].EndUtc);
    }
}
