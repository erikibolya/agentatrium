using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Worker.Core;

/// <summary>Executes OpenCode commands from the server against this machine's OpenCode server.</summary>
public sealed class WorkerOpenCodeExecutor : IWorkerCommandExecutor, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly OpenCodeRunApi _api;
    private readonly OpenCodeLiveProbe _live;
    private readonly WorkerPathMapper _paths;

    public WorkerOpenCodeExecutor(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!Uri.TryCreate(config.OpenCodeUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            throw new ArgumentException("OpenCodeUrl must be an absolute URL.", nameof(config));
        }

        _http = new HttpClient
        {
            BaseAddress = baseUri,
            Timeout = Timeout.InfiniteTimeSpan
        };
        if (!string.IsNullOrWhiteSpace(config.OpenCodePassword))
        {
            var credentials = Convert.ToBase64String(
                System.Text.Encoding.UTF8.GetBytes(
                    $"{config.OpenCodeUsername}:{config.OpenCodePassword}"));
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        }

        _api = new OpenCodeRunApi(_http, NullLogger<OpenCodeRunApi>.Instance);
        _live = new OpenCodeLiveProbe(_http);
        _paths = new WorkerPathMapper(config.PathMappings);
    }

    public async Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        switch (kind)
        {
            case WorkerCommandKinds.OpenCodeCreateSession:
            {
                var payload = Deserialize<CreateSessionPayload>(payloadJson);
                var sessionKind = payload.Chat
                    ? OpenCodeSessionKind.Chat
                    : payload.Reviewer
                        ? OpenCodeSessionKind.Review
                        : OpenCodeSessionKind.Run;
                var session = await _api.CreateSessionAsync(
                    _paths.Map(payload.Directory),
                    payload.Title,
                    sessionKind,
                    cancellationToken);
                return JsonSerializer.Serialize(session, JsonOptions);
            }
            case WorkerCommandKinds.OpenCodeSetAgent:
            {
                var payload = Deserialize<SetAgentPayload>(payloadJson);
                await _api.SetAgentAsync(payload.SessionId, payload.Agent, payload.Model, cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.OpenCodePrompt:
            {
                var payload = Deserialize<PromptPayload>(payloadJson);
                await _api.PromptAsync(payload.SessionId, payload.Text, cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.OpenCodeWait:
            {
                var payload = Deserialize<WaitPayload>(payloadJson);
                await _api.WaitAsync(payload.SessionId, payload.Deadline, cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.OpenCodeMessages:
            {
                var payload = Deserialize<SessionPayload>(payloadJson);
                return JsonSerializer.Serialize(
                    await _api.GetMessagesAsync(payload.SessionId, cancellationToken),
                    JsonOptions);
            }
            case WorkerCommandKinds.OpenCodeStats:
            {
                var payload = Deserialize<SessionPayload>(payloadJson);
                return JsonSerializer.Serialize(
                    await _api.GetStatsAsync(payload.SessionId, cancellationToken),
                    JsonOptions);
            }
            case WorkerCommandKinds.OpenCodeDiff:
            {
                var payload = Deserialize<SessionPayload>(payloadJson);
                return JsonSerializer.Serialize(
                    await _api.GetDiffAsync(payload.SessionId, cancellationToken),
                    JsonOptions);
            }
            case WorkerCommandKinds.OpenCodeInterrupt:
            {
                var payload = Deserialize<SessionPayload>(payloadJson);
                await _api.InterruptAsync(payload.SessionId, cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.OpenCodeLive:
            {
                return JsonSerializer.Serialize(
                    await _live.ReadAsync(cancellationToken),
                    JsonOptions);
            }
            default:
                throw new InvalidOperationException($"Unknown worker command '{kind}'.");
        }
    }

    private static T Deserialize<T>(string payloadJson) =>
        JsonSerializer.Deserialize<T>(payloadJson, JsonOptions)
        ?? throw new InvalidOperationException("The worker command payload was empty or malformed.");

    public void Dispose() => _http.Dispose();

    private sealed record CreateSessionPayload(
        string Directory,
        string Title,
        bool Reviewer = false,
        bool Chat = false);
    private sealed record SetAgentPayload(string SessionId, string Agent, OpenCodeModelRef? Model);
    private sealed record PromptPayload(string SessionId, string Text);
    private sealed record WaitPayload(string SessionId, DateTimeOffset Deadline);
    private sealed record SessionPayload(string SessionId);
}
