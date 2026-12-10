using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Fixtures;

/// <summary>Scripted behaviour of <see cref="FakeOpenCodeServer"/>.</summary>
public enum FakeOpenCodeMode
{
    /// <summary>Create, prompt and wait succeed without touching the session directory.</summary>
    Succeed,

    /// <summary>Wait writes <see cref="FakeOpenCodeServer.EditRelativePath"/> into the session directory, then succeeds.</summary>
    SucceedWithEdit,

    /// <summary>Prompt returns a scripted failure; wait returns 503.</summary>
    Fail,

    /// <summary>Wait blocks until the request is cancelled.</summary>
    Hang,

    /// <summary>Create returns a directory different from the requested one.</summary>
    WrongDirectory,

    /// <summary>Wait completes with a pending permission request on the published permission endpoint.</summary>
    PermissionAsked,

    /// <summary>Prompt succeeds, then wait returns 204 with a failed idle message and session outcome.</summary>
    IdleFailed,

    /// <summary>Prompt succeeds, then wait returns 503 without changing the session.</summary>
    WaitFailed
}

/// <summary>A request received by <see cref="FakeOpenCodeServer"/>.</summary>
public sealed record FakeOpenCodeRequest(
    string Method,
    string Path,
    string? Body,
    string? Authorization,
    DateTimeOffset ReceivedAt);

/// <summary>Snapshot of a fake OpenCode session.</summary>
public sealed record FakeOpenCodeSession(
    string Id,
    string RequestedDirectory,
    string Directory,
    string Title,
    string? Agent,
    OpenCodeModelRef? Model,
    string? Prompt,
    string Status,
    string? Outcome,
    string? EditedFile,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// In-process Kestrel server that mimics the published OpenCode v2 HttpApi envelopes used by
/// the supervisor. The server binds a random loopback port, records every request and can be
/// scripted per test. Requests that do not match the published body shapes are rejected.
/// </summary>
public sealed class FakeOpenCodeServer : IAsyncDisposable
{
    private const decimal CostPerSession = 0.01m;
    private const long InputTokensPerSession = 1000;
    private const long OutputTokensPerSession = 234;
    private const long ReasoningTokensPerSession = 10;

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<FakeOpenCodeRequest> _requests = new();
    private volatile FakeOpenCodeMode _mode;
    private int _sessionCounter;
    private int _disposed;
    private string _editRelativePath = "agent-output.txt";
    private IReadOnlyList<string> _deletedRelativePaths = [];
    private string _editContent = "edited by fake agent\n";
    private int _promptStatusCode = StatusCodes.Status200OK;
    private int _promptFailureStatusCode = StatusCodes.Status502BadGateway;
    private int _messagePageSize = 100;
    private string? _promptFailureTag = "SkillLoadError";
    private string? _requiredAuthorization;

    private static readonly string[] CreateSessionProperties =
    [
        "id", "parentID", "title", "agent", "model", "location", "metadata", "permissions"
    ];

    private static readonly string[] AgentProperties = ["agent"];
    private static readonly string[] ModelProperties = ["model"];
    private static readonly string[] PromptProperties =
    [
        "id", "text", "files", "agents", "skills", "metadata", "delivery", "resume"
    ];

    private FakeOpenCodeServer(FakeOpenCodeMode mode, string? basePath)
    {
        _mode = mode;
        BasePath = NormalizeBasePath(basePath);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });

        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();

        MapEndpoints(_app);
    }

    /// <summary>Base address of the running server, with a trailing slash.</summary>
    public Uri BaseAddress { get; private set; } = null!;

    /// <summary>Optional route prefix, normalised to start with '/' and not end with '/'.</summary>
    public string BasePath { get; }

    public bool IsRunning { get; private set; }

    /// <summary>Scripted behaviour; may be changed between calls while the server runs.</summary>
    public FakeOpenCodeMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    /// <summary>File written into the session directory in <see cref="FakeOpenCodeMode.SucceedWithEdit"/> mode.</summary>
    public string EditRelativePath
    {
        get => _editRelativePath;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || System.IO.Path.IsPathRooted(value))
            {
                throw new ArgumentException("The edit path must be relative.", nameof(value));
            }

            _editRelativePath = value;
        }
    }

    /// <summary>Content of the file written in <see cref="FakeOpenCodeMode.SucceedWithEdit"/> mode.</summary>
    public string EditContent
    {
        get => _editContent;
        set => _editContent = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Relative files removed from the session directory in <see cref="FakeOpenCodeMode.SucceedWithEdit"/>
    /// mode. A Design Studio implementation must remove the Design Lab wrapper, so a test can make
    /// the fake programmer delete the generated variant.
    /// </summary>
    public IReadOnlyList<string> DeletedRelativePaths
    {
        get => _deletedRelativePaths;
        set => _deletedRelativePaths = value ?? [];
    }

    /// <summary>Text returned by the assistant message.</summary>
    public string AssistantReply { get; set; } = "Fake agent completed the task.";

    /// <summary>
    /// Optional per-prompt reply selector. It receives the prompt text and returns the assistant
    /// text for that session, which lets one fake server serve a builder and a reviewer with
    /// different scripted answers. Null keeps <see cref="AssistantReply"/>.
    /// </summary>
    public Func<string?, string>? ReplySelector { get; set; }

    /// <summary>Error text returned by the scripted failure modes.</summary>
    public string FailureMessage { get; set; } = "Scripted OpenCode failure.";

    /// <summary>Status code returned by a successful prompt. Defaults to the published 200.</summary>
    public int PromptStatusCode
    {
        get => _promptStatusCode;
        set => _promptStatusCode = value is >= 200 and < 300
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The prompt status must be 2xx.");
    }

    /// <summary>Status code returned by a failing prompt. Defaults to the published 502.</summary>
    public int PromptFailureStatusCode
    {
        get => _promptFailureStatusCode;
        set => _promptFailureStatusCode = value is >= 400 and < 600
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The prompt failure must be 4xx or 5xx.");
    }

    /// <summary>
    /// Error tag returned by a failing prompt. Defaults to SkillLoadError for a 502; set to
    /// null to simulate a proxy 502 without the tag.
    /// </summary>
    public string? PromptFailureTag
    {
        get => _promptFailureTag;
        set => _promptFailureTag = value;
    }

    /// <summary>Maximum messages per page; set to 1 to exercise cursor following.</summary>
    public int MessagePageSize
    {
        get => _messagePageSize;
        set => _messagePageSize = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The page size must be positive.");
    }

    /// <summary>When true the legacy <c>/global/health</c> endpoint responds; default is 404.</summary>
    public bool HealthEndpointAvailable { get; set; }

    /// <summary>When false <c>/api/info</c> returns 503 so the legacy health fallback is used.</summary>
    public bool InfoEndpointAvailable { get; set; } = true;

    /// <summary>Delay before a failing wait writes its body, for timeout-during-body tests.</summary>
    public int WaitFailureBodyDelayMs { get; set; }

    /// <summary>When true the message, stats and diff endpoints return malformed JSON.</summary>
    public bool ReturnMalformedJson { get; set; }

    /// <summary>Status returned by the interrupt endpoint; 200 by default. Set 5xx to fail a cleanup.</summary>
    public int InterruptFailureStatusCode { get; set; } = StatusCodes.Status200OK;

    /// <summary>
    /// Requires HTTP Basic auth on every request with the given credentials. Returns 401 when
    /// the header is missing or wrong, so tests can prove a client sends the configured secret.
    /// </summary>
    public void RequireBasicAuth(string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);

        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        _requiredAuthorization = "Basic " + token;
    }

    /// <summary>Requests received so far, in arrival order.</summary>
    public IReadOnlyList<FakeOpenCodeRequest> Requests => _requests.ToArray();

    /// <summary>Sessions created so far, ordered by id.</summary>
    public IReadOnlyList<FakeOpenCodeSession> Sessions
    {
        get
        {
            var sessions = _sessions.Values.Select(session => session.Snapshot()).ToList();
            sessions.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));
            return sessions;
        }
    }

    public static async Task<FakeOpenCodeServer> StartAsync(
        FakeOpenCodeMode mode = FakeOpenCodeMode.Succeed,
        CancellationToken cancellationToken = default,
        string? basePath = null)
    {
        var server = new FakeOpenCodeServer(mode, basePath);
        try
        {
            await server.StartCoreAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Creates an HTTP client bound to this server with a finite timeout.</summary>
    public HttpClient CreateClient() => new()
    {
        BaseAddress = BaseAddress,
        Timeout = TimeSpan.FromSeconds(10)
    };

    public FakeOpenCodeSession? FindSession(string id) =>
        _sessions.TryGetValue(id, out var session) ? session.Snapshot() : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        IsRunning = false;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutdown is best effort; the process is going away with the test anyway.
        }

        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await _app.StartAsync(cancellationToken).ConfigureAwait(false);

        var server = _app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(address))
        {
            await _app.StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("The fake OpenCode server did not expose a listening address.");
        }

        BaseAddress = new Uri(address.EndsWith('/') ? address : address + "/");
        IsRunning = true;
    }

    private void MapEndpoints(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var expected = _requiredAuthorization;
            if (expected is not null &&
                !string.Equals(context.Request.Headers.Authorization, expected, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers["WWW-Authenticate"] = "Basic realm=\"opencode\"";
                return;
            }

            await next(context);
        });

        app.MapGet(Route("/global/health"), GetLegacyHealth);
        app.MapGet(Route("/api/info"), GetInfo);
        app.MapPost(Route("/api/session"), CreateSessionAsync);
        app.MapGet(Route("/api/session/active"), GetActiveSessions);
        app.MapGet(Route("/api/session/{id}"), GetSession);
        app.MapPost(Route("/api/session/{id}/agent"), SetAgentAsync);
        app.MapPost(Route("/api/session/{id}/model"), SetModelAsync);
        app.MapPost(Route("/api/session/{id}/prompt"), PromptAsync);
        app.MapPost(Route("/api/session/{id}/interrupt"), Interrupt);
        app.MapPost(Route("/api/experimental/session/{id}/wait"), WaitAsync);
        app.MapGet(Route("/api/session/{id}/message"), GetMessages);
        app.MapGet(Route("/api/experimental/session/stats"), GetStats);
        app.MapGet(Route("/api/session/{id}/diff"), GetDiff);
        app.MapGet(Route("/api/session/{id}/permission"), GetPermissions);
    }

    private string Route(string path) => BasePath + path;

    private IResult GetLegacyHealth(HttpContext context)
    {
        Record(context, null);

        if (!HealthEndpointAvailable)
        {
            return Results.NotFound();
        }

        return Results.Json(new
        {
            healthy = true,
            version = "fake-2.1.4"
        });
    }

    private IResult GetInfo(HttpContext context)
    {
        Record(context, null);

        if (!InfoEndpointAvailable)
        {
            return Results.Json(
                new
                {
                    _tag = "ServiceUnavailableError",
                    message = "The info endpoint is disabled.",
                    service = "fake"
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Json(new
        {
            version = "fake-2.1.4",
            pid = Environment.ProcessId,
            urls = new[] { BaseAddress.ToString() },
            paths = new { tmp = Path.GetTempPath() }
        });
    }

    private IResult GetActiveSessions(HttpContext context)
    {
        Record(context, null);

        var active = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var session in Sessions)
        {
            if (session.Status == "running")
            {
                active[session.Id] = new { type = "running" };
            }
        }

        return Results.Json(new { data = active });
    }

    private async Task<IResult> CreateSessionAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        using var document = TryParse(body);
        var root = document?.RootElement;
        var location = ReadObject(root, "location");
        var requestedDirectory = ReadString(location, "directory");

        if (string.IsNullOrWhiteSpace(requestedDirectory))
        {
            return InvalidRequest("location.directory is required.", "location.directory");
        }

        var unknownCreateProperty = RejectUnknownProperties(root, CreateSessionProperties, "session.create");
        if (unknownCreateProperty is not null)
        {
            return unknownCreateProperty;
        }

        var title = ReadString(root, "title") ?? "Fake session";
        var id = $"ses_{Interlocked.Increment(ref _sessionCounter):D4}";
        var directory = Mode == FakeOpenCodeMode.WrongDirectory
            ? requestedDirectory.TrimEnd('/', '\\') + "-wrong-directory"
            : requestedDirectory;

        var session = new SessionState(id, requestedDirectory, directory, title);
        _sessions[id] = session;

        return Results.Json(new { data = SessionInfo(session.Snapshot()) });
    }

    private async Task<IResult> SetAgentAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        using var document = TryParse(body);
        var root = document?.RootElement;

        var unknownAgentProperty = RejectUnknownProperties(root, AgentProperties, "session.switchAgent");
        if (unknownAgentProperty is not null)
        {
            return unknownAgentProperty;
        }

        var agent = ReadString(root, "agent");
        if (string.IsNullOrWhiteSpace(agent))
        {
            return InvalidRequest("agent is required.", "agent");
        }

        session.SetAgent(agent);
        return Results.NoContent();
    }

    private async Task<IResult> SetModelAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        using var document = TryParse(body);
        var root = document?.RootElement;

        var unknownModelProperty = RejectUnknownProperties(root, ModelProperties, "session.switchModel");
        if (unknownModelProperty is not null)
        {
            return unknownModelProperty;
        }

        var model = ReadObject(root, "model");
        var modelId = ReadString(model, "id");
        var providerId = ReadString(model, "providerID");

        if (string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(providerId))
        {
            return InvalidRequest("model.id and model.providerID are required.", "model");
        }

        session.SetModel(new OpenCodeModelRef(modelId, providerId, ReadString(model, "variant")));
        return Results.NoContent();
    }

    private async Task<IResult> PromptAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        using var document = TryParse(body);
        var root = document?.RootElement;

        var unknownPromptProperty = RejectUnknownProperties(root, PromptProperties, "session.prompt");
        if (unknownPromptProperty is not null)
        {
            return unknownPromptProperty;
        }

        var text = ReadString(root, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return InvalidRequest("text is required.", "text");
        }

        if (Mode == FakeOpenCodeMode.Fail)
        {
            session.Fail(FailureMessage);
            return PromptFailure();
        }

        var message = session.SetPrompt(text);
        if (PromptStatusCode != StatusCodes.Status200OK)
        {
            return Results.StatusCode(PromptStatusCode);
        }

        return Results.Json(new { data = UserInbox(session.Snapshot(), message) });
    }

    private IResult PromptFailure()
    {
        if (PromptFailureStatusCode == StatusCodes.Status502BadGateway)
        {
            if (string.Equals(PromptFailureTag, "SkillLoadError", StringComparison.Ordinal))
            {
                return Results.Json(
                    new
                    {
                        _tag = "SkillLoadError",
                        skill = "fake-skill",
                        message = FailureMessage
                    },
                    statusCode: PromptFailureStatusCode);
            }

            if (PromptFailureTag is null)
            {
                // A proxy 502 without the OpenCode error tag.
                return Results.Json(
                    new { error = FailureMessage },
                    statusCode: PromptFailureStatusCode);
            }

            return Results.Json(
                new
                {
                    _tag = PromptFailureTag,
                    message = FailureMessage
                },
                statusCode: PromptFailureStatusCode);
        }

        return Results.Json(
            new
            {
                _tag = "UnknownError",
                message = FailureMessage
            },
            statusCode: PromptFailureStatusCode);
    }

    private async Task<IResult> WaitAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        switch (Mode)
        {
            case FakeOpenCodeMode.Fail:
                if (WaitFailureBodyDelayMs > 0)
                {
                    // Simulate a proxy that sends 503 headers and stalls the body while the
                    // agent is still running. The client should time out and interrupt.
                    var payload = JsonSerializer.Serialize(new
                    {
                        _tag = "ServiceUnavailableError",
                        message = FailureMessage,
                        service = "fake"
                    });

                    try
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.ContentType = "application/json";
                        await context.Response.StartAsync(cancellationToken).ConfigureAwait(false);
                        await Task.Delay(WaitFailureBodyDelayMs, cancellationToken).ConfigureAwait(false);
                        await context.Response.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // The client gave up; leave the session running so the interrupt is observable.
                    }

                    return Results.Empty;
                }

                session.Fail(FailureMessage);
                return Results.Json(
                    new
                    {
                        _tag = "ServiceUnavailableError",
                        message = FailureMessage,
                        service = "fake"
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case FakeOpenCodeMode.Hang:
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The client gave up; there is no response left to write.
                }

                return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);

            case FakeOpenCodeMode.PermissionAsked:
                session.SetWaitingForPermission();
                return Results.NoContent();

            case FakeOpenCodeMode.IdleFailed:
                session.Fail(FailureMessage);
                return Results.NoContent();

            case FakeOpenCodeMode.WaitFailed:
                return Results.Json(
                    new
                    {
                        _tag = "ServiceUnavailableError",
                        message = FailureMessage,
                        service = "fake"
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case FakeOpenCodeMode.SucceedWithEdit:
                var editFailure = await TryWriteEditAsync(session, cancellationToken).ConfigureAwait(false);
                if (editFailure is not null)
                {
                    return editFailure;
                }

                break;
        }

        session.Complete(ReplySelector?.Invoke(session.Prompt) ?? AssistantReply);
        return Results.NoContent();
    }

    private IResult Interrupt(HttpContext context, string id)
    {
        Record(context, null);

        if (InterruptFailureStatusCode is < 200 or >= 300)
        {
            return Results.Json(
                new { _tag = "UnknownError", message = "Scripted interrupt failure." },
                statusCode: InterruptFailureStatusCode);
        }

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        var interrupted = session.Interrupt();
        return Results.Json(new { interrupted });
    }

    private IResult GetSession(HttpContext context, string id)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        return Results.Json(new { data = SessionInfo(session.Snapshot()) });
    }

    private IResult GetMessages(HttpContext context, string id)
    {
        Record(context, null);

        if (ReturnMalformedJson)
        {
            return Results.Text("{ \"data\": [", "application/json");
        }

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        var snapshot = session.Snapshot();
        var type = context.Request.Query["type"].FirstOrDefault();
        var orderValue = context.Request.Query["order"].FirstOrDefault();
        var limitValue = context.Request.Query["limit"].FirstOrDefault();
        var cursorValue = context.Request.Query["cursor"].FirstOrDefault();

        if (cursorValue is not null && orderValue is not null)
        {
            return InvalidRequest("cursor must not be combined with order.", "order");
        }

        var order = orderValue ?? "asc";

        if (!string.Equals(order, "asc", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(order, "desc", StringComparison.OrdinalIgnoreCase))
        {
            return InvalidRequest("order must be 'asc' or 'desc'.", "order");
        }

        var limit = MessagePageSize;
        if (!string.IsNullOrWhiteSpace(limitValue) &&
            !int.TryParse(limitValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit))
        {
            return InvalidRequest("limit must be an integer.", "limit");
        }

        limit = Math.Clamp(limit, 1, MessagePageSize);

        var offset = 0;
        if (!string.IsNullOrWhiteSpace(cursorValue) &&
            !int.TryParse(cursorValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
        {
            return InvalidRequest("cursor is not valid.", "cursor");
        }

        var messages = session.SnapshotMessages()
            .Where(message => string.IsNullOrWhiteSpace(type) ||
                              string.Equals(message.Type, type, StringComparison.Ordinal))
            .OrderBy(message => message.Created)
            .ToList();

        if (string.Equals(order, "desc", StringComparison.OrdinalIgnoreCase))
        {
            messages.Reverse();
        }

        offset = Math.Clamp(offset, 0, messages.Count);
        var page = messages.Skip(offset).Take(limit).Select(message => SerializeMessage(snapshot, message)).ToArray();
        var next = offset + page.Length < messages.Count
            ? (offset + page.Length).ToString(CultureInfo.InvariantCulture)
            : null;
        var previous = offset > 0
            ? Math.Max(0, offset - limit).ToString(CultureInfo.InvariantCulture)
            : null;

        return Results.Json(new
        {
            data = page,
            cursor = new { previous, next }
        });
    }

    private IResult GetStats(HttpContext context)
    {
        Record(context, null);

        if (ReturnMalformedJson)
        {
            return Results.Text("{ \"data\": {", "application/json");
        }

        var sessions = Sessions;
        var count = sessions.Count;
        var prompts = sessions.Count(session => session.Prompt is not null);

        return Results.Json(new
        {
            data = new
            {
                range = new { from = 0L, to = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                sessions = count,
                subagents = 0,
                prompts,
                steps = prompts,
                tokens = new
                {
                    input = InputTokensPerSession * count,
                    output = OutputTokensPerSession * count,
                    reasoning = ReasoningTokensPerSession * count,
                    cache = new { read = 0L, write = 0L }
                },
                cost = CostPerSession * count,
                tools = new
                {
                    mode = "summary",
                    totals = new { calls = 0, succeeded = 0, failed = 0, unfinished = 0 }
                },
                activeDays = 1,
                streak = 1,
                activity = Array.Empty<object>(),
                models = Array.Empty<object>()
            }
        });
    }

    private IResult GetDiff(HttpContext context, string id)
    {
        Record(context, null);

        if (ReturnMalformedJson)
        {
            return Results.Text("{ \"data\": [", "application/json");
        }

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        var snapshot = session.Snapshot();
        if (snapshot.EditedFile is null)
        {
            return Results.Json(new { data = Array.Empty<object>() });
        }

        var content = session.EditedContent ?? string.Empty;
        var lines = SplitLines(content);

        return Results.Json(new
        {
            data = new object[]
            {
                new
                {
                    file = snapshot.EditedFile,
                    patch = BuildPatch(snapshot.EditedFile, lines),
                    additions = lines.Length,
                    deletions = 0,
                    status = "added"
                }
            }
        });
    }

    private IResult GetPermissions(HttpContext context, string id)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFoundSession(id);
        }

        var snapshot = session.Snapshot();
        var permissions = snapshot.Status == "waiting_for_permission"
            ? new object[]
            {
                new
                {
                    id = $"per_{session.Id}",
                    sessionID = session.Id,
                    action = "bash",
                    resources = new[] { "verify.sh" }
                }
            }
            : Array.Empty<object>();

        return Results.Json(new { data = permissions });
    }

    private async Task<IResult?> TryWriteEditAsync(SessionState session, CancellationToken cancellationToken)
    {
        var relativePath = EditRelativePath;
        var content = EditContent;

        try
        {
            Directory.CreateDirectory(session.Directory);
            var target = System.IO.Path.Combine(session.Directory, relativePath);
            var parent = System.IO.Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await File.WriteAllTextAsync(target, content, cancellationToken).ConfigureAwait(false);
            session.MarkEdited(relativePath, content);

            foreach (var deleted in _deletedRelativePaths)
            {
                var deletedTarget = System.IO.Path.Combine(session.Directory, deleted);
                if (File.Exists(deletedTarget))
                {
                    File.Delete(deletedTarget);
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.Fail(ex.Message);
            return Results.Json(
                new { _tag = "UnknownError", message = $"fake edit failed: {ex.Message}" },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static object SessionInfo(FakeOpenCodeSession snapshot)
    {
        var info = new Dictionary<string, object?>
        {
            ["id"] = snapshot.Id,
            ["projectID"] = "proj_fake",
            ["cost"] = CostPerSession,
            ["tokens"] = TokenUsage(
                InputTokensPerSession,
                OutputTokensPerSession,
                ReasoningTokensPerSession),
            ["time"] = new { created = snapshot.CreatedAt, updated = snapshot.UpdatedAt },
            ["location"] = new { directory = snapshot.Directory }
        };

        if (!string.IsNullOrEmpty(snapshot.Title))
        {
            info["title"] = snapshot.Title;
        }

        if (snapshot.Agent is not null)
        {
            info["agent"] = snapshot.Agent;
        }

        if (snapshot.Model is not null)
        {
            info["model"] = ModelRefJson(snapshot.Model);
        }

        if (snapshot.Outcome is not null)
        {
            info["outcome"] = snapshot.Outcome;
        }

        return info;
    }

    private static object TokenUsage(long input, long output, long reasoning) => new
    {
        input,
        output,
        reasoning,
        cache = new { read = 0L, write = 0L }
    };

    private static Dictionary<string, object?> ModelRefJson(OpenCodeModelRef model)
    {
        var result = new Dictionary<string, object?>
        {
            ["id"] = model.Id,
            ["providerID"] = model.ProviderId
        };

        if (!string.IsNullOrWhiteSpace(model.Variant))
        {
            result["variant"] = model.Variant;
        }

        return result;
    }

    private static object UserInbox(FakeOpenCodeSession session, FakeMessage message) => new
    {
        id = message.Id,
        sessionID = session.Id,
        time = new { created = message.Created },
        type = "user",
        payload = new { text = message.Text },
        delivery = "steer"
    };

    private static object SerializeMessage(FakeOpenCodeSession session, FakeMessage message)
    {
        var common = new Dictionary<string, object?>
        {
            ["id"] = message.Id,
            ["time"] = new { created = message.Created },
            ["type"] = message.Type
        };

        switch (message.Type)
        {
            case "assistant":
                common["agent"] = session.Agent ?? "build";
                common["model"] = ModelRefJson(session.Model ?? new OpenCodeModelRef("fake-model", "fake-provider"));
                common["content"] = AssistantContent(message.Text);
                return common;

            case "user":
                common["text"] = message.Text;
                return common;

            case "idle":
                common["outcome"] = message.Outcome ?? "succeeded";
                if (message.ErrorType is not null)
                {
                    common["error"] = new
                    {
                        type = message.ErrorType,
                        message = message.ErrorMessage ?? string.Empty
                    };
                }

                return common;

            default:
                common["text"] = message.Text;
                return common;
        }
    }

    private static object[] AssistantContent(string text)
    {
        var content = new List<object>
        {
            new { type = "reasoning", text = "fake reasoning" }
        };

        if (!string.IsNullOrEmpty(text))
        {
            content.Add(new { type = "text", text });
        }

        return content.ToArray();
    }

    private void Record(HttpContext context, string? body)
    {
        _requests.Enqueue(new FakeOpenCodeRequest(
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            body,
            context.Request.Headers.Authorization,
            DateTimeOffset.UtcNow));
    }

    private static IResult? RejectUnknownProperties(
        JsonElement? root,
        string[] allowed,
        string operation)
    {
        if (root is not { ValueKind: JsonValueKind.Object } element)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                return InvalidRequest(
                    $"Unknown property '{property.Name}' for {operation}.",
                    property.Name);
            }
        }

        return null;
    }

    private static IResult InvalidRequest(string message, string field) =>
        Results.Json(
            new
            {
                _tag = "InvalidRequestError",
                message,
                field
            },
            statusCode: StatusCodes.Status400BadRequest);

    private static IResult NotFoundSession(string id) =>
        Results.Json(
            new
            {
                _tag = "SessionNotFoundError",
                sessionID = id,
                message = $"Session '{id}' was not found."
            },
            statusCode: StatusCodes.Status404NotFound);

    private static string NormalizeBasePath(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return string.Empty;
        }

        var trimmed = basePath.Trim('/');
        return trimmed.Length == 0 ? string.Empty : "/" + trimmed;
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);

        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static JsonDocument? TryParse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? ReadObject(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue) ||
            propertyValue.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return propertyValue;
    }

    private static string? ReadString(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue) ||
            propertyValue.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return propertyValue.GetString();
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var propertyValue) ||
            propertyValue.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return propertyValue.GetString();
    }

    private static string[] SplitLines(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.Length == 0)
        {
            return [];
        }

        return normalized.TrimEnd('\n').Split('\n');
    }

    private static string BuildPatch(string file, string[] lines)
    {
        var builder = new StringBuilder();
        builder.Append("diff --git a/").Append(file).Append(" b/").Append(file).Append('\n');
        builder.Append("new file mode 100644\n");
        builder.Append("--- /dev/null\n");
        builder.Append("+++ b/").Append(file).Append('\n');
        builder.Append("@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");

        foreach (var line in lines)
        {
            builder.Append('+').Append(line).Append('\n');
        }

        return builder.ToString();
    }

    private sealed record FakeMessage(
        string Id,
        string Type,
        long Created,
        string Text,
        string? Outcome,
        string? ErrorType = null,
        string? ErrorMessage = null);

    private sealed class SessionState(string id, string requestedDirectory, string directory, string title)
    {
        private readonly object _gate = new();
        private readonly List<FakeMessage> _messages = [];
        private string? _agent;
        private OpenCodeModelRef? _model;
        private string? _prompt;
        private string _status = "created";
        private string? _outcome;
        private string? _editedFile;
        private string? _editedContent;
        private long _messageCounter;
        private long _lastCreated;
        private bool _assistantAdded;
        private bool _idleAdded;

        public string Id { get; } = id;

        public string RequestedDirectory { get; } = requestedDirectory;

        public string Directory { get; } = directory;

        public string Title { get; } = title;

        public long CreatedAt { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public long UpdatedAt { get; private set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public string? EditedContent
        {
            get
            {
                lock (_gate)
                {
                    return _editedContent;
                }
            }
        }

        public string? Prompt
        {
            get
            {
                lock (_gate)
                {
                    return _prompt;
                }
            }
        }

        public void SetAgent(string? agent)
        {
            lock (_gate)
            {
                _agent = agent;
                UpdatedAt = NextCreated();
            }
        }

        public void SetModel(OpenCodeModelRef model)
        {
            lock (_gate)
            {
                _model = model;
                UpdatedAt = NextCreated();
            }
        }

        public FakeMessage SetPrompt(string prompt)
        {
            lock (_gate)
            {
                _prompt = prompt;
                _status = "running";
                _outcome = null;
                _assistantAdded = false;
                _idleAdded = false;
                var message = NewMessage("user", prompt, null);
                _messages.Add(message);
                UpdatedAt = message.Created;
                return message;
            }
        }

        public void SetWaitingForPermission()
        {
            lock (_gate)
            {
                _status = "waiting_for_permission";
                _outcome = null;
                UpdatedAt = NextCreated();
            }
        }

        public void Complete(string reply)
        {
            lock (_gate)
            {
                _status = "completed";
                _outcome = "succeeded";

                if (!_assistantAdded)
                {
                    _messages.Add(NewMessage("assistant", reply, null));
                    _assistantAdded = true;
                }

                if (!_idleAdded)
                {
                    _messages.Add(NewMessage("idle", string.Empty, "succeeded"));
                    _idleAdded = true;
                }

                UpdatedAt = NextCreated();
            }
        }

        public void Fail(string? errorMessage = null)
        {
            lock (_gate)
            {
                _status = "failed";
                _outcome = "failed";

                if (!_idleAdded)
                {
                    _messages.Add(NewMessage(
                        "idle",
                        string.Empty,
                        "failed",
                        errorMessage is null ? null : "error",
                        errorMessage));
                    _idleAdded = true;
                }

                UpdatedAt = NextCreated();
            }
        }

        public bool Interrupt()
        {
            lock (_gate)
            {
                if (_status is not "running")
                {
                    return false;
                }

                _status = "interrupted";
                _outcome = "interrupted";

                if (!_idleAdded)
                {
                    _messages.Add(NewMessage("idle", string.Empty, "interrupted"));
                    _idleAdded = true;
                }

                UpdatedAt = NextCreated();
                return true;
            }
        }

        public void MarkEdited(string file, string content)
        {
            lock (_gate)
            {
                _editedFile = file;
                _editedContent = content;
                UpdatedAt = NextCreated();
            }
        }

        public IReadOnlyList<FakeMessage> SnapshotMessages()
        {
            lock (_gate)
            {
                return _messages.ToArray();
            }
        }

        public FakeOpenCodeSession Snapshot()
        {
            lock (_gate)
            {
                return new FakeOpenCodeSession(
                    Id,
                    RequestedDirectory,
                    Directory,
                    Title,
                    _agent,
                    _model,
                    _prompt,
                    _status,
                    _outcome,
                    _editedFile,
                    CreatedAt,
                    UpdatedAt);
            }
        }

        private FakeMessage NewMessage(
            string type,
            string text,
            string? outcome,
            string? errorType = null,
            string? errorMessage = null)
        {
            var created = NextCreated();
            return new FakeMessage(
                $"msg_{Id}_{++_messageCounter:D4}",
                type,
                created,
                text,
                outcome,
                errorType,
                errorMessage);
        }

        private long NextCreated()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _lastCreated = now > _lastCreated ? now : _lastCreated + 1;
            return _lastCreated;
        }
    }
}
