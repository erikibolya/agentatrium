namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// The session created by OpenCode and the directory it actually used. <see cref="Directory"/> is
/// the real directory OpenCode reports, never the requested one: a worker sends its local path and
/// the server reverse-maps it. It is null or empty only in a response from a legacy worker that does
/// not report a directory; the server then keeps the requested path as the documented fallback.
/// </summary>
public sealed record OpenCodeCreatedSession(string Id, string Directory, string? Title);

/// <summary>OpenCode's <c>Model.Ref</c>: a model id and provider id, with an optional variant.</summary>
public sealed record OpenCodeModelRef(
    string Id,
    string ProviderId,
    string? Variant = null);

/// <summary>
/// A structured error attached to an idle message. Mirrors the required
/// <c>type</c>/<c>message</c> fields of <c>Session.StructuredError</c>.
/// </summary>
public sealed record OpenCodeMessageError(
    string Type,
    string Message,
    int? Status = null,
    string? ResponseBody = null);

/// <summary>
/// One message in a session transcript. <see cref="Type"/> is OpenCode's message type.
/// Idle messages additionally carry <see cref="Outcome"/> and an optional <see cref="Error"/>.
/// </summary>
public sealed record OpenCodeMessage(
    string Id,
    string Type,
    string Text,
    DateTimeOffset? CreatedAt,
    string? Outcome = null,
    OpenCodeMessageError? Error = null);

/// <summary>The session transcript and the latest assistant text, when there is one.</summary>
public sealed record OpenCodeMessages(
    IReadOnlyList<OpenCodeMessage> Messages,
    string? Summary);

/// <summary>Cost and token counters from <c>TokenUsage.Info</c> and <c>Money.USD</c>.</summary>
public sealed record OpenCodeUsage(
    decimal Cost,
    long Tokens,
    long InputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long CachedTokens);

/// <summary>Usage and outcome attributed to a single session, read from <c>Session.Info</c>.</summary>
public sealed record OpenCodeSessionUsage(
    string SessionId,
    OpenCodeUsage Usage,
    string? Outcome = null)
{
    public decimal Cost => Usage.Cost;

    public long Tokens => Usage.Tokens;
}

/// <summary>Aggregate session statistics plus the requested session's own usage.</summary>
public sealed record OpenCodeStats(
    OpenCodeUsage Total,
    long SessionCount,
    OpenCodeSessionUsage Session)
{
    /// <summary>The requested session's cost, from <c>Session.Info.cost</c>.</summary>
    public decimal Cost => Session.Cost;

    /// <summary>The requested session's tokens, from <c>Session.Info.tokens</c>.</summary>
    public long Tokens => Session.Tokens;
}

/// <summary>One changed file in a session diff.</summary>
public sealed record OpenCodeDiffFile(
    string File,
    string Patch,
    long Additions,
    long Deletions,
    string Status);

/// <summary>The files changed by the session's latest turn.</summary>
public sealed record OpenCodeDiff(IReadOnlyList<OpenCodeDiffFile> Files);
