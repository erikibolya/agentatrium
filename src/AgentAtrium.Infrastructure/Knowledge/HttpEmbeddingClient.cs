using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.Knowledge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// OpenAI-compatible embeddings client. The default configuration targets a local Ollama server
/// (<c>/v1/embeddings</c>) with <c>nomic-embed-text</c>, and the provider is disabled by default so
/// a fresh install boots without a model host. Failures are typed results, never exceptions; a
/// caller must be able to keep the entry stored and retrieval on full text.
/// </summary>
public sealed class HttpEmbeddingClient : IEmbeddingClient
{
    private readonly HttpClient _client;
    private readonly KnowledgeEmbeddingOptions _options;
    private readonly ILogger<HttpEmbeddingClient>? _logger;

    public HttpEmbeddingClient(
        HttpClient client,
        IOptions<KnowledgeEmbeddingOptions> options,
        ILogger<HttpEmbeddingClient>? logger = null)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;

    public string Model => string.IsNullOrWhiteSpace(_options.Model)
        ? "nomic-embed-text"
        : _options.Model.Trim();

    public int Dimensions => _options.Dimensions;

    public async Task<EmbeddingResult> EmbedAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            return EmbeddingResult.Fail(
                EmbeddingFailureKind.Disabled,
                "The embedding provider is disabled.");
        }

        if (texts is null || texts.Count == 0)
        {
            return EmbeddingResult.Fail(
                EmbeddingFailureKind.InvalidResponse,
                "No embedding input was supplied.");
        }

        if (texts.Any(string.IsNullOrWhiteSpace))
        {
            return EmbeddingResult.Fail(
                EmbeddingFailureKind.InvalidResponse,
                "The embedding input is empty.");
        }

        try
        {
            var endpoint = ResolveEndpoint();
            // OpenAI-compatible endpoints accept both a string and a batch. A single input keeps
            // the scalar shape for providers that only implement the string form.
            object input = texts.Count == 1 ? texts[0] : texts;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new
                {
                    model = Model,
                    input
                })
            };

            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _options.ApiKey.Trim());
            }

            using var response = await _client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var condition = (int)response.StatusCode == 408
                    ? EmbeddingFailureKind.Timeout
                    : EmbeddingFailureKind.ProviderError;
                return LoggedFailure(
                    condition,
                    $"The embedding provider answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return ReadResult(document.RootElement, texts.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller cancelled; that is not a provider condition.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return LoggedFailure(
                EmbeddingFailureKind.Timeout,
                "The embedding request timed out: " + ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return LoggedFailure(
                EmbeddingFailureKind.Unreachable,
                "The embedding provider could not be reached: " + ex.Message);
        }
        catch (JsonException ex)
        {
            return LoggedFailure(
                EmbeddingFailureKind.InvalidResponse,
                "The embedding provider returned malformed JSON: " + ex.Message);
        }
        catch (Exception ex)
        {
            return LoggedFailure(
                EmbeddingFailureKind.Unreachable,
                "The embedding provider failed: " + ex.Message);
        }
    }

    private EmbeddingResult ReadResult(JsonElement root, int expectedCount)
    {
        var responseModel = root.TryGetProperty("model", out var modelElement) &&
                            modelElement.ValueKind == JsonValueKind.String
            ? modelElement.GetString()
            : null;

        if (!string.IsNullOrWhiteSpace(responseModel) &&
            !string.Equals(responseModel.Trim(), Model, StringComparison.OrdinalIgnoreCase))
        {
            return LoggedFailure(
                EmbeddingFailureKind.ModelMismatch,
                $"The embedding provider answered with model '{responseModel}' instead of '{Model}'.");
        }

        var vectors = ReadVectors(root, expectedCount);
        if (vectors is null || vectors.Count != expectedCount)
        {
            return LoggedFailure(
                EmbeddingFailureKind.InvalidResponse,
                $"The embedding provider returned {vectors?.Count ?? 0} vectors for {expectedCount} inputs.");
        }

        if (Dimensions > 0)
        {
            for (var index = 0; index < vectors.Count; index++)
            {
                if (vectors[index].Count != Dimensions)
                {
                    return LoggedFailure(
                        EmbeddingFailureKind.DimensionMismatch,
                        $"The embedding provider returned {vectors[index].Count} dimensions; {Dimensions} are configured.");
                }
            }
        }

        foreach (var vector in vectors)
        {
            if (vector.Count == 0 || vector.Any(value => !float.IsFinite(value)))
            {
                return LoggedFailure(
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider returned an empty or non-finite vector.");
            }
        }

        return EmbeddingResult.Ok(vectors);
    }

    private static List<IReadOnlyList<float>>? ReadVectors(JsonElement root, int expectedCount)
    {
        // OpenAI-compatible: { "data": [ { "index": 0, "embedding": [...] } ] }
        if (root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array)
        {
            var items = data.EnumerateArray()
                .Select((item, position) => (item, position))
                .OrderBy(pair => pair.item.TryGetProperty("index", out var index) &&
                                 index.ValueKind == JsonValueKind.Number
                    ? index.GetInt32()
                    : pair.position)
                .Select(pair => pair.item)
                .ToList();

            var vectors = new List<IReadOnlyList<float>>(items.Count);
            foreach (var item in items)
            {
                if (!item.TryGetProperty("embedding", out var embedding) ||
                    embedding.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var vector = ReadNumbers(embedding);
                if (vector is null)
                {
                    return null;
                }

                vectors.Add(vector);
            }

            return vectors;
        }

        // Native Ollama single embedding: { "embedding": [...] }
        if (expectedCount == 1 &&
            root.TryGetProperty("embedding", out var flat) &&
            flat.ValueKind == JsonValueKind.Array)
        {
            var vector = ReadNumbers(flat);
            return vector is null ? null : new List<IReadOnlyList<float>> { vector };
        }

        // Batched shape: { "embeddings": [[...], [...]] }
        if (root.TryGetProperty("embeddings", out var batch) &&
            batch.ValueKind == JsonValueKind.Array)
        {
            var vectors = new List<IReadOnlyList<float>>(batch.GetArrayLength());
            foreach (var item in batch.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var vector = ReadNumbers(item);
                if (vector is null)
                {
                    return null;
                }

                vectors.Add(vector);
            }

            return vectors;
        }

        return null;
    }

    private static List<float>? ReadNumbers(JsonElement array)
    {
        var values = new List<float>(array.GetArrayLength());
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            values.Add(element.GetSingle());
        }

        return values;
    }

    private EmbeddingResult LoggedFailure(EmbeddingFailureKind kind, string message)
    {
        _logger?.LogWarning(
            "Knowledge embeddings unavailable ({Kind}): {Message}. Retrieval and writes fall back to full text.",
            kind,
            message);
        return EmbeddingResult.Fail(kind, message);
    }

    private Uri ResolveEndpoint()
    {
        var configured = string.IsNullOrWhiteSpace(_options.Endpoint) ? "/embeddings" : _options.Endpoint.Trim();
        if (Uri.TryCreate(configured, UriKind.Absolute, out var absolute))
        {
            return absolute;
        }

        var baseAddress = _client.BaseAddress;
        if (baseAddress is null &&
            Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var configuredBase))
        {
            baseAddress = configuredBase;
        }

        if (baseAddress is null)
        {
            throw new InvalidOperationException(
                "The embedding endpoint is relative and no base URL is configured.");
        }

        // The OpenAI-compatible endpoint lives under the configured base path (for example
        // http://localhost:11434/v1/embeddings), so a leading slash on the endpoint is relative
        // to the base path, not the host root.
        var baseText = baseAddress.ToString();
        if (!baseText.EndsWith('/'))
        {
            baseText += "/";
        }

        return new Uri(new Uri(baseText, UriKind.Absolute), configured.TrimStart('/'));
    }
}
