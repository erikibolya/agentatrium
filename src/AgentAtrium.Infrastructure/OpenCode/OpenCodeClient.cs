using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeClient(HttpClient http, ILogger<OpenCodeClient> logger) : IOpenCodeClient
{
    public async Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // GET /api/info is the published v2 health surface.
            using var response = await http.GetAsync(ResolveUri("/api/info"), cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
                var version = ReadString(document?.RootElement, "version");
                return new OpenCodeHealth(true, version, "OpenCode API reachable");
            }

            // Older servers only expose /global/health; keep it as a legacy fallback.
            return await ProbeLegacyHealthAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug(ex, "OpenCode health check failed");
            return new OpenCodeHealth(false, null, ex.Message);
        }
    }

    public async Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.GetAsync(ResolveUri("/api/session/active"), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;

            // Published shape: { "data": { "ses_x": { "type": "running" } } }.
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var result = new List<OpenCodeSessionInfo>();
            foreach (var session in data.EnumerateObject())
            {
                var status = ReadString(session.Value, "type");
                result.Add(new OpenCodeSessionInfo(session.Name, null, null, status));
            }

            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug(ex, "OpenCode active session query failed");
            return [];
        }
    }

    private async Task<OpenCodeHealth> ProbeLegacyHealthAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(ResolveUri("/global/health"), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new OpenCodeHealth(false, null, $"HTTP {(int)response.StatusCode}");
        }

        var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        var version = ReadString(document?.RootElement, "version");
        return new OpenCodeHealth(true, version, "OpenCode API reachable");
    }

    private Uri ResolveUri(string path)
    {
        var baseAddress = http.BaseAddress
            ?? throw new InvalidOperationException("The OpenCode client requires an HttpClient with a BaseAddress.");

        var normalizedBase = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, path.TrimStart('/'));
    }

    private static string? ReadString(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue))
        {
            return null;
        }

        return propertyValue.ValueKind == JsonValueKind.String
            ? propertyValue.GetString()
            : null;
    }
}
