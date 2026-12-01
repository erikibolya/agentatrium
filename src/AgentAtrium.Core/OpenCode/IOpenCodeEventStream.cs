namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Read-only stream of normalized OpenCode events. Each enumeration opens its own
/// server-sent events connection and reconnects until the token is cancelled.
/// </summary>
public interface IOpenCodeEventStream
{
    IAsyncEnumerable<OpenCodeEvent> ReadAsync(CancellationToken cancellationToken = default);
}
