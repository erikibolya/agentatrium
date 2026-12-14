using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>The worker-facing server calls used by the tray app.</summary>
public interface IWorkerApiClient : IDisposable
{
    Task<WorkerHeartbeatResponse> HeartbeatAsync(
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken = default);

    Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default);

    Task<WorkerCommandView?> NextCommandAsync(
        IReadOnlyList<WorkerCommandLane>? availableLanes = null,
        CancellationToken cancellationToken = default);

    Task<WorkerCommandCompletionResult> CompleteCommandAsync(
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default);
}

/// <summary>HTTP implementation. The bearer token is attached per client and never logged.</summary>
public sealed class WorkerApiClient : IWorkerApiClient
{
    // Heartbeat and claim calls stay short; a stuck poll must not hold the worker's heartbeat.
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(20);

    // A completion can carry the full evidence snapshot (25 MiB raw, ~33 MiB as base64 JSON). The
    // shared five-minute budget covers the transport and the server's write; the route itself uses
    // the larger WorkerCommandLimits body ceiling.
    private static readonly TimeSpan CompletionRequestTimeout =
        WorkerCommandLimits.CompletionPostTimeout;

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
            // Each call applies its own timeout (short for heartbeat/claim, long for completion).
            Timeout = Timeout.InfiniteTimeSpan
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
        using var timeout = CreateTimeout(cancellationToken, DefaultRequestTimeout);
        using var response = await _http.PostAsJsonAsync(
            "api/worker/heartbeat",
            request,
            timeout.Token);
        return await ReadAsync<WorkerHeartbeatResponse>(response, timeout.Token);
    }

    public async Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CreateTimeout(cancellationToken, DefaultRequestTimeout);
        using var response = await _http.GetAsync("api/worker/me", timeout.Token);
        return await ReadAsync<WorkerView>(response, timeout.Token);
    }

    public async Task<WorkerCommandView?> NextCommandAsync(
        IReadOnlyList<WorkerCommandLane>? availableLanes = null,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateTimeout(cancellationToken, DefaultRequestTimeout);
        var claim = new WorkerCommandClaimRequest(
            availableLanes?.Select(lane => lane.ToString()).ToArray());
        using var response = await _http.PostAsJsonAsync(
            "api/worker/commands/next",
            claim,
            timeout.Token);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        return await ReadAsync<WorkerCommandView>(response, timeout.Token);
    }

    public async Task<WorkerCommandCompletionResult> CompleteCommandAsync(
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        using var timeout = CreateTimeout(cancellationToken, CompletionRequestTimeout);
        using var response = await _http.PostAsJsonAsync(
            $"api/worker/commands/{commandId}/complete",
            result,
            timeout.Token);

        // An oversized completion is terminal. Retrying the same body cannot succeed, so the
        // worker gets a typed outcome and reports the dropped result instead of losing it silently
        // or looping.
        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.TooLarge,
                null,
                $"The worker server rejected the result because it exceeds the completion size limit.");
        }

        // A missing row is terminal, not a transient failure: the worker reports it instead of
        // retrying forever. The typed outcome keeps the caller from treating it as success.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.NotFound,
                null,
                "The server no longer has a live command row for this result.");
        }

        // An older server answers an applied completion with 204 and no body; keep the rolling
        // deploy compatible.
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.Applied,
                result.Success ? WorkerCommandStatus.Completed : WorkerCommandStatus.Failed,
                null);
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            throw new WorkerApiException(
                response.StatusCode,
                $"The command result was rejected: {Cap(body)}");
        }

        var completion = await response.Content.ReadFromJsonAsync<WorkerCommandCompletionResult>(
            timeout.Token);
        return completion ?? throw new WorkerApiException(
            response.StatusCode,
            "The worker server returned an empty completion response.");
    }

    private static CancellationTokenSource CreateTimeout(
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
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
