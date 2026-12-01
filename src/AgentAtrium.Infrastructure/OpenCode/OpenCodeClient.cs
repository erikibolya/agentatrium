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
            using var response = await http.GetAsync("/global/health", cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
                var version = ReadString(document?.RootElement, "version");
                return new OpenCodeHealth(true, version, "OpenCode API reachable");
            }

            return await ProbeInfoAsync(cancellationToken);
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
            using var response = await http.GetAsync("/api/session/active", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
                {
                    root = sessions;
                }
                else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    root = data;
                }
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<OpenCodeSessionInfo>();
            foreach (var item in root.EnumerateArray())
            {
                var id = ReadString(item, "id") ?? ReadString(item, "sessionID");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                result.Add(new OpenCodeSessionInfo(
                    id,
                    ReadString(item, "title"),
                    ReadString(item, "directory") ?? ReadString(item, "path"),
                    ReadString(item, "status")));
            }

            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug(ex, "OpenCode active session query failed");
            return [];
        }
    }

    private async Task<OpenCodeHealth> ProbeInfoAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("/api/info", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new OpenCodeHealth(false, null, $"HTTP {(int)response.StatusCode}");
        }

        var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        var version = ReadString(document?.RootElement, "version");
        return new OpenCodeHealth(true, version, "OpenCode API reachable");
    }

    private static string? ReadString(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue))
        {
            return null;
        }

        return propertyValue.ValueKind switch
        {
            JsonValueKind.String => propertyValue.GetString(),
            JsonValueKind.Object => propertyValue.GetRawText(),
            _ => null
        };
    }
}
