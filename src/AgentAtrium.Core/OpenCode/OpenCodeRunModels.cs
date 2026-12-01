namespace AgentAtrium.Core.OpenCode;

/// <summary>The session created by OpenCode and the directory it was created in.</summary>
public sealed record OpenCodeCreatedSession(string Id, string Directory, string? Title);

/// <summary>The state returned when a session wait completes or gives up.</summary>
public sealed record OpenCodeWaitResult(string Status, bool Completed);

/// <summary>One message in a session transcript.</summary>
public sealed record OpenCodeMessage(
    string Id,
    string Role,
    string Text,
    DateTimeOffset? CreatedAt);

/// <summary>The session transcript and a short summary of the last assistant reply.</summary>
public sealed record OpenCodeMessages(
    IReadOnlyList<OpenCodeMessage> Messages,
    string? Summary);

/// <summary>Cost and token counters. Missing fields stay null so unknown providers survive.</summary>
public sealed record OpenCodeUsage(
    decimal? Cost,
    long? Tokens,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? ReasoningTokens = null,
    long? CachedTokens = null);

/// <summary>Usage attributed to a single session.</summary>
public sealed record OpenCodeSessionUsage(
    string SessionId,
    OpenCodeUsage Usage,
    string? Status)
{
    public decimal? Cost => Usage.Cost;

    public long? Tokens => Usage.Tokens;
}

/// <summary>
/// Server usage totals. <see cref="Session"/> is populated only when the server reports
/// per-session usage for the requested session.
/// </summary>
public sealed record OpenCodeStats(
    OpenCodeUsage Total,
    int? SessionCount,
    OpenCodeSessionUsage? Session)
{
    public decimal? Cost => Total.Cost;

    public long? Tokens => Total.Tokens;
}

/// <summary>One changed file in a session diff.</summary>
public sealed record OpenCodeDiffFile(
    string File,
    string Patch,
    int Additions,
    int Deletions,
    string? Status);

/// <summary>The files changed by the session's latest turn.</summary>
public sealed record OpenCodeDiff(IReadOnlyList<OpenCodeDiffFile> Files);
