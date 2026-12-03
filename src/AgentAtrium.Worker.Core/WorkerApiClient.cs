using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>The worker-facing server calls used by the tray app.</summary>
public interface IWorkerApiClient : IDisposable
{
    Task<WorkerHeartbeatResponse> HeartbeatAsync(
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken = default);

    Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default);

    Task<WorkerCommandView?> NextCommandAsync(CancellationToken cancellationToken = default);

    Task CompleteCommandAsync(
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default);
}

/// <summary>HTTP implementation. The bearer token is attached per client and never logged.</summary>
public sealed class WorkerApiClient : IWorkerApiClient
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public WorkerApiClient(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _ownsClient = false;
    }

    private WorkerApiClient(HttpClient http, bool ownsClient)
    {
        _http = http;
        _ownsClient = ownsClient;
    }

    public static WorkerApiClient Create(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!Uri.TryCreate(config.ServerUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            throw new ArgumentException("The worker server URL is not an absolute URL.", nameof(config));
        }

        var client = new HttpClient
        {
            BaseAddress = baseUri,
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.Token);
        return new WorkerApiClient(client, ownsClient: true);
    }

    public async Task<WorkerHeartbeatResponse> HeartbeatAsync(
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _http.PostAsJsonAsync(
            "api/worker/heartbeat",
            request,
            cancellationToken);
        return await ReadAsync<WorkerHeartbeatResponse>(response, cancellationToken);
    }

    public async Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("api/worker/me", cancellationToken);
        return await ReadAsync<WorkerView>(response, cancellationToken);
    }

    public async Task<WorkerCommandView?> NextCommandAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync("api/worker/commands/next", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        return await ReadAsync<WorkerCommandView>(response, cancellationToken);
    }

    public async Task CompleteCommandAsync(
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        using var response = await _http.PostAsJsonAsync(
            $"api/worker/commands/{commandId}/complete",
            result,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new WorkerApiException(
                response.StatusCode,
                $"The command result was rejected: {Cap(body)}");
        }
    }

    private static async Task<T> ReadAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken);
            return value ?? throw new WorkerApiException(
                response.StatusCode,
                "The worker server returned an empty response.");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new WorkerApiException(
            response.StatusCode,
            response.StatusCode == HttpStatusCode.Unauthorized
                ? "The worker token is invalid or revoked."
                : $"The worker server returned {(int)response.StatusCode}: {Cap(body)}");
    }

    private static string Cap(string value) =>
        value.Length <= 300 ? value : value[..300] + "…";

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}

/// <summary>A typed worker API failure with a human-readable message.</summary>
public sealed class WorkerApiException(HttpStatusCode statusCode, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}
