namespace AgentAtrium.Core.Domain;

/// <summary>
/// The bounded input ranges shared by the schedule dialog, the HTTP API and the autonomy runner.
/// They are deliberately small and explicit so server validation and the rendered controls agree.
/// </summary>
public static class AutonomyScheduleLimits
{
    public const int MinDurationMinutes = 1;
    public const int MaxDurationMinutes = 480;

    public const int MinMaxProposals = 0;
    public const int MaxMaxProposals = 10;

    public const decimal MinBudgetCapUsd = 0m;
    public const decimal MaxBudgetCapUsd = 1_000_000m;

    public const int MinIntervalMinutes = 1;
    public const int MaxIntervalMinutes = 10_080;

    /// <summary>A session is "ending" when its window closes within this many minutes.</summary>
    public const int EndingSoonMinutes = 5;

    public const int MaxObjectiveLength = 8000;
    public const int MaxNameLength = 200;

    public static bool IsValidDuration(int durationMinutes) =>
        durationMinutes is >= MinDurationMinutes and <= MaxDurationMinutes;

    public static bool IsValidMaxProposals(int maxProposals) =>
        maxProposals is >= MinMaxProposals and <= MaxMaxProposals;

    public static bool IsValidBudgetCap(decimal budgetCapUsd) =>
        budgetCapUsd is >= MinBudgetCapUsd and <= MaxBudgetCapUsd;

    public static bool IsValidInterval(int intervalMinutes) =>
        intervalMinutes is >= MinIntervalMinutes and <= MaxIntervalMinutes;
}
