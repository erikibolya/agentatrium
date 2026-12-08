using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Queue;

/// <summary>
/// The one definition of an exhausted task attempt budget.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TaskItem"/> carries three counters that are not interchangeable:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <see cref="TaskItem.Attempts"/> is the monotonic claim sequence and the run attempt number. It
/// grows on every claim, including an infrastructure retry, and is never compared with
/// <see cref="TaskItem.MaxAttempts"/>.
/// </description></item>
/// <item><description>
/// <see cref="TaskItem.AgentAttempts"/> is the normal, user-visible agent budget. A claim spends
/// one, and an infrastructure requeue gives it back. This is the only counter that decides whether
/// a task may be claimed again.
/// </description></item>
/// <item><description>
/// <see cref="TaskItem.InfrastructureAttempts"/> is the separate infrastructure budget for worker,
/// OpenCode, timeout and expired-lease failures. It never spends the agent budget.
/// </description></item>
/// </list>
/// <para>
/// A task whose <see cref="TaskItem.AgentAttempts"/> is at or above
/// <see cref="TaskItem.MaxAttempts"/> must be <see cref="WorkItemStatus.Blocked"/> with
/// <see cref="TaskStopReason.MaxAttempts"/>, never left Ready where the claim predicate silently
/// skips it. A zero or negative <see cref="TaskItem.MaxAttempts"/> is treated as exhausted, so a
/// hand-repaired row is repaired into the same visible Needs Attention state instead of vanishing
/// from the queue.
/// </para>
/// </remarks>
public static class TaskAttemptBudget
{
    /// <summary>The fallback budget used when a hand-repaired task has a non-positive maximum.</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>Whether the normal agent attempt budget has been spent.</summary>
    public static bool IsAgentBudgetExhausted(int agentAttempts, int maxAttempts) =>
        agentAttempts >= maxAttempts;

    /// <summary>Whether <paramref name="task"/> has spent its normal agent attempt budget.</summary>
    public static bool IsAgentBudgetExhausted(TaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return IsAgentBudgetExhausted(task.AgentAttempts, task.MaxAttempts);
    }

    /// <summary>
    /// Whether the queue may claim <paramref name="task"/> right now, before dependencies, scope
    /// and pending backoff are considered.
    /// </summary>
    public static bool HasAgentBudget(TaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return !IsAgentBudgetExhausted(task);
    }

    /// <summary>
    /// The persisted <see cref="TaskItem.StopDetail"/> for an exhausted task. It names both the
    /// agent attempts and the monotonic claim sequence so a human can tell a real budget stop from
    /// infrastructure retries that inflated <see cref="TaskItem.Attempts"/>.
    /// </summary>
    public static string ExhaustedDetail(int agentAttempts, int maxAttempts, int claimSequence) =>
        $"The agent attempt budget is exhausted after {agentAttempts} of {maxAttempts} attempts "
        + $"(claim sequence {claimSequence}); the task was blocked instead of left Ready, where the "
        + "queue could never claim it. A human retry grants a fresh agent budget.";

    /// <summary>
    /// A <see cref="TaskItem.MaxAttempts"/> that cannot bound a claim. Retry repairs it to
    /// <see cref="DefaultMaxAttempts"/> so a direct retry never creates another unclaimable row.
    /// </summary>
    public static int NormalizeMaxAttempts(int maxAttempts) =>
        maxAttempts > 0 ? maxAttempts : DefaultMaxAttempts;
}
