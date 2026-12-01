using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;

namespace AgentAtrium.Supervisor;

public enum LoopOutcomeKind
{
    /// <summary>The loop row is paused or stopped, or there is no project yet. Nothing was read from the queue.</summary>
    Idle,

    /// <summary>The work source returned a claim, the pipeline ran and the lifecycle applied its outcome.</summary>
    RanTask,

    /// <summary>
    /// Nothing ran, but the loop must keep polling: a run is still active, or a ready task is
    /// waiting for its retry backoff. <see cref="LoopOutcome.NoWorkDetail"/> explains which.
    /// </summary>
    NoWork,

    /// <summary>The loop stopped itself; <see cref="LoopOutcome.StopReason"/> says why.</summary>
    Stopped
}

/// <summary>Result of one <see cref="SupervisorLoop.ExecuteOnceAsync"/> tick.</summary>
/// <remarks>
/// The outcome is a pure value: the loop has already persisted any project-loop transition it
/// decided on and, for <see cref="LoopOutcomeKind.RanTask"/>, already ran the executor and applied
/// the lifecycle. The worker only has to project the outcome into <see cref="SupervisorState"/>.
/// </remarks>
public sealed record LoopOutcome
{
    private LoopOutcome(
        LoopOutcomeKind kind,
        WorkItem? work,
        RunOutcome? runOutcome,
        RunLifecycleResult? lifecycleResult,
        LoopStopReason? stopReason,
        string? stopDetail,
        string? noWorkDetail,
        ReviewGateResult? review = null)
    {
        Kind = kind;
        Work = work;
        RunOutcome = runOutcome;
        LifecycleResult = lifecycleResult;
        StopReason = stopReason;
        StopDetail = stopDetail;
        NoWorkDetail = noWorkDetail;
        Review = review;
    }

    public LoopOutcomeKind Kind { get; }

    /// <summary>The selected item when <see cref="Kind"/> is <see cref="LoopOutcomeKind.RanTask"/>.</summary>
    public WorkItem? Work { get; }

    /// <summary>The executor outcome for the claimed task, when the pipeline ran.</summary>
    public RunOutcome? RunOutcome { get; }

    /// <summary>What the lifecycle applied after the executor, when the pipeline ran.</summary>
    public RunLifecycleResult? LifecycleResult { get; }

    /// <summary>
    /// What the reviewer gate produced after a review-pending success, when the pipeline ran. A
    /// skipped or missing review is not a failure; the task remains in Review for a human.
    /// </summary>
    public ReviewGateResult? Review { get; }

    /// <summary>The reason persisted to the project loop when <see cref="Kind"/> is <see cref="LoopOutcomeKind.Stopped"/>.</summary>
    public LoopStopReason? StopReason { get; }

    /// <summary>The human-readable detail persisted with <see cref="StopReason"/>.</summary>
    public string? StopDetail { get; }

    /// <summary>
    /// Why a <see cref="LoopOutcomeKind.NoWork"/> tick is waiting: an active run or a retry
    /// backoff. Null for every other outcome. This is a log/status hint, never durable state.
    /// </summary>
    public string? NoWorkDetail { get; }

    public static LoopOutcome Idle { get; } = new(LoopOutcomeKind.Idle, null, null, null, null, null, null);

    public static LoopOutcome NoWork { get; } = new(LoopOutcomeKind.NoWork, null, null, null, null, null, null);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick that is waiting for a retry backoff. The loop
    /// stays Running; the worker only projects the detail into its in-memory status.
    /// </summary>
    public static LoopOutcome WaitingForRetry(string detail) =>
        new(LoopOutcomeKind.NoWork, null, null, null, null, null, detail);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick that is waiting for a human review decision.
    /// Review is not an empty queue: the loop stays Running so a reject can wake it into the retry.
    /// </summary>
    public static LoopOutcome WaitingForReview(string detail) =>
        new(LoopOutcomeKind.NoWork, null, null, null, null, null, detail);

    public static LoopOutcome RanTask(
        WorkItem work,
        RunOutcome runOutcome,
        RunLifecycleResult lifecycleResult,
        ReviewGateResult? review = null) =>
        new(LoopOutcomeKind.RanTask, work, runOutcome, lifecycleResult, null, null, null, review);

    public static LoopOutcome Stopped(LoopStopReason reason, string? detail = null) =>
        new(LoopOutcomeKind.Stopped, null, null, null, reason, detail, null);
}
