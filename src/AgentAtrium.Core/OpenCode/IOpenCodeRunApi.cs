namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Request/response half of the OpenCode adapter used by the supervisor: create a session,
/// select its agent, queue a prompt, wait for completion and collect the result.
/// Event observation stays on <see cref="IOpenCodeEventStream"/>.
/// </summary>
public interface IOpenCodeRunApi
{
    /// <summary>
    /// Creates a session at <paramref name="directory"/> and returns the directory the server
    /// actually used, so the caller can assert it equals the worktree.
    /// </summary>
    Task<OpenCodeCreatedSession> CreateSessionAsync(
        string directory,
        string title,
        CancellationToken cancellationToken = default);

    /// <summary>Selects the agent and optional model before the first prompt.</summary>
    Task SetAgentAsync(
        string sessionId,
        string agent,
        string? model,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues a user message. This returns once OpenCode has queued the prompt, not when the
    /// agent finishes; wait with <see cref="WaitAsync"/> or the event stream.
    /// </summary>
    Task PromptAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until the session's agent stops running or <paramref name="deadline"/> passes.
    /// On deadline expiry the session is interrupted once and <see cref="OpenCodeTimeoutException"/>
    /// is thrown.
    /// </summary>
    Task<OpenCodeWaitResult> WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the session transcript with a short summary of the last assistant reply.</summary>
    Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns cost and token usage for the server, plus the matching session when known.</summary>
    Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the per-file diff produced by the session's latest turn.</summary>
    Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the session's agent if it is running.</summary>
    Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default);
}
