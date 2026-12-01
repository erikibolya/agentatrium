using System.Globalization;

namespace AgentAtrium.Core.Domain;

/// <summary>Which budget stopped a project loop, if any.</summary>
public enum LoopBudgetGate
{
    /// <summary>Neither budget is exhausted.</summary>
    None,

    /// <summary>The project-wide terminal run cost reached <see cref="Project.BudgetUsd"/>.</summary>
    Project,

    /// <summary>The terminal run cost started today reached <see cref="Project.DailyBudgetUsd"/>.</summary>
    Daily
}

/// <summary>
/// Pure result of the budget gate. <see cref="Detail"/> is the human-readable stop detail; it is
/// empty when <see cref="Gate"/> is <see cref="LoopBudgetGate.None"/>.
/// </summary>
public readonly record struct LoopBudgetDecision(
    LoopBudgetGate Gate,
    decimal SpentUsd,
    decimal? LimitUsd,
    string Detail)
{
    /// <summary>Whether a budget is exhausted and the loop must stop.</summary>
    public bool Exhausted => Gate != LoopBudgetGate.None;

    /// <summary>The no-stop decision.</summary>
    public static LoopBudgetDecision None { get; } =
        new(LoopBudgetGate.None, 0m, null, string.Empty);
}

/// <summary>
/// The supervisor's decimal budget arithmetic. It is deliberately pure and separate from the
/// database queries so the boundary behaviour (below, equal, above) is unit-testable: a budget is
/// exhausted when the spend is greater than or equal to the limit.
/// </summary>
/// <remarks>
/// Money is <see cref="decimal"/> end to end; never double. The project budget is checked first,
/// then the daily budget, so a loop that exhausts both reports the project-wide reason.
/// </remarks>
public static class LoopBudgetCalculator
{
    /// <summary>
    /// Evaluates the project and daily budgets.
    /// </summary>
    /// <param name="totalSpentUsd">Persisted cost of every terminal run in the project.</param>
    /// <param name="projectBudgetUsd">The project-wide hard limit. Zero allows no spend; a negative value is invalid.</param>
    /// <param name="spentTodayUsd">Persisted cost of terminal runs started in the current UTC day.</param>
    /// <param name="dailyBudgetUsd">
    /// The optional daily hard limit; null disables the daily gate. Zero allows no spend today; a
    /// negative value is invalid.
    /// </param>
    /// <remarks>
    /// Policy for invalid data (there is no settings UI yet): a negative limit is treated as an
    /// exhausted budget with an explicit "invalid" detail, so no run can start under a nonsensical
    /// limit and the board can explain the stop. Zero is a valid hard "no spend" budget and is
    /// exhausted at equality. The supervisor never throws from a budget check; a throw would turn
    /// the tick into an endless worker retry.
    /// </remarks>
    public static LoopBudgetDecision Evaluate(
        decimal totalSpentUsd,
        decimal projectBudgetUsd,
        decimal spentTodayUsd,
        decimal? dailyBudgetUsd)
    {
        if (projectBudgetUsd < 0m)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Project,
                totalSpentUsd,
                projectBudgetUsd,
                $"The project budget of ${Format(projectBudgetUsd)} is invalid (negative); no work may start.");
        }

        if (totalSpentUsd >= projectBudgetUsd)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Project,
                totalSpentUsd,
                projectBudgetUsd,
                $"The project budget of ${Format(projectBudgetUsd)} is exhausted: ${Format(totalSpentUsd)} spent by terminal runs.");
        }

        if (dailyBudgetUsd is < 0m)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Daily,
                spentTodayUsd,
                dailyBudgetUsd,
                $"The daily budget of ${Format(dailyBudgetUsd.Value)} is invalid (negative); no work may start.");
        }

        if (dailyBudgetUsd is { } daily && spentTodayUsd >= daily)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Daily,
                spentTodayUsd,
                daily,
                $"The daily budget of ${Format(daily)} is exhausted: ${Format(spentTodayUsd)} spent today (UTC).");
        }

        return LoopBudgetDecision.None;
    }

    private static string Format(decimal value) =>
        value.ToString("0.00##", CultureInfo.InvariantCulture);
}
