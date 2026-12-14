using System.Globalization;

namespace AgentAtrium.Core.Domain;

/// <summary>Which budget stopped a project loop, if any.</summary>
public enum LoopBudgetGate
{
    /// <summary>No budget is exhausted.</summary>
    None,

    /// <summary>The task's terminal run cost reached <see cref="TaskItem.BudgetUsd"/>.</summary>
    Task,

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
/// Money is <see cref="decimal"/> end to end; never double. The combined evaluation checks the
/// narrowest limit first: the task, then the project, then the daily budget, so the first exhausted
/// scope wins and is reported. Equality is exhausted for every scope.
/// </remarks>
public static class LoopBudgetCalculator
{
    /// <summary>
    /// Evaluates a single task's hard cap. A null cap disables the task gate; zero allows no spend;
    /// a negative value is invalid and is treated as an exhausted task budget.
    /// </summary>
    /// <param name="taskSpentUsd">Persisted cost of every terminal run of the task.</param>
    /// <param name="taskBudgetUsd">The optional per-task limit. Null disables the gate.</param>
    public static LoopBudgetDecision EvaluateTask(decimal taskSpentUsd, decimal? taskBudgetUsd)
    {
        if (taskBudgetUsd is null)
        {
            return LoopBudgetDecision.None;
        }

        if (taskBudgetUsd is < 0m)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Task,
                taskSpentUsd,
                taskBudgetUsd,
                $"The task budget of ${Format(taskBudgetUsd.Value)} is invalid (negative); no work may start.");
        }

        if (taskSpentUsd >= taskBudgetUsd)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Task,
                taskSpentUsd,
                taskBudgetUsd,
                $"The task budget of ${Format(taskBudgetUsd.Value)} is exhausted: ${Format(taskSpentUsd)} spent by terminal runs.");
        }

        return LoopBudgetDecision.None;
    }

    /// <summary>
    /// Evaluates the task, project and daily budgets as one decision. The narrowest scope wins:
    /// task, then project, then daily. <paramref name="taskBudgetUsd"/> null disables the task gate.
    /// </summary>
    public static LoopBudgetDecision Evaluate(
        decimal totalSpentUsd,
        decimal projectBudgetUsd,
        decimal spentTodayUsd,
        decimal? dailyBudgetUsd,
        decimal taskSpentUsd,
        decimal? taskBudgetUsd)
    {
        var task = EvaluateTask(taskSpentUsd, taskBudgetUsd);
        return task.Exhausted
            ? task
            : Evaluate(totalSpentUsd, projectBudgetUsd, spentTodayUsd, dailyBudgetUsd);
    }

    /// <summary>
    /// Evaluates the task, project and daily budgets with outstanding in-flight reservations added
    /// to the project and daily spend. The narrowest scope wins: task, then project, then daily.
    /// </summary>
    /// <remarks>
    /// Reservations are deliberately not added to <paramref name="taskSpentUsd"/>: a task has at
    /// most one active run, so its own reservation cannot race another claim, and counting the
    /// estimate against the task cap would block a legitimate run that fits the cap.
    /// </remarks>
    public static LoopBudgetDecision Evaluate(
        decimal totalSpentUsd,
        decimal reservedUsd,
        decimal projectBudgetUsd,
        decimal spentTodayUsd,
        decimal reservedTodayUsd,
        decimal? dailyBudgetUsd,
        decimal taskSpentUsd,
        decimal? taskBudgetUsd)
    {
        var task = EvaluateTask(taskSpentUsd, taskBudgetUsd);
        return task.Exhausted
            ? task
            : Evaluate(
                totalSpentUsd,
                reservedUsd,
                projectBudgetUsd,
                spentTodayUsd,
                reservedTodayUsd,
                dailyBudgetUsd);
    }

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
        decimal? dailyBudgetUsd) =>
        Evaluate(totalSpentUsd, 0m, projectBudgetUsd, spentTodayUsd, 0m, dailyBudgetUsd);

    /// <summary>
    /// Evaluates the project and daily budgets with outstanding in-flight reservations.
    /// </summary>
    /// <param name="totalSpentUsd">Persisted cost of every terminal run in the project.</param>
    /// <param name="reservedUsd">Budget held by outstanding builder-run reservations in the project.</param>
    /// <param name="projectBudgetUsd">The project-wide hard limit. Zero allows no spend; a negative value is invalid.</param>
    /// <param name="spentTodayUsd">Persisted cost of terminal runs started in the current UTC day.</param>
    /// <param name="reservedTodayUsd">Reserved budget for builder runs that started in the current UTC day.</param>
    /// <param name="dailyBudgetUsd">
    /// The optional daily hard limit; null disables the daily gate. Zero allows no spend today; a
    /// negative value is invalid.
    /// </param>
    /// <remarks>
    /// The counted spend is <paramref name="totalSpentUsd"/> + <paramref name="reservedUsd"/>
    /// (and the same pair for the day). A reservation is an estimate held for an in-flight run,
    /// so equality with a reservation is a real stop: the remaining budget is already committed.
    /// The detail says how much came from terminal runs and how much is reserved, so a wait or a
    /// stop caused by concurrency is explainable instead of looking like phantom spend.
    /// </remarks>
    public static LoopBudgetDecision Evaluate(
        decimal totalSpentUsd,
        decimal reservedUsd,
        decimal projectBudgetUsd,
        decimal spentTodayUsd,
        decimal reservedTodayUsd,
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

        var countedTotal = totalSpentUsd + reservedUsd;
        if (countedTotal >= projectBudgetUsd)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Project,
                countedTotal,
                projectBudgetUsd,
                reservedUsd > 0m
                    ? $"The project budget of ${Format(projectBudgetUsd)} is exhausted: ${Format(totalSpentUsd)} spent by terminal runs and ${Format(reservedUsd)} reserved by in-flight builder runs."
                    : $"The project budget of ${Format(projectBudgetUsd)} is exhausted: ${Format(totalSpentUsd)} spent by terminal runs.");
        }

        if (dailyBudgetUsd is < 0m)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Daily,
                spentTodayUsd,
                dailyBudgetUsd,
                $"The daily budget of ${Format(dailyBudgetUsd.Value)} is invalid (negative); no work may start.");
        }

        var countedToday = spentTodayUsd + reservedTodayUsd;
        if (dailyBudgetUsd is { } daily && countedToday >= daily)
        {
            return new LoopBudgetDecision(
                LoopBudgetGate.Daily,
                countedToday,
                daily,
                reservedTodayUsd > 0m
                    ? $"The daily budget of ${Format(daily)} is exhausted: ${Format(spentTodayUsd)} spent today (UTC) and ${Format(reservedTodayUsd)} reserved by in-flight builder runs."
                    : $"The daily budget of ${Format(daily)} is exhausted: ${Format(spentTodayUsd)} spent today (UTC).");
        }

        return LoopBudgetDecision.None;
    }

    private static string Format(decimal value) =>
        value.ToString("0.00##", CultureInfo.InvariantCulture);
}
