namespace AgentAtrium.Core.OpenCode;

/// <summary>The session created by OpenCode and the directory it was created in.</summary>
public sealed record OpenCodeCreatedSession(string Id, string Directory, string? Title);

/// <summary>OpenCode's <c>Model.Ref</c>: a model id and provider id, with an optional variant.</summary>
public sealed record OpenCodeModelRef(
    string Id,
    string ProviderId,
    string? Variant = null);

/// <summary>One message in a session transcript. <see cref="Type"/> is OpenCode's message type.</summary>
public sealed record OpenCodeMessage(
    string Id,
    string Type,
    string Text,
    DateTimeOffset? CreatedAt);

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

/// <summary>Usage attributed to a single session, read from <c>Session.Info</c>.</summary>
public sealed record OpenCodeSessionUsage(
    string SessionId,
    OpenCodeUsage Usage)
{
    public decimal Cost => Usage.Cost;

    public long Tokens => Usage.Tokens;
}

/// <summary>Aggregate session statistics plus the requested session's own usage.</summary>
public sealed record OpenCodeStats(
    OpenCodeUsage Total,
    int SessionCount,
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
    int Additions,
    int Deletions,
    string Status);

/// <summary>The files changed by the session's latest turn.</summary>
public sealed record OpenCodeDiff(IReadOnlyList<OpenCodeDiffFile> Files);
