using AgentAtrium.Core.Delegation;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Runs;

/// <summary>
/// Result of one <c>RunExecutor.ExecuteAsync</c> attempt. It is a value, not a live entity: the
/// executor has already persisted the run status and evidence. On success the lease-guarded
/// transaction also moved the task to <see cref="WorkItemStatus.Review"/>; retry, review,
/// failure/blocking and agent-state updates belong to M2.11 and later.
/// </summary>
public sealed record RunOutcome
{
    /// <summary>The persisted run id, or <see langword="null"/> when no run row was created.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The terminal run status, or <see langword="null"/> when no run row was created.</summary>
    public RunStatus? Status { get; init; }

    /// <summary><see cref="RunFailureReason.None"/> for a succeeded run.</summary>
    public RunFailureReason FailureReason { get; init; } = RunFailureReason.None;

    /// <summary>Capped human-readable feedback for the next attempt or the reviewer.</summary>
    public string? Feedback { get; init; }

    /// <summary>The latest assistant summary, when OpenCode produced one.</summary>
    public string? Summary { get; init; }

    /// <summary>The commit the run left on its branch, when one was recorded.</summary>
    public string? CommitSha { get; init; }

    /// <summary>The worktree the run used, kept on failures for inspection.</summary>
    public string? WorktreePath { get; init; }

    /// <summary>The branch the run used; cleanup keeps it for review and retry.</summary>
    public string? BranchName { get; init; }

    /// <summary>
    /// True when a successful run already defines the task's terminal outcome instead of leaving
    /// it in Review. The orchestrator delegation path uses this to move the goal Running -> Done
    /// and insert its child tasks in the lifecycle transaction.
    /// </summary>
    public bool CompletesTask { get; init; }

    /// <summary>
    /// True when a succeeded read-only audit run owns the task's completion. The lifecycle moves
    /// the audit task Running -> Done without a reviewer, merge or review.pending event. It is
    /// separate from <see cref="CompletesTask"/> so an audit can never be mistaken for a
    /// delegation plan.
    /// </summary>
    public bool AuditCompleted { get; init; }

    /// <summary>The validated child tasks a successful orchestrator run delegates.</summary>
    public IReadOnlyList<DelegatedTaskSpec>? DelegatedTasks { get; init; }

    /// <summary>What the orchestrator decided to do with the goal.</summary>
    public DelegationDisposition DelegationDisposition { get; init; } = DelegationDisposition.Work;

    /// <summary>Files, tests or commands the orchestrator used for a non-work disposition.</summary>
    public string? DelegationEvidence { get; init; }

    public bool Succeeded => Status == RunStatus.Succeeded;

    /// <summary>An outcome for a request that never produced a run row.</summary>
    public static RunOutcome NotStarted(RunFailureReason reason, string feedback) =>
        new()
        {
            FailureReason = reason,
            Feedback = feedback
        };

    /// <summary>An outcome projected from one terminal run row.</summary>
    public static RunOutcome FromRun(Run run) =>
        new()
        {
            RunId = run.Id,
            Status = run.Status,
            FailureReason = ParseReason(run.FailureReason, run.Status),
            Feedback = run.Feedback,
            Summary = run.Summary,
            CommitSha = run.CommitSha,
            WorktreePath = run.WorktreePath,
            BranchName = run.BranchName
        };

    private static RunFailureReason ParseReason(string? value, RunStatus status)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return status is RunStatus.Succeeded or RunStatus.Starting or RunStatus.Running
                or RunStatus.WaitingForApproval
                ? RunFailureReason.None
                : RunFailureReason.Unexpected;
        }

        return Enum.TryParse<RunFailureReason>(value, ignoreCase: false, out var reason)
            ? reason
            : RunFailureReason.Unexpected;
    }
}
