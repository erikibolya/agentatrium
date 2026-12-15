using AgentAtrium.Core.Knowledge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// Adapts the typed <see cref="IEmbeddingClient"/> to the older single-text provider contract used
/// by the document store. The document store already degrades to full text when a call throws
/// <see cref="EmbeddingUnavailableException"/>, so keeping one HTTP implementation and one response
/// parser avoids two subtly different OpenAI-compatible clients.
/// </summary>
public sealed class HttpEmbeddingProvider : IEmbeddingProvider
{
    private readonly HttpEmbeddingClient _client;
    private readonly ILogger<HttpEmbeddingProvider>? _logger;

    public HttpEmbeddingProvider(
        HttpClient client,
        IOptions<KnowledgeEmbeddingOptions> options,
        ILogger<HttpEmbeddingProvider>? logger = null)
    {
        _client = new HttpEmbeddingClient(client, options);
        _logger = logger;
    }

    public bool Enabled => _client.Enabled;

    public async Task<EmbeddingResponse> EmbedAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            throw new EmbeddingUnavailableException("The embedding provider is disabled.");
        }

        var result = await _client.EmbedAsync(text, cancellationToken);
        if (!result.Succeeded)
        {
            var failure = result.Failure ?? new EmbeddingFailure(
                EmbeddingFailureKind.InvalidResponse,
                "The embedding provider returned no result.");
            _logger?.LogWarning(
                "The embedding provider is unavailable ({Kind}): {Message}. Knowledge falls back to full text.",
                failure.Kind,
                failure.Message);
            throw new EmbeddingUnavailableException(failure.Message);
        }

        if (result.Vectors.Count != 1 || result.Vectors[0].Count == 0)
        {
            throw new EmbeddingUnavailableException(
                "The embedding provider did not return exactly one non-empty vector.");
        }

        return new EmbeddingResponse(result.Vectors[0]);
    }
}
