using System.Globalization;
using AgentAtrium.Core.Metrics;

namespace AgentAtrium.Web.Models;

/// <summary>One project choice in the metrics filter bar.</summary>
public sealed record MetricsProjectOption(Guid Id, string Name);

/// <summary>One role choice in the metrics filter bar.</summary>
public sealed record MetricsRoleOption(Guid Id, string Name);

/// <summary>Everything the filter bar needs; one query, not a per-option read.</summary>
public sealed record MetricsFilterOptions(
    IReadOnlyList<MetricsProjectOption> Projects,
    IReadOnlyList<MetricsRoleOption> Roles);

/// <summary>
/// The metrics request. The page supplies the browser timezone; the service resolves every date
/// boundary in it. Project and role are optional: project falls back to the first active project,
/// role to every role in the project.
/// </summary>
public sealed record MetricsQuery(
    Guid? ProjectId = null,
    Guid? RoleId = null,
    MetricsPeriodPreset Preset = MetricsPeriodPreset.Today,
    DateOnly? CustomFrom = null,
    DateOnly? CustomTo = null,
    string? TimeZoneId = null);

/// <summary>
/// One labelled value in an accessible chart. <paramref name="HasValue"/> is false when the
/// bucket has no observation (for example no run started, so average queue wait is undefined);
/// the line chart renders such a bucket as a gap instead of pretending the value is zero.
/// </summary>
public sealed record MetricChartPoint(
    string Label,
    double Value,
    string? Display = null,
    bool HasValue = true);

/// <summary>The range-level throughput, duration, review and cost summary.</summary>
public sealed record MetricStatSummary(
    int Created,
    int Completed,
    int Blocked,
    int Cancelled,
    int ReviewerApproved,
    int Runs,
    decimal TotalCost,
    decimal? CostPerCompletedTask,
    double? CompletionRatePercent,
    double? FinishedSuccessRatePercent,
    TimeSpan? AverageTaskDuration,
    TimeSpan? MedianTaskDuration,
    TimeSpan? AverageAgentWorkDuration,
    TimeSpan? AverageQueueWait,
    TimeSpan? MaxQueueWait,
    TimeSpan? AverageRunDuration,
    double? ReviewRejectionRatePercent,
    double? RetryRatePercent = null)
{
    public bool HasActivity => Created + Completed + Blocked + Cancelled + Runs > 0;
}

/// <summary>One role's queue, capacity and cost row on the metrics page.</summary>
public sealed record MetricRoleRow(
    Guid RoleId,
    string RoleName,
    int AgentCount,
    int QueueDepth,
    int CapacityWaitCount,
    TimeSpan? AverageQueueWait,
    TimeSpan? MaxQueueWait,
    TimeSpan BusyTime,
    TimeSpan IdleTime,
    double? UtilizationPercent,
    int Completed,
    int Runs,
    decimal Cost,
    decimal? CostPerCompletedTask,
    TimeSpan? AverageRunDuration,
    TimeSpan? AverageCapacityWait = null)
{
    public string UtilizationLabel => UtilizationPercent is { } value
        ? string.Create(CultureInfo.InvariantCulture, $"{value:0.#}%")
        : "—";

    public bool HasCapacity => AgentCount > 0;

    /// <summary>
    /// Capacity wait is the part of Ready-to-run-start wait during which every agent of the role
    /// was busy. It is separated from retry backoff, which is not a capacity signal.
    /// </summary>
    public string CapacityWaitLabel => MetricsDisplay.Duration(AverageCapacityWait);
}

/// <summary>
/// The complete metrics dashboard read model. Every field is derived from persisted rows; the page
/// renders this object directly and never substitutes demo data.
/// </summary>
public sealed record MetricsDashboard(
    Guid ProjectId,
    string ProjectName,
    string TimeZoneId,
    MetricsPeriodRange Range,
    MetricsFilterOptions Filters,
    MetricsQuery Query,
    MetricStatSummary Summary,
    IReadOnlyList<MetricRoleRow> Roles,
    IReadOnlyList<MetricChartPoint> CompletedTrend,
    IReadOnlyList<MetricChartPoint> QueueDepthTrend,
    IReadOnlyList<MetricChartPoint> QueueWaitTrend,
    IReadOnlyList<MetricChartPoint> CostTrend,
    IReadOnlyList<MetricChartPoint> UtilizationByRole,
    IReadOnlyList<HiringRecommendation> Hiring,
    HiringThresholds Thresholds,
    string? EmptyReason,
    IReadOnlyList<string> Notes)
{
    public bool HasActivity => Summary.HasActivity;

    /// <summary>"day" or "week", shown next to the trend charts.</summary>
    public string BucketLabel { get; init; } = "day";
}

/// <summary>Display formatting shared by the metrics page and its rendering tests.</summary>
public static class MetricsDisplay
{
    public const string Missing = "—";

    public static string Duration(TimeSpan? value) => MetricsStatistics.FormatDuration(value);

    public static string Cost(decimal value) =>
        string.Create(CultureInfo.InvariantCulture, $"${value:0.00}");

    public static string Cost(decimal? value) => value is null ? Missing : Cost(value.Value);

    public static string Percent(double? value) => value is null
        ? Missing
        : string.Create(CultureInfo.InvariantCulture, $"{value:0.#}%");

    public static string Count(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Number(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}
