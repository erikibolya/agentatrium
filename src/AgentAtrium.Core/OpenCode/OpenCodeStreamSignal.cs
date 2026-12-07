namespace AgentAtrium.Core.OpenCode;

/// <summary>The kind of item travelling over the OpenCode event stream.</summary>
public enum OpenCodeStreamSignalKind
{
    /// <summary>The SSE subscription was accepted and bytes are expected.</summary>
    Connected,

    /// <summary>The connection ended or failed; events emitted before it ended may have been lost.</summary>
    Disconnected,

    /// <summary>One dispatched server-sent event.</summary>
    Event
}

/// <summary>
/// One item of the OpenCode event stream. Connection transitions are part of the stream so a
/// consumer can report an honest "stream live"/"stream offline" state even while the client
/// reconnects internally: <see cref="Connected"/> is emitted when a subscription opens (including
/// every reconnect) and <see cref="Disconnected"/> is emitted when it is lost.
/// </summary>
public sealed record OpenCodeStreamSignal(
    OpenCodeStreamSignalKind Kind,
    OpenCodeEvent? Event = null,
    string? Detail = null)
{
    public static OpenCodeStreamSignal Connected() => new(OpenCodeStreamSignalKind.Connected);

    public static OpenCodeStreamSignal Disconnected(string? detail = null) =>
        new(OpenCodeStreamSignalKind.Disconnected, null, detail);

    public static OpenCodeStreamSignal FromEvent(OpenCodeEvent raw) =>
        new(OpenCodeStreamSignalKind.Event, raw);
}
