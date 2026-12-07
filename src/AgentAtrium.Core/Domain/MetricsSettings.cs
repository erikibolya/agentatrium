using AgentAtrium.Core.Metrics;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// One global settings row for the operations metrics dashboard. The thresholds decide whether a
/// hiring projection may recommend a hire; they never create work. A missing row uses
/// <see cref="Defaults"/> and a malformed value is rejected before it is written.
/// </summary>
public sealed class MetricsSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    /// <summary>Minimum completed tasks a role needs in the lookback before a hire can be justified.</summary>
    public int MinCompletedTasks { get; set; } = 8;

    /// <summary>How far back the hiring evidence looks, in days.</summary>
    public int LookbackDays { get; set; } = 28;

    /// <summary>Consecutive/aggregate overloaded days required inside the lookback.</summary>
    public int SustainedWindowDays { get; set; } = 7;

    /// <summary>Busy agent time divided by capacity, per role, that counts as overloaded.</summary>
    public int UtilizationThresholdPercent { get; set; } = 85;

    /// <summary>Average Ready-to-run-start wait that counts as overloaded.</summary>
    public int QueueWaitThresholdMinutes { get; set; } = 20;

    /// <summary>How many agents a justified recommendation proposes adding.</summary>
    public int ExtraAgents { get; set; } = 1;

    /// <summary>
    /// Fixed cost of one additional agent per period. Zero means the model has no fixed cost to
    /// recover; the card then says the break-even is not modelled instead of inventing one.
    /// </summary>
    public decimal AgentCostPerPeriodUsd { get; set; }

    /// <summary>
    /// Assumed value of one completed task. Without a value the break-even cannot be calculated
    /// and the card says so explicitly.
    /// </summary>
    public decimal ValuePerCompletedTaskUsd { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string UpdatedBy { get; set; } = MetricsSettingsActors.Human;

    public static MetricsSettings Defaults() => new();

    public HiringThresholds ToThresholds() => new(
        MinCompletedTasks,
        LookbackDays,
        SustainedWindowDays,
        UtilizationThresholdPercent,
        QueueWaitThresholdMinutes,
        ExtraAgents,
        AgentCostPerPeriodUsd,
        ValuePerCompletedTaskUsd);

    public MetricsSettingsUpdate ToUpdate() => new()
    {
        MinCompletedTasks = MinCompletedTasks,
        LookbackDays = LookbackDays,
        SustainedWindowDays = SustainedWindowDays,
        UtilizationThresholdPercent = UtilizationThresholdPercent,
        QueueWaitThresholdMinutes = QueueWaitThresholdMinutes,
        ExtraAgents = ExtraAgents,
        AgentCostPerPeriodUsd = AgentCostPerPeriodUsd,
        ValuePerCompletedTaskUsd = ValuePerCompletedTaskUsd
    };
}

/// <summary>The only actor allowed to change metrics thresholds.</summary>
public static class MetricsSettingsActors
{
    public const string Human = "human";
}

/// <summary>Mutable form model for the settings page.</summary>
public sealed class MetricsSettingsUpdate
{
    public int MinCompletedTasks { get; set; } = 8;
    public int LookbackDays { get; set; } = 28;
    public int SustainedWindowDays { get; set; } = 7;
    public int UtilizationThresholdPercent { get; set; } = 85;
    public int QueueWaitThresholdMinutes { get; set; } = 20;
    public int ExtraAgents { get; set; } = 1;
    public decimal AgentCostPerPeriodUsd { get; set; }
    public decimal ValuePerCompletedTaskUsd { get; set; }
}

/// <summary>Validation shared by the store and its tests.</summary>
public static class MetricsSettingsValidation
{
    public const int MaxMinCompletedTasks = 1000;
    public const int MaxLookbackDays = 365;
    public const int MaxSustainedWindowDays = 90;
    public const int MaxExtraAgents = 5;
    public const decimal MaxCostUsd = 100_000m;

    /// <summary>Returns null when valid, otherwise a human-readable reason.</summary>
    public static string? Validate(MetricsSettingsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (update.MinCompletedTasks < 1 || update.MinCompletedTasks > MaxMinCompletedTasks)
        {
            return $"The minimum completed sample must be between 1 and {MaxMinCompletedTasks}.";
        }

        if (update.LookbackDays < 1 || update.LookbackDays > MaxLookbackDays)
        {
            return $"The lookback window must be between 1 and {MaxLookbackDays} days.";
        }

        if (update.SustainedWindowDays < 1 || update.SustainedWindowDays > MaxSustainedWindowDays)
        {
            return $"The sustained window must be between 1 and {MaxSustainedWindowDays} days.";
        }

        if (update.SustainedWindowDays > update.LookbackDays)
        {
            return "The sustained window cannot be longer than the lookback window.";
        }

        if (update.UtilizationThresholdPercent < 1 || update.UtilizationThresholdPercent > 100)
        {
            return "The utilization threshold must be between 1 and 100 percent.";
        }

        if (update.QueueWaitThresholdMinutes < 0 || update.QueueWaitThresholdMinutes > 1440)
        {
            return "The queue wait threshold must be between 0 and 1440 minutes.";
        }

        if (update.ExtraAgents < 1 || update.ExtraAgents > MaxExtraAgents)
        {
            return $"The proposed number of extra agents must be between 1 and {MaxExtraAgents}.";
        }

        if (update.AgentCostPerPeriodUsd < 0m || update.AgentCostPerPeriodUsd > MaxCostUsd)
        {
            return $"The fixed agent cost per period must be between 0 and {MaxCostUsd:0} USD.";
        }

        if (update.ValuePerCompletedTaskUsd < 0m || update.ValuePerCompletedTaskUsd > MaxCostUsd)
        {
            return $"The value per completed task must be between 0 and {MaxCostUsd:0} USD.";
        }

        return null;
    }
}
