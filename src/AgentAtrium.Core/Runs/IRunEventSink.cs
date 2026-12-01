namespace AgentAtrium.Core.Runs;

/// <summary>
/// Appends one <c>RunEvent</c> row for a run. This is a best-effort timeline, not a durable
/// write-ahead journal: the executor awaits each emit before the next external call, but a
/// failed event write is logged and never changes the run's real outcome.
/// </summary>
/// <remarks>
/// The <c>Run</c> row and its terminal status remain the primary durable evidence. The payload is
/// serialized to JSON by the implementation. Event ids are UUIDv7 and the timestamp comes from the
/// injected <see cref="TimeProvider"/>; the PostgreSQL implementation makes the timestamp strictly
/// increasing per process so same-millisecond events keep their emission order.
/// </remarks>
public interface IRunEventSink
{
    /// <summary>Persists one event for <paramref name="runId"/>.</summary>
    /// <param name="runId">The run that owns the event.</param>
    /// <param name="type">Stable event name such as <c>run.started</c> or <c>verify.failed</c>.</param>
    /// <param name="payload">Serializable payload, or <see langword="null"/> for an empty object.</param>
    Task EmitAsync(
        Guid runId,
        string type,
        object? payload,
        CancellationToken cancellationToken = default);
}
