namespace AgentAtrium.Core.Queue;

/// <summary>
/// Interrupts the OpenCode session of a run whose lease expired. The queue runs inside the
/// infrastructure layer and cannot reach a worker's command bridge directly, so the host wires
/// this seam to its worker/OpenCode router. Lease recovery calls it before it requeues the task:
/// no new attempt can start while the old session is being stopped.
/// </summary>
/// <remarks>
/// The call is best-effort. A worker may be offline, the session may already be gone, or the
/// command lane may be full; recovery records the failure on the run and marks the checkout
/// unsafe when the call cannot prove the orphan stopped. An implementation must not wait longer
/// than the supplied token and must never throw for an unreachable session.
/// </remarks>
public interface IRecoveredRunSessionInterrupter
{
    /// <summary>
    /// Interrupts <see cref="RecoveredRunSession.SessionId"/> on the run's worker, or on the
    /// server-local OpenCode when <see cref="RecoveredRunSession.WorkerId"/> is null.
    /// </summary>
    Task<RecoveredRunInterruptResult> InterruptAsync(
        RecoveredRunSession session,
        CancellationToken cancellationToken = default);
}

/// <summary>The persisted owner of the orphaned run's OpenCode session.</summary>
/// <param name="RunId">The run whose lease expired.</param>
/// <param name="SessionId">The exact session id stored on <c>Runs.OpenCodeSessionId</c>.</param>
/// <param name="WorkerId">The run's worker; null means the server-local OpenCode.</param>
public sealed record RecoveredRunSession(Guid RunId, string SessionId, Guid? WorkerId);

/// <summary>Whether recovery could stop the orphaned session.</summary>
/// <param name="Succeeded">The interrupt reached the session and OpenCode accepted it.</param>
/// <param name="Error">Why the interrupt failed; null on success.</param>
public sealed record RecoveredRunInterruptResult(bool Succeeded, string? Error)
{
    public static RecoveredRunInterruptResult Success { get; } = new(true, null);

    public static RecoveredRunInterruptResult Failed(string? error) => new(false, error);
}
