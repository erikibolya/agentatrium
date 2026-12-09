using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.Knowledge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// Calls an OpenAI-compatible embeddings endpoint. It never retries in a loop: a failure is a
/// typed <see cref="EmbeddingUnavailableException"/> so the knowledge service can degrade to
/// full-text for this call and keep the run moving.
/// </summary>
public sealed class HttpEmbeddingProvider(
    HttpClient client,
    IOptions<KnowledgeEmbeddingOptions> options,
    ILogger<HttpEmbeddingProvider>? logger = null) : IEmbeddingProvider
{
    private readonly KnowledgeEmbeddingOptions _options = options.Value;

    public bool Enabled => _options.Enabled;

    public async Task<EmbeddingResponse> EmbedAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            throw new EmbeddingUnavailableException("The embedding provider is disabled.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new EmbeddingUnavailableException("The embedding input is empty.");
        }

        var endpoint = ResolveEndpoint();

        try
        {
            using var response = await client.PostAsJsonAsync(
                endpoint,
                new { model = _options.Model, input = text },
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new EmbeddingUnavailableException(
                    $"The embedding provider answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var vector = ReadVector(document.RootElement);
            if (vector.Count == 0)
            {
                throw new EmbeddingUnavailableException("The embedding provider returned an empty vector.");
            }

            return new EmbeddingResponse(vector);
        }
        catch (EmbeddingUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "The embedding provider could not be reached; knowledge falls back to full-text.");
            throw new EmbeddingUnavailableException(
                "The embedding provider could not be reached: " + ex.Message,
                ex);
        }
    }

    private Uri ResolveEndpoint()
    {
        var configured = string.IsNullOrWhiteSpace(_options.Endpoint) ? "/embeddings" : _options.Endpoint.Trim();
        if (Uri.TryCreate(configured, UriKind.Absolute, out var absolute))
        {
            return absolute;
        }

        if (client.BaseAddress is null)
        {
            throw new EmbeddingUnavailableException(
                "The embedding endpoint is relative and the client has no base address.");
        }

        return new Uri(client.BaseAddress, configured);
    }

    private static IReadOnlyList<float> ReadVector(JsonElement root)
    {
        // OpenAI-compatible: { "data": [ { "embedding": [...] } ] }
        if (root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array &&
            data.GetArrayLength() > 0 &&
            data[0].TryGetProperty("embedding", out var embedding) &&
            embedding.ValueKind == JsonValueKind.Array)
        {
            return ReadNumbers(embedding);
        }

        // Ollama-compatible: { "embedding": [...] }
        if (root.TryGetProperty("embedding", out var flat) && flat.ValueKind == JsonValueKind.Array)
        {
            return ReadNumbers(flat);
        }

        // Batched shape: { "embeddings": [[...]] }
        if (root.TryGetProperty("embeddings", out var batch) &&
            batch.ValueKind == JsonValueKind.Array &&
            batch.GetArrayLength() > 0 &&
            batch[0].ValueKind == JsonValueKind.Array)
        {
            return ReadNumbers(batch[0]);
        }

        return Array.Empty<float>();
    }

    private static IReadOnlyList<float> ReadNumbers(JsonElement array)
    {
        var values = new List<float>(array.GetArrayLength());
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number)
            {
                return Array.Empty<float>();
            }

            values.Add(element.GetSingle());
        }

        return values;
    }
}
