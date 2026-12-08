using System.Globalization;

namespace AgentAtrium.Core.Metrics;

/// <summary>Small, deterministic statistics used by the metrics read model and its tests.</summary>
public static class MetricsStatistics
{
    /// <summary>Arithmetic mean, or null when there is no sample.</summary>
    public static TimeSpan? Average(IEnumerable<TimeSpan> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        long ticks = 0;
        var count = 0;
        foreach (var value in values)
        {
            ticks += value.Ticks;
            count++;
        }

        return count == 0 ? null : TimeSpan.FromTicks(ticks / count);
    }

    /// <summary>
    /// Median of the sample. An even sample averages the two middle values. Returns null for an
    /// empty sample; it never invents a zero.
    /// </summary>
    public static TimeSpan? Median(IEnumerable<TimeSpan> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var ticks = values.Select(value => value.Ticks).Order().ToArray();
        if (ticks.Length == 0)
        {
            return null;
        }

        var middle = ticks.Length / 2;
        return ticks.Length % 2 == 1
            ? TimeSpan.FromTicks(ticks[middle])
            : TimeSpan.FromTicks((ticks[middle - 1] + ticks[middle]) / 2);
    }

    /// <summary>
    /// Busy time divided by total agent capacity in the window, as a percentage. Null when the role
    /// has no agents or the window is empty: an agentless role has no utilization, not 0 %.
    /// </summary>
    public static double? UtilizationPercent(TimeSpan busy, int agentCount, TimeSpan window)
    {
        if (agentCount <= 0 || window <= TimeSpan.Zero)
        {
            return null;
        }

        var capacity = window.Ticks * agentCount;
        if (capacity <= 0)
        {
            return null;
        }

        return Math.Clamp(busy.Ticks * 100d / capacity, 0d, 100d);
    }

    /// <summary>Overlap of a possibly open interval with the reporting window.</summary>
    public static TimeSpan Overlap(DateTimeOffset start, DateTimeOffset? end, DateTimeOffset windowStart, DateTimeOffset windowEnd)
    {
        var clippedStart = start < windowStart ? windowStart : start;
        var effectiveEnd = end ?? windowEnd;
        var clippedEnd = effectiveEnd > windowEnd ? windowEnd : effectiveEnd;
        return clippedEnd <= clippedStart ? TimeSpan.Zero : clippedEnd - clippedStart;
    }

    /// <summary>Formats a duration for compact card and table text.</summary>
    public static string FormatDuration(TimeSpan? value)
    {
        if (value is null)
        {
            return "—";
        }

        var duration = value.Value;
        if (duration < TimeSpan.Zero)
        {
            return "—";
        }

        if (duration.TotalDays >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{duration.TotalDays:0.#} d");
        }

        if (duration.TotalHours >= 1)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)duration.TotalHours} h {duration.Minutes:00} m");
        }

        if (duration.TotalMinutes >= 1)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)duration.TotalMinutes} m {duration.Seconds:00} s");
        }

        return duration.TotalSeconds >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalSeconds} s")
            : string.Create(CultureInfo.InvariantCulture, $"{duration.Milliseconds} ms");
    }
}
