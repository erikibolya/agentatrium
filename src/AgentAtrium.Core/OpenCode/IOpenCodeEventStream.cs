using System.Runtime.CompilerServices;

namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Read-only stream of raw OpenCode server-sent events plus its connection transitions. Each
/// enumeration opens its own connection and reconnects until the token is cancelled.
/// </summary>
/// <remarks>
/// Connection transitions are delivered in-band as <see cref="OpenCodeStreamSignalKind.Connected"/>
/// and <see cref="OpenCodeStreamSignalKind.Disconnected"/> signals. That matters because the
/// adapter reconnects internally and keeps the enumeration open across a transient drop; a
/// consumer must not infer the connection state from "an event arrived" or "the enumeration
/// ended".
/// Non-retryable responses (401, 403, 404 and other unexpected 4xx) are logged and throw
/// <see cref="OpenCodeEventStreamException"/>.
/// Events emitted while the connection is down are not replayed; callers must resync from
/// the OpenCode session API after a reconnect.
/// Stopping enumeration voluntarily (break or dispose) closes the connection and does not throw.
/// </remarks>
public interface IOpenCodeEventStream
{
    IAsyncEnumerable<OpenCodeStreamSignal> ReadSignalsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Event-only convenience view. It drops the connection transitions; consumers that render a
    /// connection state must read <see cref="ReadSignalsAsync"/> instead.
    /// </summary>
    async IAsyncEnumerable<OpenCodeEvent> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var signal in ReadSignalsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (signal.Event is { } raw)
            {
                yield return raw;
            }
        }
    }
}
