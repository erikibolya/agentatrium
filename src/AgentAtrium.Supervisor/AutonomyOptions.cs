namespace AgentAtrium.Supervisor;

/// <summary>
/// Host limits for the deterministic autonomy scheduler. The values are read on every tick; a
/// manual start uses the defaults below when the caller does not supply its own window.
/// </summary>
public sealed class AutonomyOptions
{
    public const string SectionName = "Autonomy";

    /// <summary>How often the background scheduler resolves occurrences and advances sessions.</summary>
    public int TickSeconds { get; set; } = 30;

    /// <summary>
    /// How far back a tick may catch up a missed interval occurrence. Daily and weekly schedules
    /// use their own one-day/one-week lookback so the current local occurrence is never lost; a
    /// one-off schedule resolves from its start.
    /// </summary>
    public int MissedGraceMinutes { get; set; } = 60;

    /// <summary>Default window for a manually started session.</summary>
    public int DefaultDurationMinutes { get; set; } = 60;

    /// <summary>Default hard spend cap for a manually started session.</summary>
    public decimal DefaultBudgetCapUsd { get; set; } = 25m;

    /// <summary>Default proposal cap for a manually started session.</summary>
    public int DefaultMaxProposals { get; set; } = 1;
}
