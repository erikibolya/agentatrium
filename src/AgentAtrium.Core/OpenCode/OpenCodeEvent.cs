namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// A single event received from the OpenCode server-sent events endpoint.
/// The payload is kept as raw JSON so unknown event types survive the adapter.
/// </summary>
public sealed record OpenCodeEvent(string Type, string PayloadJson, DateTimeOffset ReceivedAt);
