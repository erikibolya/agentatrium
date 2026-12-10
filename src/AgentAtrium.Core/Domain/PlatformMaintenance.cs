namespace AgentAtrium.Core.Domain;

/// <summary>
/// Why a queued or running worker command was failed by platform maintenance instead of by the
/// worker. The value is persisted on the command so the server waiter and an operator can tell a
/// dead worker apart from a command that simply outlived its lease.
/// </summary>
public enum WorkerCommandFailureReason
{
    None,

    /// <summary>The worker has not sent a heartbeat inside the online window.</summary>
    WorkerOffline,

    /// <summary>The running command's lease expired before the worker posted a result.</summary>
    CommandLeaseExpired,

    /// <summary>
    /// The command's absolute deadline passed before a worker claimed it. The waiter that enqueued
    /// it is gone (for example after a server restart), so the command must not run later.
    /// </summary>
    WorkerCommandExpired,

    /// <summary>
    /// The worker instance that claimed the command no longer reports it as active. The worker
    /// restarted, lost the claim response or shut down between the claim and the result.
    /// </summary>
    WorkerInstanceAbandoned,

    /// <summary>
    /// A newer live read replaced a Pending live poll before a worker claimed it. The old poll's
    /// waiter is gone or no longer needs it; keeping the stale read would only grow the queue.
    /// </summary>
    WorkerCommandSuperseded,

    /// <summary>
    /// The worker was revoked. Pending commands are failed immediately by the revocation kill
    /// switch; a Running command is not renewed and is failed by the lease/maintenance path
    /// because a revoked token can no longer signal the worker.
    /// </summary>
    WorkerRevoked
}

/// <summary>
/// One durable audit row written by the platform maintenance service. The row is the evidence for
/// a loop recovery, a loop that needs a human, or a stale worker command that maintenance failed.
/// It deliberately stores ids without foreign keys so the history survives a project or worker row
/// being removed.
/// </summary>
public sealed class PlatformMaintenanceAction
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>One of <see cref="PlatformMaintenanceActionKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    public Guid? ProjectId { get; set; }
    public Guid? WorkerId { get; set; }
    public Guid? WorkerCommandId { get; set; }

    /// <summary>The typed reason (a loop stop reason, task stop reason or command failure reason).</summary>
    public string? Reason { get; set; }

    public string? Detail { get; set; }

    /// <summary>
    /// A deterministic key that makes a repeated maintenance tick a no-op. The store rejects a
    /// second row with the same key, so a crash between the action and the audit cannot duplicate it.
    /// </summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>The stable action kinds recorded by platform maintenance.</summary>
public static class PlatformMaintenanceActionKinds
{
    public const string LoopRecovered = "loop.recovered";
    public const string LoopNeedsAttention = "loop.needs-attention";
    public const string StaleWorkerCommandFailed = "worker-command.stale";

    /// <summary>A command was failed because its worker was revoked (the kill switch).</summary>
    public const string WorkerCommandRevoked = "worker-command.revoked";
}
