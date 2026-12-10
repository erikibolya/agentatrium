namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Why a session is created. A worker reserves a separate command lane for
/// <see cref="Review"/> sessions, so a reviewer never queues behind every active run's long-lived
/// commands and hits its create-session deadline.
/// </summary>
public enum OpenCodeSessionKind
{
    /// <summary>A builder/autonomy run session. It may wait for a run lane slot.</summary>
    Run,

    /// <summary>A reviewer/QA session. It uses the worker's reserved reviewer lane.</summary>
    Review,

    /// <summary>
    /// A task-scoped remediation chat. It uses its own bounded chat lane so a conversation cannot
    /// occupy the reserved reviewer lane or starve a builder waiting for a run slot.
    /// </summary>
    Chat,

    /// <summary>
    /// The read-only AI role authoring assistant. It uses a dedicated bounded lane so a draft never
    /// queues behind builders or a remediation chat.
    /// </summary>
    RoleAssistant
}

/// <summary>
/// Request/response half of the OpenCode adapter used by the supervisor: create a session,
/// select its agent and model, queue a prompt, wait for idle and collect the result.
/// Event observation stays on <see cref="IOpenCodeEventStream"/>.
/// </summary>
/// <remarks>
/// The adapter follows the published OpenCode v2 HttpApi envelopes. Create and prompt do not
/// send the optional client id, so a blind retry can create a duplicate session or message;
/// the supervisor must record the session id before retrying.
/// </remarks>
public interface IOpenCodeRunApi
{
    /// <summary>
    /// Creates a session at <paramref name="directory"/> using
    /// <c>POST /api/session</c> with <c>{ location: { directory }, title }</c>.
    /// Returns the directory the server actually used, so the caller can assert it equals the worktree.
    /// </summary>
    /// <param name="sessionKind">
    /// Run sessions use the worker's roster-sized lane; review sessions use its reserved reviewer
    /// lane. Local callers ignore the value because there is no command bridge to reserve.
    /// </param>
    Task<OpenCodeCreatedSession> CreateSessionAsync(
        string directory,
        string title,
        OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects the agent with <c>POST /api/session/{id}/agent</c> and, when a model is given,
    /// the model with <c>POST /api/session/{id}/model</c> before the first prompt.
    /// </summary>
    Task SetAgentAsync(
        string sessionId,
        string agent,
        OpenCodeModelRef? model,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues a user message with <c>POST /api/session/{id}/prompt</c>. This returns once
    /// OpenCode has queued the prompt, not when the agent finishes. The optional client id is
    /// not sent, so a blind retry can queue the message twice.
    /// </summary>
    Task PromptAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for <c>POST /api/experimental/session/{id}/wait</c> to return 204, which means the
    /// agent stopped and the session is idle. It does not mean the run succeeded.
    /// A 404 means the session does not exist. On deadline expiry
    /// <see cref="OpenCodeTimeoutException"/> is thrown; interrupt ownership belongs to the
    /// supervisor, which calls <see cref="InterruptAsync"/> exactly once on its terminal failure
    /// paths. This adapter never interrupts implicitly.
    /// </summary>
    Task WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the published <c>{ data: Session.Message.Info[], cursor }</c> transcript.
    /// The summary is the latest assistant text; it is null when the assistant produced no text
    /// and never falls back to the user's prompt.
    /// </summary>
    Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns aggregate <c>SessionStats.Info</c> plus the session's own cost and tokens from
    /// <c>GET /api/session/{id}</c>.
    /// </summary>
    Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the per-file diff from the published <c>{ data: FileDiff.Info[] }</c> envelope.</summary>
    Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the session's agent if it is running.</summary>
    Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default);
}
