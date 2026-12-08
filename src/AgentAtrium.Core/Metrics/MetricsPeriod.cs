using System.Globalization;

namespace AgentAtrium.Core.Metrics;

/// <summary>The range presets offered by the metrics page.</summary>
public enum MetricsPeriodPreset
{
    Today,
    ThisWeek,
    ThisMonth,
    Custom
}

/// <summary>
/// One resolved reporting range. <see cref="StartUtc"/> and <see cref="EndUtc"/> are absolute and
/// half-open; <see cref="LocalStartDate"/>/<see cref="LocalEndDate"/> are the inclusive local days
/// the user sees. The range is computed from the user's timezone, never from the server's.
/// </summary>
public sealed record MetricsPeriodRange(
    MetricsPeriodPreset Preset,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    DateOnly LocalStartDate,
    DateOnly LocalEndDate,
    string TimeZoneId)
{
    /// <summary>The last local day that is fully inside the range.</summary>
    public DateOnly LocalEndDateInclusive => LocalEndDate.AddDays(-1);

    public TimeSpan Duration => EndUtc - StartUtc;

    /// <summary>Human name of the preset, without the dates.</summary>
    public string PresetLabel => Preset switch
    {
        MetricsPeriodPreset.Today => "Today",
        MetricsPeriodPreset.ThisWeek => "This week",
        MetricsPeriodPreset.ThisMonth => "This month",
        _ => "Custom range"
    };

    /// <summary>The exact range, shown on the page so the user can verify the timezone boundary.</summary>
    public string RangeLabel =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{LocalStartDate:yyyy-MM-dd} 00:00 – {LocalEndDate:yyyy-MM-dd} 00:00 ({TimeZoneId})");
}

/// <summary>
/// Resolves the period presets in a user's timezone. A week starts on Monday, a month on its first
/// day, and every boundary is local midnight. The end is exclusive so an event exactly at midnight
/// belongs to the next period, not both.
/// </summary>
public static class MetricsPeriodResolver
{
    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception exception) when (
            exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // Browsers report IANA ids; Windows stores Windows ids. Convert in both directions so
            // the same user timezone resolves on any host without silently falling back to UTC.
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(timeZoneId, out var windowsId))
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
                }
                catch (Exception inner) when (inner is TimeZoneNotFoundException or InvalidTimeZoneException)
                {
                }
            }

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZoneId, out var ianaId))
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
                }
                catch (Exception inner) when (inner is TimeZoneNotFoundException or InvalidTimeZoneException)
                {
                }
            }

            return TimeZoneInfo.Utc;
        }
    }

    public static MetricsPeriodRange Resolve(
        MetricsPeriodPreset preset,
        string? timeZoneId,
        DateTimeOffset now,
        DateOnly? customFrom = null,
        DateOnly? customTo = null)
    {
        var timeZone = ResolveTimeZone(timeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        var today = DateOnly.FromDateTime(localNow.DateTime);

        DateOnly startDate;
        DateOnly endDateExclusive;

        switch (preset)
        {
            case MetricsPeriodPreset.Today:
                startDate = today;
                endDateExclusive = today.AddDays(1);
                break;

            case MetricsPeriodPreset.ThisWeek:
                // Monday = 0. DayOfWeek.Sunday = 0 needs the extra +6 before the modulo.
                var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
                startDate = today.AddDays(-daysSinceMonday);
                endDateExclusive = startDate.AddDays(7);
                break;

            case MetricsPeriodPreset.ThisMonth:
                startDate = new DateOnly(today.Year, today.Month, 1);
                endDateExclusive = startDate.AddMonths(1);
                break;

            case MetricsPeriodPreset.Custom:
                var from = customFrom ?? customTo ?? today;
                var to = customTo ?? customFrom ?? today;
                if (from > to)
                {
                    (from, to) = (to, from);
                }

                startDate = from;
                endDateExclusive = to.AddDays(1);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unknown metrics period preset.");
        }

        return new MetricsPeriodRange(
            preset,
            StartOfLocalDay(startDate, timeZone),
            StartOfLocalDay(endDateExclusive, timeZone),
            startDate,
            endDateExclusive,
            timeZone.Id);
    }

    /// <summary>
    /// Converts a local calendar date at midnight to UTC. A zone that skips its local midnight
    /// (a DST transition) falls back to the first valid offset instead of throwing.
    /// </summary>
    public static DateTimeOffset StartOfLocalDay(DateOnly date, TimeZoneInfo timeZone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        try
        {
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone), TimeSpan.Zero);
        }
        catch (ArgumentException)
        {
            return new DateTimeOffset(local, timeZone.GetUtcOffset(local)).ToUniversalTime();
        }
    }
}

/// <summary>One bucket of a trend chart, aligned to the user's local calendar.</summary>
public sealed record MetricsBucket(
    DateOnly LocalStartDate,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string Label);

/// <summary>
/// Builds daily or weekly buckets. Ranges longer than <paramref name="maxDailyBuckets"/> days use
/// whole local weeks (Monday start) so the chart stays readable and the labels stay honest.
/// </summary>
public static class MetricsBuckets
{
    public static IReadOnlyList<MetricsBucket> Build(MetricsPeriodRange range, int maxDailyBuckets = 42)
    {
        var timeZone = MetricsPeriodResolver.ResolveTimeZone(range.TimeZoneId);
        var dayCount = range.LocalEndDate.DayNumber - range.LocalStartDate.DayNumber;
        var useWeeks = dayCount > maxDailyBuckets;
        var buckets = new List<MetricsBucket>();

        if (!useWeeks)
        {
            for (var date = range.LocalStartDate; date < range.LocalEndDate; date = date.AddDays(1))
            {
                buckets.Add(new MetricsBucket(
                    date,
                    MetricsPeriodResolver.StartOfLocalDay(date, timeZone),
                    MetricsPeriodResolver.StartOfLocalDay(date.AddDays(1), timeZone),
                    date.ToString("dd MMM", CultureInfo.InvariantCulture)));
            }

            return buckets;
        }

        var weekStart = range.LocalStartDate;
        var offset = ((int)weekStart.DayOfWeek + 6) % 7;
        weekStart = weekStart.AddDays(-offset);

        while (weekStart < range.LocalEndDate)
        {
            var clippedStart = weekStart < range.LocalStartDate ? range.LocalStartDate : weekStart;
            var clippedEnd = weekStart.AddDays(7) > range.LocalEndDate
                ? range.LocalEndDate
                : weekStart.AddDays(7);

            buckets.Add(new MetricsBucket(
                clippedStart,
                MetricsPeriodResolver.StartOfLocalDay(clippedStart, timeZone),
                MetricsPeriodResolver.StartOfLocalDay(clippedEnd, timeZone),
                $"w/c {clippedStart:dd MMM}"));

            weekStart = weekStart.AddDays(7);
        }

        return buckets;
    }
}
