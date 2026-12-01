using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

public enum LoopOutcomeKind
{
    /// <summary>The loop row is paused or stopped, or there is no project yet. Nothing was read from the queue.</summary>
    Idle,

    /// <summary>The work source returned an item. The run pipeline is owned by M2.5 and later.</summary>
    RanTask,

    /// <summary>The queue is empty but at least one run is still active, so the loop keeps polling.</summary>
    NoWork,

    /// <summary>The loop stopped itself; <see cref="LoopOutcome.StopReason"/> says why.</summary>
    Stopped
}

/// <summary>Result of one <see cref="SupervisorLoop.ExecuteOnceAsync"/> tick.</summary>
/// <remarks>
/// The outcome is a pure value: the loop has already persisted any project-loop transition it
/// decided on, so the worker only has to project the outcome into <see cref="SupervisorState"/>.
/// </remarks>
public sealed record LoopOutcome
{
    private LoopOutcome(
        LoopOutcomeKind kind,
        WorkItem? work,
        LoopStopReason? stopReason,
        string? stopDetail)
    {
        Kind = kind;
        Work = work;
        StopReason = stopReason;
        StopDetail = stopDetail;
    }

    public LoopOutcomeKind Kind { get; }

    /// <summary>The selected item when <see cref="Kind"/> is <see cref="LoopOutcomeKind.RanTask"/>.</summary>
    public WorkItem? Work { get; }

    /// <summary>The reason persisted to the project loop when <see cref="Kind"/> is <see cref="LoopOutcomeKind.Stopped"/>.</summary>
    public LoopStopReason? StopReason { get; }

    /// <summary>The human-readable detail persisted with <see cref="StopReason"/>.</summary>
    public string? StopDetail { get; }

    public static LoopOutcome Idle { get; } = new(LoopOutcomeKind.Idle, null, null, null);

    public static LoopOutcome NoWork { get; } = new(LoopOutcomeKind.NoWork, null, null, null);

    public static LoopOutcome RanTask(WorkItem work) =>
        new(LoopOutcomeKind.RanTask, work, null, null);

    public static LoopOutcome Stopped(LoopStopReason reason, string? detail = null) =>
        new(LoopOutcomeKind.Stopped, null, reason, detail);
}
