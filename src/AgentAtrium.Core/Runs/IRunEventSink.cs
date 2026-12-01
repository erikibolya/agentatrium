namespace AgentAtrium.Core.Runs;

/// <summary>
/// Appends one <c>RunEvent</c> row for a run. The executor awaits every emit before it makes the
/// next external call, so the durable timeline explains how far a crashed run got.
/// </summary>
/// <remarks>
/// The payload is serialized to JSON by the implementation. Event ids are UUIDv7 and the
/// timestamp comes from the injected <see cref="TimeProvider"/>.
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
