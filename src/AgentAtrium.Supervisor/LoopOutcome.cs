using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;

namespace AgentAtrium.Supervisor;

public enum LoopOutcomeKind
{
    /// <summary>The loop row is paused or stopped, or there is no project yet. Nothing was read from the queue.</summary>
    Idle,

    /// <summary>The work source returned a claim, the pipeline ran and the lifecycle applied its outcome.</summary>
    RanTask,

    /// <summary>The queue is empty but at least one run is still active, so the loop keeps polling.</summary>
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
        string? stopDetail)
    {
        Kind = kind;
        Work = work;
        RunOutcome = runOutcome;
        LifecycleResult = lifecycleResult;
        StopReason = stopReason;
        StopDetail = stopDetail;
    }

    public LoopOutcomeKind Kind { get; }

    /// <summary>The selected item when <see cref="Kind"/> is <see cref="LoopOutcomeKind.RanTask"/>.</summary>
    public WorkItem? Work { get; }

    /// <summary>The executor outcome for the claimed task, when the pipeline ran.</summary>
    public RunOutcome? RunOutcome { get; }

    /// <summary>What the lifecycle applied after the executor, when the pipeline ran.</summary>
    public RunLifecycleResult? LifecycleResult { get; }

    /// <summary>The reason persisted to the project loop when <see cref="Kind"/> is <see cref="LoopOutcomeKind.Stopped"/>.</summary>
    public LoopStopReason? StopReason { get; }

    /// <summary>The human-readable detail persisted with <see cref="StopReason"/>.</summary>
    public string? StopDetail { get; }

    public static LoopOutcome Idle { get; } = new(LoopOutcomeKind.Idle, null, null, null, null, null);

    public static LoopOutcome NoWork { get; } = new(LoopOutcomeKind.NoWork, null, null, null, null, null);

    public static LoopOutcome RanTask(
        WorkItem work,
        RunOutcome runOutcome,
        RunLifecycleResult lifecycleResult) =>
        new(LoopOutcomeKind.RanTask, work, runOutcome, lifecycleResult, null, null);

    public static LoopOutcome Stopped(LoopStopReason reason, string? detail = null) =>
        new(LoopOutcomeKind.Stopped, null, null, null, reason, detail);
}
