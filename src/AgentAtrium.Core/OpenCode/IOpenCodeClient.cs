namespace AgentAtrium.Core.OpenCode;

public interface IOpenCodeClient
{
    Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the persisted transcript of one OpenCode session. The adapter normalizes the
    /// published message/part envelopes into user and assistant messages, reasoning, tool calls
    /// with their reported status, and generated images that carry a real URL or path. It never
    /// substitutes text for a part the server did not send.
    /// </summary>
    /// <param name="sessionId">The exact session id stored on the run.</param>
    /// <param name="maxMessages">
    /// Upper bound on returned messages. The newest messages win; the bound is applied here so a
    /// desk view can never grow without limit.
    /// </param>
    Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
        string sessionId,
        int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
        CancellationToken cancellationToken = default);
}

public sealed record OpenCodeHealth(bool IsOnline, string? Version, string? Message);

public sealed record OpenCodeSessionInfo(string Id, string? Title, string? Directory, string? Status);

public static class OpenCodeTranscriptLimits
{
    public const int DefaultMaxMessages = 40;
    public const int MaxMessages = 200;
}

/// <summary>The speaker of one normalized transcript message.</summary>
public enum OpenCodeTranscriptRole
{
    User,
    Assistant,
    System,
    Tool,
    Unknown
}

/// <summary>The normalized shape of one assistant or user part.</summary>
public enum OpenCodeTranscriptPartKind
{
    Text,
    Reasoning,
    Tool,
    Image,
    Error
}

/// <summary>
/// One readable part of a transcript message. Tool status is the status OpenCode reported
/// (<c>running</c>, <c>completed</c>, <c>error</c>, …); an absent status stays null instead of
/// being guessed. Image parts are available only when the part carried a real URL or path.
/// </summary>
public sealed record OpenCodeTranscriptPart(
    OpenCodeTranscriptPartKind Kind,
    string? Text = null,
    string? Name = null,
    string? Status = null,
    string? Url = null,
    string? Path = null,
    bool IsAvailable = true);

/// <summary>One user, assistant, system or tool message with its normalized parts.</summary>
public sealed record OpenCodeTranscriptMessage(
    string Id,
    OpenCodeTranscriptRole Role,
    string? Text,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<OpenCodeTranscriptPart> Parts,
    string? Outcome = null);

/// <summary>The newest bounded window of one OpenCode session transcript.</summary>
public sealed record OpenCodeSessionTranscript(
    string SessionId,
    IReadOnlyList<OpenCodeTranscriptMessage> Messages,
    DateTimeOffset FetchedAt,
    bool IsTruncated = false);

/// <summary>
/// The requested session is not known to OpenCode. A desk view must treat this as "no session",
/// never as an empty transcript of a session that exists.
/// </summary>
public sealed class OpenCodeSessionNotFoundException(string sessionId)
    : OpenCodeException($"OpenCode session '{sessionId}' was not found.")
{
    public string SessionId { get; } = sessionId;
}
