namespace AgentAtrium.Core.Domain;

/// <summary>
/// The lifecycle of one deployment drain. A drain pauses every running project loop and blocks
/// new claims while the deployer refreshes the app image.
/// </summary>
/// <remarks>
/// The row is durable on purpose: the process that owns the drain restarts with the new image, so
/// the next process must be able to see that loops were paused for a deploy and resume them. The
/// row never replaces the project loop rows; it records which projects this drain paused.
/// </remarks>
public enum MaintenanceDrainState
{
    /// <summary>Claims are blocked and the drain is waiting for active work to finish.</summary>
    Draining,

    /// <summary>No active run or reviewer session remains; the deploy may restart the app.</summary>
    Ready,

    /// <summary>The wait deadline elapsed while work was still active. Loops stay paused.</summary>
    TimedOut,

    /// <summary>The deploy was cancelled or the drain was explicitly rolled back; loops were resumed.</summary>
    Aborted,

    /// <summary>A (new) app process resumed the loops this drain paused.</summary>
    Resumed
}

/// <summary>One durable deployment-drain request.</summary>
public sealed class MaintenanceDrain
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public MaintenanceDrainState State { get; set; } = MaintenanceDrainState.Draining;

    /// <summary>The actor that requested the drain, for example <c>ci-deploy</c> or <c>human</c>.</summary>
    public string Actor { get; set; } = string.Empty;

    /// <summary>
    /// Identity of the app process that created the drain. A process with a different identity is a
    /// new container and may resume the loops after the deploy.
    /// </summary>
    public string InstanceId { get; set; } = string.Empty;

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset DeadlineAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Human-readable detail for the deploy report (ready, timeout, abort or resume).</summary>
    public string? Message { get; set; }

    /// <summary>Active runs and reviewer sessions observed when the drain began.</summary>
    public int InitialActiveRunCount { get; set; }
    public int InitialReviewerSessionCount { get; set; }

    /// <summary>The projects whose loops this drain paused. Only these are resumed.</summary>
    public List<Guid> PausedProjectIds { get; set; } = [];

    public DateTimeOffset? ResumedAt { get; set; }
    public string? ResumedBy { get; set; }
}
