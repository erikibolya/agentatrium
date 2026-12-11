using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>
/// What <see cref="RunLifecycle.ApplyAsync"/> did with one <c>RunOutcome</c>.
/// </summary>
public enum RunLifecycleAction
{
    /// <summary>
    /// Nothing durable was written: the task or queue guard no longer matched, the run status is
    /// not terminal, or the outcome carries no task decision. A no-op is always safe to log and
    /// retry; it never blocks a task or touches an agent on its own.
    /// </summary>
    NoOp,

    /// <summary>A successful run moved the task <see cref="WorkItemStatus.Review"/> -> <see cref="WorkItemStatus.Done"/>.</summary>
    Completed,

    /// <summary>
    /// A successful run left the task in Review because the M3 reviewer gate is on (the default).
    /// The reviewer and the human decision are separate steps.
    /// </summary>
    ReviewPending,

    /// <summary>An orchestrator run completed the goal and inserted its child tasks.</summary>
    Delegated,

    /// <summary>A one-task plan changed the goal into that specialist task instead of creating a child.</summary>
    Reassigned,

    /// <summary>A succeeded read-only audit moved the audit task <see cref="WorkItemStatus.Running"/> -> Done.</summary>
    AuditCompleted,

    /// <summary>A failed attempt returned the task to the queue as <see cref="WorkItemStatus.Ready"/> with a backoff.</summary>
    Retried,

    /// <summary>A failed attempt exhausted its budget or needs configuration; the task is <see cref="WorkItemStatus.Blocked"/>.</summary>
    Blocked
}

/// <summary>
/// Result of one lifecycle application. The record reports what the durable rows now say; it does
/// not re-read them, so a caller that needs the persisted task or agent must load it.
/// </summary>
public sealed record RunLifecycleResult
{
    public required RunLifecycleAction Action { get; init; }

    /// <summary>The status the lifecycle planned to leave, or <see langword="null"/> for a no-op.</summary>
    public WorkItemStatus? FromStatus { get; init; }

    /// <summary>The status the lifecycle wrote, or <see langword="null"/> for a no-op.</summary>
    public WorkItemStatus? ToStatus { get; init; }

    /// <summary>The stop reason written with a blocked task.</summary>
    public TaskStopReason? StopReason { get; init; }

    /// <summary>Short human-readable explanation for logs and events.</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>The persisted run the outcome came from, when there was one.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Whether the run's agent instance was updated in this application.</summary>
    public bool AgentUpdated { get; init; }

    /// <summary>The run cost actually added to the agent in this application; zero on a no-op or a missing agent.</summary>
    public decimal CostAddedUsd { get; init; }
}
