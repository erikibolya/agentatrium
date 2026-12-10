using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>What platform maintenance should do with one project loop on this tick.</summary>
public enum LoopMaintenanceDisposition
{
    /// <summary>The loop is already running; there is nothing to recover.</summary>
    Running,

    /// <summary>A human, deploy or working-hours pause owns the loop; maintenance never resumes it.</summary>
    Paused,

    /// <summary>The loop is stopped and idle; it will start when work appears.</summary>
    AwaitingWork,

    /// <summary>The loop is stopped on a safety gate; a human must act.</summary>
    NeedsAttention,

    /// <summary>
    /// A human deliberately stopped the loop. It stays stopped with the typed reason, but the stop is
    /// not a fault, so it is not an attention state.
    /// </summary>
    StoppedByHuman,

    /// <summary>The loop stopped queue-empty and claimable work appeared.</summary>
    RestartQueueEmpty,

    /// <summary>The loop stopped on an infrastructure-shaped reason and the last runs were infrastructure failures.</summary>
    RestartInfrastructure,

    /// <summary>
    /// The loop is recoverable, but an active deployment drain blocks claims. The board reports
    /// this instead of <see cref="RestartQueueEmpty"/> or <see cref="RestartInfrastructure"/>, so
    /// it never claims a recovery the scheduler cannot perform until the drain ends.
    /// </summary>
    HeldByDrain
}

/// <summary>The typed result of classifying one project loop for platform maintenance.</summary>
public sealed record LoopMaintenanceDecision(
    LoopMaintenanceDisposition Disposition,
    string? TypedReason,
    string Detail)
{
    public bool ShouldRestart =>
        Disposition is LoopMaintenanceDisposition.RestartQueueEmpty
            or LoopMaintenanceDisposition.RestartInfrastructure;

    public bool NeedsAttention => Disposition == LoopMaintenanceDisposition.NeedsAttention;
}

/// <summary>
/// The deterministic recovery policy for stopped project loops. It restarts only the two shapes a
/// dead worker or an empty queue left behind: a queue-empty stop with claimable work, or a typed
/// infrastructure stop whose last terminal runs are infrastructure-shaped
/// (<c>LeaseExpired</c>/<c>LeaseLost</c>/<c>Timeout</c>/<c>Infrastructure</c>). A repeated-failure
/// stop is restarted only when its durable run evidence is likewise infrastructure-only, which
/// lets platform maintenance recover a loop already stopped by a worker outage under the old
/// classification. A genuine repeated failure, no-progress, budget, deadline and a blocked review
/// (a merge failure or a reviewer configuration failure) stay stopped and are reported as Needs
/// Attention with their typed reason; a deliberate human stop stays stopped with its typed reason
/// but is a normal state, not a fault.
/// </summary>
public static class LoopMaintenancePolicy
{
    public static LoopMaintenanceDecision Classify(
        LoopStatus status,
        LoopStopReason? stopReason,
        bool hasClaimableWork,
        bool lastTerminalRunsAreInfrastructure,
        TaskStopReason? blockedReviewAttentionReason)
    {
        if (status == LoopStatus.Running)
        {
            return new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.Running,
                null,
                "The loop is running.");
        }

        if (status == LoopStatus.Paused)
        {
            return new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.Paused,
                stopReason?.ToString(),
                "The loop is paused; platform maintenance never resumes a human, deploy or working-hours pause.");
        }

        // Every deliberate safety gate wins over an infrastructure reading, except that a
        // repeated-failure stop is re-examined against the durable run evidence: under the old
        // classification a worker outage could stop the loop after lease expiries, and those runs
        // must stay recoverable by maintenance. A genuine repeated failure has no infrastructure
        // evidence and stays stopped.
        switch (stopReason)
        {
            case LoopStopReason.RepeatedFailure when lastTerminalRunsAreInfrastructure:
                return new LoopMaintenanceDecision(
                    LoopMaintenanceDisposition.RestartInfrastructure,
                    LoopStopReason.RepeatedFailure.ToString(),
                    "The loop is stopped after repeated terminal failures, but its last terminal runs were lease-expiry, lease-loss, timeout or infrastructure failures; maintenance restarts it on the infrastructure budget.");
            case LoopStopReason.RepeatedFailure:
                return Attention(
                    LoopStopReason.RepeatedFailure,
                    "The loop is stopped after repeated terminal failures; a human must repair the work and Start it.");
            case LoopStopReason.NoProgress:
                return Attention(
                    LoopStopReason.NoProgress,
                    "The loop is stopped because no task reached Done inside the no-progress window; a human must repair it and Start it.");
            case LoopStopReason.BudgetExhausted:
                return Attention(
                    LoopStopReason.BudgetExhausted,
                    "The loop is stopped on its budget gate; a human must raise the budget and Start it.");
            case LoopStopReason.Deadline:
                return Attention(
                    LoopStopReason.Deadline,
                    "The loop reached its deadline; a human must Start it again.");
            case LoopStopReason.StoppedByHuman:
                return new LoopMaintenanceDecision(
                    LoopMaintenanceDisposition.StoppedByHuman,
                    LoopStopReason.StoppedByHuman.ToString(),
                    "The loop was stopped by a human; platform maintenance never overrides that stop.");
            case LoopStopReason.PausedByHuman:
            case LoopStopReason.PausedForDeploy:
                return new LoopMaintenanceDecision(
                    LoopMaintenanceDisposition.Paused,
                    stopReason.ToString(),
                    "The loop is paused; platform maintenance never resumes it.");
        }

        // A queue-empty stop is recoverable only when work exists. A project whose only blocked
        // task is a review failure or a reviewer configuration failure is reported with that typed
        // reason instead. The task-level block never stops the whole project for one review.
        if (stopReason is null or LoopStopReason.QueueEmpty or LoopStopReason.None)
        {
            if (hasClaimableWork)
            {
                return new LoopMaintenanceDecision(
                    LoopMaintenanceDisposition.RestartQueueEmpty,
                    LoopStopReason.QueueEmpty.ToString(),
                    "Claimable work appeared while the loop was stopped queue-empty.");
            }

            if (blockedReviewAttentionReason is { } reviewReason)
            {
                return Attention(
                    reviewReason,
                    reviewReason == TaskStopReason.ReviewerConfigFailed
                        ? "A reviewer configuration or run-evidence failure is blocked and needs a human; the loop has no other claimable work."
                        : "A review merge failed and needs a human; the loop has no other claimable work.");
            }

            return new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.AwaitingWork,
                stopReason?.ToString(),
                "The loop is stopped with no claimable work; it will restart when work appears.");
        }

        // OpenCodeUnavailable, UnexpectedError, MaxAttempts and any future infrastructure-shaped
        // value restart only when the durable run evidence says the agent never got a fair attempt.
        if (lastTerminalRunsAreInfrastructure)
        {
            return new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.RestartInfrastructure,
                stopReason.ToString(),
                "The loop stopped on an infrastructure reason and its last terminal runs were lease-expiry or infrastructure failures.");
        }

        return Attention(
            stopReason.Value,
            "The loop is stopped on a reason that is not backed by infrastructure-only terminal runs; a human must act.");
    }

    private static LoopMaintenanceDecision Attention(
        LoopStopReason reason,
        string detail) =>
        new(LoopMaintenanceDisposition.NeedsAttention, reason.ToString(), detail);

    private static LoopMaintenanceDecision Attention(
        TaskStopReason reason,
        string detail) =>
        new(LoopMaintenanceDisposition.NeedsAttention, reason.ToString(), detail);
}
