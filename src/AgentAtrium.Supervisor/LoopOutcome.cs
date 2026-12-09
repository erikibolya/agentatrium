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
    /// Nothing ran, but the loop must keep polling: a run is still active, a ready task waits for
    /// its retry backoff, a review is due, or a role/capacity/dependency wait holds the work.
    /// <see cref="LoopOutcome.NoWorkDetail"/> explains which.
    /// </summary>
    NoWork,

    /// <summary>The loop stopped itself; <see cref="LoopOutcome.StopReason"/> says why.</summary>
    Stopped
}

/// <summary>
/// Why a <see cref="LoopOutcomeKind.NoWork"/> tick is waiting. It is a status hint, not durable
/// state; the project loop stays Running for every value.
/// </summary>
public enum LoopWaitKind
{
    None,

    /// <summary>A Ready task is held back by its retry backoff.</summary>
    Retry,

    /// <summary>
    /// A Review task is waiting for the reviewer lane or a human decision. The loop stays Running;
    /// this is not a retry backoff and the board shows "waiting for review".
    /// </summary>
    Review,

    /// <summary>A Ready task needs a same-role agent that the project roster does not have.</summary>
    RoleStaffing,

    /// <summary>
    /// Ready work targets a worker whose effective session capacity is already fully claimed. The
    /// task stays Ready and the loop stays Running; the worker/review lane frees a slot later.
    /// </summary>
    WorkerCapacity,

    /// <summary>
    /// Ready work is held back by an unfinished dependency or an earlier task in the same work
    /// scope. The queue cannot claim it yet; the loop stays Running until that earlier work
    /// finishes.
    /// </summary>
    Dependency,

    /// <summary>
    /// The project's remaining project or daily budget is held by in-flight builder reservations.
    /// The loop stays Running; the reservation settles when those runs persist their terminal cost.
    /// </summary>
    Budget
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
        ReviewGateResult? review = null,
        LoopWaitKind waitKind = LoopWaitKind.None)
    {
        Kind = kind;
        Work = work;
        RunOutcome = runOutcome;
        LifecycleResult = lifecycleResult;
        StopReason = stopReason;
        StopDetail = stopDetail;
        NoWorkDetail = noWorkDetail;
        Review = review;
        WaitKind = waitKind;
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
    /// Why a <see cref="LoopOutcomeKind.NoWork"/> tick is waiting: an active run, a retry backoff,
    /// a due review, a missing role, a full worker lane or an unfinished dependency. Null for
    /// every other outcome. This is a log/status hint, never durable state.
    /// </summary>
    public string? NoWorkDetail { get; }

    /// <summary>
    /// Classifies a <see cref="LoopOutcomeKind.NoWork"/> tick so the worker can show a precise
    /// status (retry backoff, human review or a missing role) instead of one generic "waiting".
    /// </summary>
    public LoopWaitKind WaitKind { get; }

    public static LoopOutcome Idle { get; } = new(LoopOutcomeKind.Idle, null, null, null, null, null, null);

    public static LoopOutcome NoWork { get; } = new(LoopOutcomeKind.NoWork, null, null, null, null, null, null);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick that is waiting for a retry backoff. The loop
    /// stays Running; the worker only projects the detail into its in-memory status.
    /// </summary>
    public static LoopOutcome WaitingForRetry(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.Retry);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick that is waiting for a human review decision.
    /// Review is not an empty queue: the loop stays Running so a reject can wake it into the retry.
    /// </summary>
    public static LoopOutcome WaitingForReview(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.Review);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick whose Ready work needs a role with no agent.
    /// The loop stays Running so hiring an agent (which raises the signal) can pick it up.
    /// </summary>
    public static LoopOutcome WaitingForRole(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.RoleStaffing);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick whose Ready work targets a full worker lane. The
    /// loop stays Running, the task stays Ready and no session is created until capacity frees.
    /// </summary>
    public static LoopOutcome WaitingForWorkerLane(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.WorkerCapacity);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick whose Ready work waits for an unfinished
    /// dependency or an earlier same-scope task. The loop stays Running; the claim source cannot
    /// take the row until that earlier work finishes.
    /// </summary>
    public static LoopOutcome WaitingForDependency(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.Dependency);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick whose remaining project or daily budget is held
    /// by in-flight builder reservations. The loop stays Running; the next tick retries after the
    /// reservation is released.
    /// </summary>
    public static LoopOutcome WaitingForBudget(string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            waitKind: LoopWaitKind.Budget);

    public static LoopOutcome RanTask(
        WorkItem work,
        RunOutcome runOutcome,
        RunLifecycleResult lifecycleResult,
        ReviewGateResult? review = null) =>
        new(LoopOutcomeKind.RanTask, work, runOutcome, lifecycleResult, null, null, null, review);

    public static LoopOutcome Stopped(LoopStopReason reason, string? detail = null) =>
        new(LoopOutcomeKind.Stopped, null, null, null, reason, detail, null);

    /// <summary>
    /// A <see cref="LoopOutcomeKind.NoWork"/> tick that advanced one review in the reserved
    /// reviewer lane. The loop stays Running; the worker only projects the result and status hint.
    /// </summary>
    public static LoopOutcome Reviewed(ReviewGateResult review, string detail) =>
        new(
            LoopOutcomeKind.NoWork,
            null,
            null,
            null,
            null,
            null,
            detail,
            review,
            LoopWaitKind.Review);

    /// <summary>
    /// Attaches the reviewer result to an outcome that already ran the builder. The direct
    /// single-tick host path uses this after it has completed the builder pipeline and run the
    /// reviewer outside the builder slot.
    /// </summary>
    public LoopOutcome WithReview(ReviewGateResult review) =>
        new(
            Kind,
            Work,
            RunOutcome,
            LifecycleResult,
            StopReason,
            StopDetail,
            NoWorkDetail,
            review,
            WaitKind);
}
