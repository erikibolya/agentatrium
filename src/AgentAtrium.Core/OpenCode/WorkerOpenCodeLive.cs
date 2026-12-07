namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// A live read of one worker's own OpenCode server. The worker executes it against its local
/// server (for example <c>http://127.0.0.1:4096</c>) and returns it over the durable command
/// bridge, so the board never mistakes the app container's idle OpenCode for the worker's.
/// </summary>
/// <param name="IsOnline">True when the worker's OpenCode API answered its health probe.</param>
/// <param name="Version">The version the worker's OpenCode reported, when it reported one.</param>
/// <param name="Message">Human-readable probe result, including the honest failure reason.</param>
/// <param name="Sessions">The worker's active sessions, already in the board's live shape.</param>
/// <param name="FetchedAt">When the worker read its OpenCode server.</param>
public sealed record WorkerOpenCodeLive(
    bool IsOnline,
    string? Version,
    string? Message,
    IReadOnlyList<OpenCodeLiveSession> Sessions,
    DateTimeOffset FetchedAt)
{
    public static WorkerOpenCodeLive Offline(string? message, DateTimeOffset at) =>
        new(false, null, message, [], at);
}
