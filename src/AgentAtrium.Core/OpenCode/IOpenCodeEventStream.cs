namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Read-only stream of raw OpenCode server-sent events. Each enumeration opens its own
/// connection and reconnects until the token is cancelled.
/// </summary>
/// <remarks>
/// Events expose the SSE event type and the raw payload; normalization into run events
/// happens later in the pipeline.
/// Non-retryable responses (401, 403, 404 and other unexpected 4xx) are logged and throw
/// <see cref="OpenCodeEventStreamException"/>.
/// Events emitted while the connection is down are not replayed; callers must resync from
/// the OpenCode session API after a reconnect.
/// Stopping enumeration voluntarily (break or dispose) closes the connection and does not throw.
/// </remarks>
public interface IOpenCodeEventStream
{
    IAsyncEnumerable<OpenCodeEvent> ReadAsync(CancellationToken cancellationToken = default);
}
