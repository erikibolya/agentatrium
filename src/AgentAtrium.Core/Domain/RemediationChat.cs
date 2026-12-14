namespace AgentAtrium.Core.Domain;

/// <summary>
/// The state of one task-scoped remediation conversation. The chat is independent of the task
/// lifecycle: a conversation never transitions a task, a run or a loop, and closing it leaves the
/// task exactly where the board shows it. <see cref="Waiting"/> is set while the read-only chat
/// command is in flight, so the human sees that the chat lane is busy instead of a dead send button.
/// </summary>
public enum RemediationChatStatus
{
    /// <summary>The conversation is open and ready for the next human message.</summary>
    Active,

    /// <summary>The agent is answering; no second message may be queued until it returns.</summary>
    Waiting,

    /// <summary>The conversation is finished. A new conversation can be started on the same task.</summary>
    Closed,

    /// <summary>
    /// The last exchange failed (OpenCode unavailable, timeout, expired session or a protocol error).
    /// The persisted message history stays; the human can retry or start a new conversation.
    /// </summary>
    Unavailable
}

/// <summary>Who wrote a persisted remediation message.</summary>
public enum RemediationChatAuthor
{
    Human,
    Agent,
    System
}

/// <summary>What a persisted remediation message represents.</summary>
public enum RemediationChatMessageKind
{
    /// <summary>The automatically seeded task, failure and run evidence.</summary>
    Context,

    /// <summary>A human question or an agent answer.</summary>
    Message,

    /// <summary>An honest lifecycle notice such as a close, timeout or expired session.</summary>
    Notice
}

/// <summary>
/// One task-scoped remediation conversation. It is scoped to a project, a task and, when a run
/// exists, the latest run. The agent is read-only; the row never owns a retry or a task transition.
/// </summary>
public sealed class RemediationChat
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;

    /// <summary>The latest run whose evidence seeded the conversation, when one exists.</summary>
    public Guid? RunId { get; set; }
    public Run? Run { get; set; }

    public RemediationChatStatus Status { get; set; } = RemediationChatStatus.Active;

    /// <summary>The read-only OpenCode session serving this conversation, once it started.</summary>
    public string? OpenCodeSessionId { get; set; }

    /// <summary>A short machine-readable failure code for the last exchange, when it failed.</summary>
    public string? LastErrorCode { get; set; }

    /// <summary>A bounded, redacted human-readable failure detail for the last exchange.</summary>
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>The actor that opened the conversation; the current app UI records a human.</summary>
    public string CreatedBy { get; set; } = RemediationChatActors.Human;

    public List<RemediationChatMessage> Messages { get; set; } = [];
}

/// <summary>One persisted remediation message with its author, timestamp and scope ids.</summary>
public sealed class RemediationChatMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ChatId { get; set; }
    public RemediationChat Chat { get; set; } = null!;

    /// <summary>Denormalised so a message row can be authorized without loading the conversation.</summary>
    public Guid ProjectId { get; set; }
    public Guid TaskId { get; set; }
    public Guid? RunId { get; set; }

    public RemediationChatAuthor Author { get; set; }
    public RemediationChatMessageKind Kind { get; set; } = RemediationChatMessageKind.Message;

    /// <summary>Redacted and bounded before this row is written.</summary>
    public string Content { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>The actors allowed to open, send to, stop or replace a remediation chat.</summary>
public static class RemediationChatActors
{
    public const string Human = "human";
}

/// <summary>
/// Machine-readable <see cref="RemediationChat.LastErrorCode"/> values that the UI must treat as
/// terminal. A read-only violation closes the conversation and its compromised session is never
/// reused; the human has to start a new conversation, which is a fresh explicit decision. A guard
/// failure means the worker checkout could not be inspected, so the exchange was not trusted and
/// the conversation closed rather than silently accepting the answer.
/// </summary>
public static class RemediationChatErrorCodes
{
    public const string ReadOnlyViolation = "read_only_violation";

    public const string GuardUnavailable = "guard_unavailable";
}
