namespace AgentAtrium.Core.Knowledge;

/// <summary>Bounded values for the knowledge service. The prompt caps themselves are constants.</summary>
public sealed class KnowledgeOptions
{
    public const string SectionName = "Knowledge";

    /// <summary>How long an activated document stays fresh before <see cref="ReviewAfter"/> marks it stale.</summary>
    public int ReviewIntervalDays { get; set; } = 30;

    /// <summary>Maximum accepted body size. Longer bodies are refused rather than truncated on write.</summary>
    public int MaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>How many characters of a document body a citation keeps as evidence.</summary>
    public int CitationExcerptChars { get; set; } = 280;
}

/// <summary>The embedding provider configuration. Disabled by default so a fresh install needs no model host.</summary>
public sealed class KnowledgeEmbeddingOptions
{
    public const string SectionName = "Knowledge:Embedding";

    /// <summary>When false the provider is never called and every read uses full-text selection.</summary>
    public bool Enabled { get; set; }

    /// <summary>OpenAI-compatible base URL. The default is a local Ollama OpenAI-compatible endpoint.</summary>
    public string BaseUrl { get; set; } = "http://localhost:11434/v1";

    /// <summary>Absolute endpoint, or a path relative to the configured base address.</summary>
    public string Endpoint { get; set; } = "/embeddings";

    /// <summary>The model name sent to the provider.</summary>
    public string Model { get; set; } = "nomic-embed-text";

    /// <summary>Expected vector width. 0 disables the client-side dimension check.</summary>
    public int Dimensions { get; set; } = 768;

    /// <summary>Optional bearer token for a hosted OpenAI-compatible endpoint.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Per-call timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 10;
}

/// <summary>Bounded hybrid retrieval settings. The defaults are safe for a small local install.</summary>
public sealed class KnowledgeRetrievalOptions
{
    public const string SectionName = "Knowledge:Retrieval";

    /// <summary>Minimum cosine similarity for a stored vector to enter the vector candidate set.</summary>
    public double SimilarityThreshold { get; set; } = 0.35;

    /// <summary>Maximum rows read from each signal before fusion.</summary>
    public int CandidateLimit { get; set; } = 100;

    /// <summary>Maximum hits returned to the caller regardless of the requested limit.</summary>
    public int MaxResults { get; set; } = 50;
}

/// <summary>One embedding vector returned by a provider.</summary>
public sealed record EmbeddingResponse(IReadOnlyList<float> Vector);

/// <summary>
/// A provider that turns text into a vector. It is allowed to fail; callers must degrade to
/// full-text search instead of failing the run or the page.
/// </summary>
public interface IEmbeddingProvider
{
    /// <summary>False when the operator disabled embeddings; the provider must not be called then.</summary>
    bool Enabled { get; }

    /// <summary>Embeds one text. A provider failure throws <see cref="EmbeddingUnavailableException"/>.</summary>
    Task<EmbeddingResponse> EmbedAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>A provider that is disabled, unreachable, slow or returns a malformed payload.</summary>
public sealed class EmbeddingUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
