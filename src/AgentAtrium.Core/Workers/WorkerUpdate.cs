namespace AgentAtrium.Core.Workers;

/// <summary>
/// Why the platform refused to queue a worker update. A refusal is a normal, typed answer: the
/// worker is never restarted while it is serving a run or a reviewer session.
/// </summary>
public enum WorkerUpdateRefusal
{
    None,

    /// <summary>The worker id does not exist.</summary>
    WorkerNotFound,

    /// <summary>The worker token was revoked; it cannot update itself.</summary>
    WorkerRevoked,

    /// <summary>The worker has not sent a heartbeat inside the online window.</summary>
    WorkerOffline,

    /// <summary>A builder run is starting, running or waiting on this worker.</summary>
    RunsActive,

    /// <summary>An OpenCode command (including a reviewer session) is still running on this worker.</summary>
    ReviewerSessionActive,

    /// <summary>An update command is already pending or running for this worker.</summary>
    UpdateAlreadyQueued,

    /// <summary>
    /// The worker did not advertise <see cref="WorkerCapabilities.WorkerUpdate"/>. It predates the
    /// command or cannot resolve its own AgentAtrium source checkout and needs a manual update once.
    /// </summary>
    UpdateUnsupported
}

/// <summary>
/// The payload of a <c>worker.update</c> command. <see cref="SourcePath"/> is an optional override;
/// normally the worker resolves its own AgentAtrium checkout (configured <c>updateSourcePath</c>, or
/// an ancestor of the install directory). The payload never points at a project repository.
/// </summary>
public sealed record WorkerUpdatePayload(
    string? SourcePath = null,
    string? ExpectedCommit = null);

/// <summary>The worker's answer to <c>worker.update</c>. The commit is the staged build's commit;
/// the next heartbeat after the restart is the authoritative confirmation.</summary>
public sealed record WorkerUpdateResult(
    string Status,
    string? Commit = null,
    string? Detail = null);

/// <summary>The platform's answer to an update request.</summary>
public sealed record WorkerUpdateDecision(
    bool Accepted,
    string Refusal,
    Guid? CommandId = null,
    string? ExpectedCommit = null,
    string? SourcePath = null,
    string? Message = null)
{
    public static WorkerUpdateDecision Accept(
        Guid commandId,
        string? expectedCommit,
        string? sourcePath = null) =>
        new(true, nameof(WorkerUpdateRefusal.None), commandId, expectedCommit, sourcePath, null);

    public static WorkerUpdateDecision Refuse(
        WorkerUpdateRefusal refusal,
        string message) =>
        new(false, refusal.ToString(), Message: message);
}
