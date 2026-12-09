using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;

namespace AgentAtrium.Supervisor;

/// <summary>What one reviewer gate pass produced. The task always stays in Review.</summary>
public enum ReviewGateOutcome
{
    /// <summary>The outcome was not a successful run or had no run row; no review was started.</summary>
    Skipped,

    /// <summary>The reviewer parsed an approve verdict. It is evidence for the human decision.</summary>
    Approved,

    /// <summary>The reviewer parsed a reject verdict. It is evidence for the human decision.</summary>
    Rejected,

    /// <summary>The reviewer could not produce a valid verdict; no approval was recorded.</summary>
    Error,

    /// <summary>
    /// Another process or tick owns the run's durable reviewer attempt. The caller must not start
    /// a second session; it waits for the owner's verdict or retries after the lease expires.
    /// </summary>
    Conflict
}

/// <summary>Result of one reviewer gate pass.</summary>
public sealed record ReviewGateResult(
    ReviewGateOutcome Outcome,
    Guid? ApprovalId,
    ReviewVerdictResult? Verdict,
    string? ErrorCode,
    string? Error,
    string? Summary)
{
    public static ReviewGateResult Skipped { get; } = new(
        ReviewGateOutcome.Skipped,
        null,
        null,
        null,
        null,
        null);

    /// <summary>
    /// Another owner holds the durable reviewer attempt. No approval and no session were created
    /// by this pass; the review policy must not be applied to a verdict that is still in flight.
    /// </summary>
    public static ReviewGateResult InProgress(string message) => new(
        ReviewGateOutcome.Conflict,
        null,
        null,
        ReviewErrorCodes.InProgress,
        message,
        null);

    /// <summary>The durable claim was lost before the verdict could be persisted.</summary>
    public static ReviewGateResult ClaimLost(string message) => new(
        ReviewGateOutcome.Conflict,
        null,
        null,
        ReviewErrorCodes.ClaimLost,
        message,
        null);

    public bool IsError => Outcome == ReviewGateOutcome.Error;

    public bool IsConflict => Outcome == ReviewGateOutcome.Conflict;
}

/// <summary>
/// Runs the read-only reviewer session after a successful run and persists its structured verdict.
/// It never changes the task, the run or an agent: the task stays in Review until a human decides.
/// </summary>
public interface IReviewGate
{
    /// <summary>
    /// Reviews a succeeded <paramref name="outcome"/>. The method is idempotent per run: an existing
    /// <c>review</c> approval is returned instead of starting a second reviewer session. Expected
    /// reviewer failures are persisted as a typed error, never as an approval.
    /// </summary>
    Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reviews a succeeded run by task id, without a live queue claim. The supervisor uses this
    /// to recover a Review task whose process crashed before the verdict was written; the gate is
    /// idempotent per run, so an existing approval is returned instead of starting a second session.
    /// </summary>
    Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default);
}
