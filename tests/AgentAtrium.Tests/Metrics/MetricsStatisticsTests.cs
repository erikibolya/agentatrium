using AgentAtrium.Core.Metrics;

namespace AgentAtrium.Tests.Metrics;

public sealed class MetricsStatisticsTests
{
    [Fact]
    public void Average_UsesTheArithmeticMeanAndNullForNoSample()
    {
        Assert.Null(MetricsStatistics.Average([]));
        Assert.Equal(
            TimeSpan.FromMinutes(20),
            MetricsStatistics.Average([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)]));
    }

    [Fact]
    public void Median_HandlesOddAndEvenSamples()
    {
        Assert.Null(MetricsStatistics.Median([]));
        Assert.Equal(
            TimeSpan.FromMinutes(20),
            MetricsStatistics.Median([TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20)]));
        Assert.Equal(
            TimeSpan.FromMinutes(25),
            MetricsStatistics.Median([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(40)]));
    }

    [Fact]
    public void Utilization_NeedsAgentsAndAWindow()
    {
        Assert.Null(MetricsStatistics.UtilizationPercent(TimeSpan.FromHours(1), 0, TimeSpan.FromHours(10)));
        Assert.Null(MetricsStatistics.UtilizationPercent(TimeSpan.FromHours(1), 2, TimeSpan.Zero));
        Assert.Equal(50d, MetricsStatistics.UtilizationPercent(TimeSpan.FromHours(10), 2, TimeSpan.FromHours(10)));
        Assert.Equal(100d, MetricsStatistics.UtilizationPercent(TimeSpan.FromHours(30), 1, TimeSpan.FromHours(10)));
    }

    [Fact]
    public void Overlap_ClipsToTheWindowAndTreatsAnOpenRunAsRunningUntilNow()
    {
        var windowStart = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var windowEnd = new DateTimeOffset(2026, 12, 6, 11, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            TimeSpan.FromMinutes(20),
            MetricsStatistics.Overlap(
                windowStart.AddMinutes(-10),
                windowStart.AddMinutes(20),
                windowStart,
                windowEnd));

        Assert.Equal(
            TimeSpan.FromMinutes(15),
            MetricsStatistics.Overlap(
                windowStart.AddMinutes(45),
                null,
                windowStart,
                windowEnd));

        Assert.Equal(
            TimeSpan.Zero,
            MetricsStatistics.Overlap(
                windowEnd,
                windowEnd.AddMinutes(10),
                windowStart,
                windowEnd));
    }

    [Theory]
    [InlineData(0, 0, 0, "0 ms")]
    [InlineData(0, 0, 30, "30 s")]
    [InlineData(0, 5, 0, "5 m 00 s")]
    [InlineData(3, 0, 0, "3 h 00 m")]
    public void FormatDuration_IsCompactAndHonest(int hours, int minutes, int seconds, string expected)
    {
        var value = new TimeSpan(hours, minutes, seconds);
        Assert.Equal(expected, MetricsStatistics.FormatDuration(value));
    }

    [Fact]
    public void FormatDuration_NullIsMissing()
    {
        Assert.Equal("—", MetricsStatistics.FormatDuration(null));
    }
}
