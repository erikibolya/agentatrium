using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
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

    /// <summary>Prompt and wait return HTTP 500 with <see cref="FakeOpenCodeServer.FailureMessage"/>.</summary>
    Fail,

    /// <summary>Wait blocks until the request is cancelled.</summary>
    Hang,

    /// <summary>Create returns a directory different from the requested one.</summary>
    WrongDirectory,

    /// <summary>Wait returns a permission-required result instead of completing.</summary>
    PermissionAsked
}

/// <summary>A request received by <see cref="FakeOpenCodeServer"/>.</summary>
public sealed record FakeOpenCodeRequest(string Method, string Path, string? Body, DateTimeOffset ReceivedAt);

/// <summary>Snapshot of a fake OpenCode session.</summary>
public sealed record FakeOpenCodeSession(
    string Id,
    string RequestedDirectory,
    string Directory,
    string Title,
    string? Agent,
    string? Model,
    string? Prompt,
    string Status,
    string? EditedFile);

/// <summary>
/// In-process Kestrel server that mimics the parts of the OpenCode HTTP API the supervisor uses.
/// The server binds a random loopback port, records every request and can be scripted per test.
/// </summary>
public sealed class FakeOpenCodeServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<FakeOpenCodeRequest> _requests = new();
    private volatile FakeOpenCodeMode _mode;
    private int _sessionCounter;
    private int _disposed;
    private string _editRelativePath = "agent-output.txt";
    private string _editContent = "edited by fake agent\n";
    private int _promptStatusCode = StatusCodes.Status204NoContent;

    private FakeOpenCodeServer(FakeOpenCodeMode mode)
    {
        _mode = mode;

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

    /// <summary>Text returned by the message endpoint.</summary>
    public string AssistantReply { get; set; } = "Fake agent completed the task.";

    /// <summary>Error text returned by prompt and wait in <see cref="FakeOpenCodeMode.Fail"/> mode.</summary>
    public string FailureMessage { get; set; } = "Scripted OpenCode failure.";

    /// <summary>
    /// Status code returned by a successful prompt. Defaults to 204; set to 202 to exercise
    /// the queued response variant.
    /// </summary>
    public int PromptStatusCode
    {
        get => _promptStatusCode;
        set => _promptStatusCode = value is >= 200 and < 300
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The prompt status must be 2xx.");
    }

    /// <summary>When true the wait endpoint returns 404 so polling is used.</summary>
    public bool WaitEndpointUnavailable { get; set; }

    /// <summary>When true a successful wait returns 204, like the documented OpenCode server.</summary>
    public bool WaitReturnsNoContent { get; set; }

    /// <summary>When true the message and stats endpoints return malformed JSON.</summary>
    public bool ReturnMalformedJson { get; set; }

    /// <summary>When false <c>/global/health</c> returns 404 and the client must use <c>/api/info</c>.</summary>
    public bool HealthEndpointAvailable { get; set; } = true;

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
        CancellationToken cancellationToken = default)
    {
        var server = new FakeOpenCodeServer(mode);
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
        app.MapGet("/global/health", GetHealth);
        app.MapGet("/api/info", GetInfo);
        app.MapPost("/api/session", CreateSessionAsync);
        app.MapGet("/api/session/active", GetActiveSessions);
        app.MapGet("/api/session/{id}", GetSession);
        app.MapPost("/api/session/{id}/agent", SetAgentAsync);
        app.MapPost("/api/session/{id}/prompt", PromptAsync);
        app.MapPost("/api/experimental/session/{id}/wait", WaitAsync);
        app.MapGet("/api/session/{id}/message", GetMessages);
        app.MapGet("/api/experimental/session/stats", GetStats);
        app.MapPost("/api/session/{id}/interrupt", Interrupt);
        app.MapGet("/api/session/{id}/diff", GetDiff);
    }

    private IResult GetHealth(HttpContext context)
    {
        Record(context, null);

        if (!HealthEndpointAvailable)
        {
            return Results.NotFound(new { error = "The health endpoint is disabled." });
        }

        return Results.Json(new
        {
            healthy = true,
            version = "fake-1.0",
            message = "Fake OpenCode server"
        });
    }

    private IResult GetInfo(HttpContext context)
    {
        Record(context, null);

        return Results.Json(new
        {
            version = "fake-1.0",
            pid = Environment.ProcessId,
            urls = new[] { BaseAddress.ToString() },
            paths = new { tmp = Path.GetTempPath() }
        });
    }

    private IResult GetActiveSessions(HttpContext context)
    {
        Record(context, null);

        var active = Sessions
            .Where(session => session.Status is "prompted" or "running" or "waiting_for_permission")
            .Select(session => new
            {
                session.Id,
                session.Title,
                session.Directory,
                session.Status
            });

        return Results.Json(new { data = active });
    }

    private async Task<IResult> CreateSessionAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        using var document = TryParse(body);
        var root = document?.RootElement;
        var requestedDirectory = ReadString(root, "directory")
            ?? ReadDirectory(root, "location")
            ?? ReadString(root, "path")
            ?? context.Request.Query["directory"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(requestedDirectory))
        {
            return Results.BadRequest(new { error = "The session body must include a 'directory'." });
        }

        var title = ReadString(root, "title") ?? "Fake session";
        var id = $"ses_{Interlocked.Increment(ref _sessionCounter):D4}";
        var directory = Mode == FakeOpenCodeMode.WrongDirectory
            ? requestedDirectory.TrimEnd('/', '\\') + "-wrong-directory"
            : requestedDirectory;

        _sessions[id] = new SessionState(id, requestedDirectory, directory, title);

        return Results.Json(new
        {
            id,
            directory,
            title,
            version = "fake"
        });
    }

    private async Task<IResult> SetAgentAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        using var document = TryParse(body);
        var root = document?.RootElement;
        var agent = ReadString(root, "agent") ?? ReadString(root, "agentName");
        var model = ReadModel(root);

        session.SetAgent(agent, model);
        var snapshot = session.Snapshot();

        return Results.Json(new
        {
            id,
            agent = snapshot.Agent,
            model = snapshot.Model
        });
    }

    private async Task<IResult> PromptAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken);
        Record(context, body);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        using var document = TryParse(body);
        var text = ReadPromptText(document?.RootElement);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Results.BadRequest(new { error = "The prompt body must include 'text' or a text part." });
        }

        session.SetPrompt(text);

        if (Mode == FakeOpenCodeMode.Fail)
        {
            session.SetStatus("failed");
            return Results.Json(
                new { error = FailureMessage },
                statusCode: StatusCodes.Status500InternalServerError);
        }

        session.SetStatus("prompted");
        return Results.StatusCode(PromptStatusCode);
    }

    private IResult GetSession(HttpContext context, string id)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        var snapshot = session.Snapshot();

        // In success mode a status poll means the scripted agent has finished. Hang mode
        // keeps the session prompted so the polling fallback can reach its deadline.
        if (Mode == FakeOpenCodeMode.Succeed && snapshot.Status == "prompted")
        {
            session.SetStatus("completed");
            snapshot = session.Snapshot();
        }

        return Results.Json(new
        {
            id = snapshot.Id,
            title = snapshot.Title,
            directory = snapshot.Directory,
            status = snapshot.Status
        });
    }

    private async Task<IResult> WaitAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        Record(context, null);

        if (WaitEndpointUnavailable)
        {
            return Results.NotFound(new { error = "The experimental wait endpoint is unavailable." });
        }

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        if (WaitReturnsNoContent)
        {
            session.SetStatus("completed");
            return Results.NoContent();
        }

        switch (Mode)
        {
            case FakeOpenCodeMode.Fail:
                session.SetStatus("failed");
                return Results.Json(
                    new { error = FailureMessage },
                    statusCode: StatusCodes.Status500InternalServerError);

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
                session.SetStatus("waiting_for_permission");
                return Results.Json(new
                {
                    status = "waiting_for_permission",
                    completed = false,
                    sessionID = session.Id,
                    permission = new
                    {
                        id = $"per_{session.Id}",
                        sessionID = session.Id,
                        type = "bash",
                        title = "Run the verification script",
                        pattern = "verify.sh"
                    }
                });

            case FakeOpenCodeMode.SucceedWithEdit:
                var editFailure = await TryWriteEditAsync(session, cancellationToken).ConfigureAwait(false);
                if (editFailure is not null)
                {
                    return editFailure;
                }

                break;
        }

        session.SetStatus("completed");
        return Results.Json(new
        {
            status = "completed",
            completed = true,
            sessionID = session.Id,
            directory = session.Directory
        });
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
            return NotFound(id);
        }

        var snapshot = session.Snapshot();
        if (snapshot.Prompt is null)
        {
            return Results.Json(Array.Empty<object>());
        }

        return Results.Json(new object[]
        {
            new
            {
                info = new
                {
                    id = $"msg_{snapshot.Id}",
                    sessionID = snapshot.Id,
                    role = "assistant",
                    time = new { created = 0L }
                },
                parts = new object[]
                {
                    new { type = "text", text = AssistantReply }
                }
            }
        });
    }

    private IResult GetStats(HttpContext context)
    {
        Record(context, null);

        if (ReturnMalformedJson)
        {
            return Results.Text("{ \"sessions\": [", "application/json");
        }

        const decimal costPerSession = 0.01m;
        const long tokensPerSession = 1234;

        var sessions = Sessions;
        return Results.Json(new
        {
            sessionCount = sessions.Count,
            totalCost = costPerSession * sessions.Count,
            totalTokens = tokensPerSession * sessions.Count,
            sessions = sessions.Select(session => new
            {
                id = session.Id,
                directory = session.Directory,
                title = session.Title,
                status = session.Status,
                cost = costPerSession,
                tokens = tokensPerSession
            })
        });
    }

    private IResult Interrupt(HttpContext context, string id)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        session.Interrupt();
        return Results.NoContent();
    }

    private IResult GetDiff(HttpContext context, string id)
    {
        Record(context, null);

        if (!_sessions.TryGetValue(id, out var session))
        {
            return NotFound(id);
        }

        var snapshot = session.Snapshot();
        if (snapshot.EditedFile is null)
        {
            return Results.Json(Array.Empty<object>());
        }

        var content = session.EditedContent ?? string.Empty;
        var lines = SplitLines(content);

        return Results.Json(new object[]
        {
            new
            {
                file = snapshot.EditedFile,
                patch = BuildPatch(snapshot.EditedFile, lines),
                additions = lines.Length,
                deletions = 0
            }
        });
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
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.SetStatus("failed");
            return Results.Json(
                new { error = $"fake edit failed: {ex.Message}" },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private void Record(HttpContext context, string? body)
    {
        _requests.Enqueue(new FakeOpenCodeRequest(
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            body,
            DateTimeOffset.UtcNow));
    }

    private static IResult NotFound(string id) =>
        Results.NotFound(new { error = $"Session '{id}' was not found." });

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

    private static string? ReadDirectory(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue))
        {
            return null;
        }

        return propertyValue.ValueKind switch
        {
            JsonValueKind.String => propertyValue.GetString(),
            JsonValueKind.Object => ReadString(propertyValue, "directory"),
            _ => null
        };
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

    private static string? ReadModel(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty("model", out var model))
        {
            return null;
        }

        return model.ValueKind switch
        {
            JsonValueKind.String => model.GetString(),
            JsonValueKind.Object => CombineModel(model),
            _ => null
        };
    }

    private static string? CombineModel(JsonElement model)
    {
        var provider = ReadString(model, "providerID") ?? ReadString(model, "provider");
        var id = ReadString(model, "modelID") ?? ReadString(model, "model") ?? ReadString(model, "name");
        return (provider, id) switch
        {
            (not null, not null) => $"{provider}/{id}",
            (null, not null) => id,
            (not null, null) => provider,
            _ => null
        };
    }

    private static string? ReadPromptText(JsonElement? root)
    {
        var direct = ReadString(root, "text")
            ?? ReadString(root, "prompt")
            ?? ReadString(root, "message");

        if (direct is not null)
        {
            return direct;
        }

        if (root is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty("parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (ReadString(part, "text") is { } text)
                {
                    return text;
                }
            }
        }

        return null;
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

    private sealed class SessionState(string id, string requestedDirectory, string directory, string title)
    {
        private readonly object _gate = new();
        private string? _agent;
        private string? _model;
        private string? _prompt;
        private string _status = "created";
        private string? _editedFile;
        private string? _editedContent;

        public string Id { get; } = id;

        public string RequestedDirectory { get; } = requestedDirectory;

        public string Directory { get; } = directory;

        public string Title { get; } = title;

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

        public void SetAgent(string? agent, string? model)
        {
            lock (_gate)
            {
                _agent = agent;
                _model = model;
            }
        }

        public void SetPrompt(string prompt)
        {
            lock (_gate)
            {
                _prompt = prompt;
            }
        }

        public void SetStatus(string status)
        {
            lock (_gate)
            {
                _status = status;
            }
        }

        public void MarkEdited(string file, string content)
        {
            lock (_gate)
            {
                _editedFile = file;
                _editedContent = content;
            }
        }

        public void Interrupt() => SetStatus("interrupted");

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
                    _editedFile);
            }
        }
    }
}
