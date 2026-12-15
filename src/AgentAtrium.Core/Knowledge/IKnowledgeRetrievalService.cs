using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Knowledge;

/// <summary>One bounded hybrid knowledge query.</summary>
public sealed record KnowledgeRetrievalRequest
{
    public required Guid ProjectId { get; init; }

    /// <summary>A web-style query string. Empty returns the scoped list ordered like the UI list.</summary>
    public string? Query { get; init; }

    public KnowledgeScope? Scope { get; init; }
    public Guid? RoleId { get; init; }

    /// <summary>Every tag must be present on the entry (AND semantics).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    public int Limit { get; init; } = 10;
}

/// <summary>One fused hit. Both signals are retained so the reason a row matched stays visible.</summary>
public sealed record KnowledgeRetrievalHit(
    Guid EntryId,
    string Title,
    double Score,
    double FullTextScore,
    double VectorScore,
    bool MatchedFullText,
    bool MatchedVector);

/// <summary>
/// The bounded retrieval result. <see cref="Mode"/> is <c>hybrid</c>, <c>full-text</c>,
/// <c>vector</c> or <c>list</c>. A non-null <see cref="EmbeddingCondition"/> says why the vector
/// signal was skipped; the full-text hits are still returned in that case.
/// </summary>
public sealed record KnowledgeRetrievalResult(
    IReadOnlyList<KnowledgeRetrievalHit> Hits,
    string Mode,
    EmbeddingFailure? EmbeddingCondition)
{
    public static KnowledgeRetrievalResult Empty(string mode = "full-text") =>
        new(Array.Empty<KnowledgeRetrievalHit>(), mode, null);
}

/// <summary>
/// Combines PostgreSQL full-text search, tag filters, scope/project filters and cosine similarity
/// over stored portable vectors. It never throws because an embedding provider failed: the hit
/// list falls back to full text and the typed condition is reported on the result.
/// </summary>
public interface IKnowledgeRetrievalService
{
    Task<KnowledgeRetrievalResult> SearchAsync(
        KnowledgeRetrievalRequest request,
        CancellationToken cancellationToken = default);
}
