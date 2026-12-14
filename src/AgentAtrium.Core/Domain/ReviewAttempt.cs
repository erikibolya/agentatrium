namespace AgentAtrium.Core.Domain;

/// <summary>The lifecycle of one durable reviewer attempt for a run.</summary>
public enum ReviewAttemptStatus
{
    /// <summary>The attempt holds the run's reviewer claim but no OpenCode session exists yet.</summary>
    Pending,

    /// <summary>The reviewer session exists and its prompt was sent; the verdict may still be pending.</summary>
    Prompted,

    /// <summary>The attempt produced a review verdict approval.</summary>
    Completed,

    /// <summary>The attempt produced a typed review error approval.</summary>
    Failed,

    /// <summary>The attempt was cancelled or its orphaned session could not be resumed.</summary>
    Interrupted
}

/// <summary>
/// Durable claim for the one reviewer session allowed per run. The row is written before any
/// OpenCode session is created, holds the session id across an app restart, and carries a lease so
/// a second app process can neither start a duplicate reviewer nor lose a reviewer that is still
/// running. Only <see cref="ReviewAttemptStatus.Pending"/> and
/// <see cref="ReviewAttemptStatus.Prompted"/> are active; a unique partial index enforces one active
/// row per run.
/// </summary>
public sealed class ReviewAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;

    /// <summary>The task that owns the run; kept for recovery queries without joining Runs.</summary>
    public Guid TaskId { get; set; }

    /// <summary>The worker that serves the reviewer session; null means server-local OpenCode.</summary>
    public Guid? WorkerId { get; set; }
    public WorkerNode? Worker { get; set; }

    /// <summary>The OpenCode reviewer session, recorded before the prompt is sent.</summary>
    public string? OpenCodeSessionId { get; set; }

    /// <summary>The directory OpenCode created the session in, as reported by the created session.</summary>
    public string? Directory { get; set; }

    public ReviewAttemptStatus Status { get; set; } = ReviewAttemptStatus.Pending;

    /// <summary>One-based reviewer attempt within the run; retries after a typed error increment it.</summary>
    public int Attempt { get; set; } = 1;

    /// <summary>Identity of the process/claim holder that may write the verdict for this attempt.</summary>
    public string LeaseOwner { get; set; } = string.Empty;

    /// <summary>After this instant another process may take over the attempt and resume it.</summary>
    public DateTimeOffset LeaseExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}
