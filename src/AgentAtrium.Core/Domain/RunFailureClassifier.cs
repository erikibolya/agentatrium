using AgentAtrium.Core.Processes;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// The one definition of a run failure that belongs to the infrastructure rather than to the task.
/// The agent never got a fair attempt: a worker or OpenCode lane timeout/unavailability, the run
/// deadline expiring while the lane was unreachable, a worktree repair failure, a verify build
/// stopped by a locked worktree DLL (MSB3026/MSB3027), or the queue losing/expiring the task lease.
/// Infrastructure failures are retried on their own budget and do not spend a normal agent
/// attempt; only repeated infrastructure failures block the task.
/// </summary>
/// <remarks>
/// <see cref="RunFailureReason.LeaseExpired"/> and <see cref="RunFailureReason.LeaseLost"/> are
/// deliberately infrastructure. <c>LeaseExpired</c> is written by queue recovery when a worker
/// stopped renewing its lease, and <c>LeaseLost</c> is written by the executor when a renewal
/// reports that the lease is gone. Neither can be produced by a genuine code, prompt or verify
/// failure. Worktree failures happen before the agent can edit anything, and a locked worktree
/// DLL is a stale test-host condition, not a code failure. None of them may make the supervisor
/// stop the project loop as a repeated agent failure; the queue recovery and the task
/// infrastructure budget own that disposition.
/// </remarks>
public static class RunFailureClassifier
{
    /// <summary>
    /// The persisted <see cref="Run.FailureReason"/> names that <see cref="IsInfrastructure(RunFailureReason)"/>
    /// classifies as infrastructure. EF queries use this list so the supervisor failure streak and
    /// platform maintenance share the same definition without loading every run.
    /// </summary>
    public static IReadOnlyList<string> InfrastructureReasonNames { get; } =
        Enum.GetValues<RunFailureReason>()
            .Where(IsInfrastructure)
            .Select(reason => reason.ToString())
            .ToArray();

    /// <summary>
    /// True when the run failure is infrastructure-shaped and must not spend the task's agent
    /// attempt or count as a task-attributable failure in a repeated-failure streak.
    /// </summary>
    public static bool IsInfrastructure(RunFailureReason reason) =>
        reason is RunFailureReason.Timeout
            or RunFailureReason.Infrastructure
            or RunFailureReason.LeaseExpired
            or RunFailureReason.LeaseLost
            or RunFailureReason.WorktreeFailed;

    /// <summary>
    /// True when the persisted <see cref="Run.FailureReason"/> string is an infrastructure reason.
    /// An unknown or empty value is not treated as infrastructure, so a legacy reason still counts
    /// as a task-attributable failure.
    /// </summary>
    public static bool IsInfrastructure(string? persistedReason) =>
        persistedReason is not null &&
        InfrastructureReasonNames.Contains(persistedReason, StringComparer.Ordinal);

    /// <summary>
    /// True when a persisted run failure is infrastructure-shaped. In addition to the reason names,
    /// a legacy <see cref="RunFailureReason.VerifyFailed"/> row whose feedback names an MSBuild
    /// worktree-DLL lock (MSB3026/MSB3027) is infrastructure because a real verify failure is
    /// task-attributable and must still break the streak and stop the loop.
    /// </summary>
    public static bool IsInfrastructure(string? persistedReason, string? feedback) =>
        IsInfrastructure(persistedReason) ||
        (string.Equals(
             persistedReason,
             nameof(RunFailureReason.VerifyFailed),
             StringComparison.Ordinal) &&
         VerifyFailureClassifier.IsLockedWorktreeOutput(feedback));
}
