namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// The normalized meaning of one raw OpenCode server-sent event. The vocabulary is deliberately
/// small: the office only needs lifecycle, readable text, reasoning, tool state, permission
/// prompts, idle and usage. Everything else is <see cref="Unknown"/> and never throws.
/// </summary>
public enum OpenCodeLiveSignal
{
    Unknown = 0,
    SessionCreated,
    SessionUpdated,
    SessionDeleted,
    SessionStatus,
    MessageText,
    Reasoning,
    ToolStarted,
    ToolCompleted,
    ToolFailed,
    PermissionRequested,
    PermissionResolved,
    Idle,
    Usage
}

/// <summary>
/// One normalized live event. A normalizer fills only the fields its signal carries; absent
/// values stay null so the live projection never invents state.
/// </summary>
public sealed record OpenCodeLiveEvent(
    OpenCodeLiveSignal Signal,
    string? SessionId = null,
    string? MessageId = null,
    string? PartId = null,
    string? Title = null,
    string? Directory = null,
    string? Status = null,
    string? Text = null,
    string? ToolName = null,
    string? ToolStatus = null,
    string? CallId = null,
    decimal? CostUsd = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    string? RawType = null)
{
    /// <summary>False for an unknown or malformed payload; the projection ignores it.</summary>
    public bool IsKnown => Signal != OpenCodeLiveSignal.Unknown;
}
