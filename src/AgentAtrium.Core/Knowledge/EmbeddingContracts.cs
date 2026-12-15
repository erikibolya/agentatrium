namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Why an embedding request could not produce a usable vector. These are conditions, not
/// exceptions: knowledge writes and retrieval record the kind and continue without a vector.
/// </summary>
public enum EmbeddingFailureKind
{
    None = 0,
    Disabled = 1,
    Unreachable = 2,
    Timeout = 3,
    ProviderError = 4,
    InvalidResponse = 5,
    DimensionMismatch = 6,
    ModelMismatch = 7
}

/// <summary>A typed, loggable embedding failure. Never thrown out of an embedding call.</summary>
public sealed record EmbeddingFailure(EmbeddingFailureKind Kind, string Message);

/// <summary>
/// The outcome of embedding a batch of texts. A successful result carries one vector per input in
/// the same order; a failed result carries an empty vector list and a typed reason.
/// </summary>
public sealed record EmbeddingResult(
    bool Succeeded,
    IReadOnlyList<IReadOnlyList<float>> Vectors,
    EmbeddingFailure? Failure)
{
    public static EmbeddingResult Ok(IReadOnlyList<IReadOnlyList<float>> vectors) =>
        new(true, vectors, null);

    public static EmbeddingResult Fail(EmbeddingFailureKind kind, string message) =>
        new(false, Array.Empty<IReadOnlyList<float>>(), new EmbeddingFailure(kind, message));
}

/// <summary>
/// Turns text into portable vectors. Implementations must degrade instead of throwing: a
/// disabled provider, an unreachable host, a timeout, a malformed payload, a dimension mismatch
/// or a model mismatch is reported through <see cref="EmbeddingResult.Failure"/>.
/// </summary>
public interface IEmbeddingClient
{
    /// <summary>False when the operator disabled embeddings; no network call is made then.</summary>
    bool Enabled { get; }

    /// <summary>The configured model name. Stored next to every vector it produced.</summary>
    string Model { get; }

    /// <summary>The configured vector width, or 0 when the provider decides it.</summary>
    int Dimensions { get; }

    /// <summary>Embeds every text in order. Cancellation from the caller is still propagated.</summary>
    Task<EmbeddingResult> EmbedAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default);
}

public static class EmbeddingClientExtensions
{
    public static Task<EmbeddingResult> EmbedAsync(
        this IEmbeddingClient client,
        string text,
        CancellationToken cancellationToken = default) =>
        client.EmbedAsync(new[] { text }, cancellationToken);
}
