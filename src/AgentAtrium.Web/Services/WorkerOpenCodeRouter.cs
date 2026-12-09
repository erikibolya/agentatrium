using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Routes OpenCode calls to the worker assigned to a run, or to the server-local OpenCode when the
/// run has no worker. The worker executes the same OpenCode HTTP calls against its local server;
/// the server keeps all run, review and git authority.
/// </summary>
public sealed class WorkerOpenCodeRouter : IOpenCodeRunApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly WorkerCommandService _commands;
    private readonly IOpenCodeRunApi _local;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _serverTimeout;
    private readonly ConcurrentDictionary<string, Guid> _sessionWorkers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OpenCodeSessionKind> _sessionKinds =
        new(StringComparer.Ordinal);

    public WorkerOpenCodeRouter(
        IDbContextFactory<AtriumDbContext> factory,
        WorkerCommandService commands,
        IHttpClientFactory httpClientFactory,
        ILogger<OpenCodeRunApi> localLogger,
        IOptions<SupervisorOptions>? options = null)
    {
        _factory = factory;
        _commands = commands;
        var configuredSeconds = options?.Value.OpenCodeCommandTimeoutSeconds
            ?? new SupervisorOptions().OpenCodeCommandTimeoutSeconds;
        _commandTimeout = TimeSpan.FromSeconds(Math.Max(1, configuredSeconds));
        _serverTimeout = _commandTimeout + WorkerCommandTimeouts.OpenCodeCommandGrace;
        _local = new OpenCodeRunApi(
            httpClientFactory.CreateClient(AgentAtrium.Infrastructure.DependencyInjection.RunApiHttpClientName),
            localLogger);
    }

    private int CommandTimeoutMilliseconds =>
        (int)Math.Clamp(_commandTimeout.TotalMilliseconds, 1, int.MaxValue);

    public async Task<OpenCodeCreatedSession> CreateSessionAsync(
        string directory,
        string title,
        OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
        CancellationToken cancellationToken = default)
    {
        var workerId = await FindWorkerForDirectoryAsync(directory, cancellationToken);
        if (workerId is null)
        {
            var local = await _local.CreateSessionAsync(
                directory,
                title,
                sessionKind,
                cancellationToken);
            _sessionKinds[local.Id] = sessionKind;
            return local;
        }

        var result = await SendAsync<OpenCodeCreatedSession>(
            workerId.Value,
            WorkerCommandKinds.OpenCodeCreateSession,
            new
            {
                directory,
                title,
                timeoutMilliseconds = CommandTimeoutMilliseconds,
                reviewer = sessionKind == OpenCodeSessionKind.Review,
                chat = sessionKind == OpenCodeSessionKind.Chat
            },
            _serverTimeout,
            cancellationToken);
        _sessionWorkers[result.Id] = workerId.Value;
        _sessionKinds[result.Id] = sessionKind;

        // The caller asserts that the returned directory is its server worktree. The worker
        // created the session in its mapped local directory; the server path remains the record.
        return new OpenCodeCreatedSession(result.Id, directory, result.Title);
    }

    public Task SetAgentAsync(
        string sessionId,
        string agent,
        OpenCodeModelRef? model,
        CancellationToken cancellationToken = default) =>
        SendVoidAsync(
            sessionId,
            WorkerCommandKinds.OpenCodeSetAgent,
            new { sessionId, agent, model, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    public Task PromptAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default) =>
        SendVoidAsync(
            sessionId,
            WorkerCommandKinds.OpenCodePrompt,
            new { sessionId, text, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    public async Task WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default)
    {
        var timeout = WorkerCommandTimeouts.OpenCodeWait(deadline, DateTimeOffset.UtcNow);

        var workerId = await ResolveWorkerAsync(sessionId, cancellationToken);
        if (workerId is null)
        {
            await _local.WaitAsync(sessionId, deadline, cancellationToken);
            return;
        }

        try
        {
            await SendRawAsync(
                workerId.Value,
                WorkerCommandKinds.OpenCodeWait,
                MarkSessionLane(sessionId, new { sessionId, deadline }),
                timeout,
                cancellationToken);
        }
        catch (WorkerCommandTimeoutException)
        {
            throw new OpenCodeTimeoutException(
                "The worker's OpenCode reviewer did not become idle before the deadline.",
                deadline);
        }
    }

    public Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        SendAsync<OpenCodeMessages>(
            sessionId,
            WorkerCommandKinds.OpenCodeMessages,
            new { sessionId, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    public Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        SendAsync<OpenCodeStats>(
            sessionId,
            WorkerCommandKinds.OpenCodeStats,
            new { sessionId, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    public Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        SendAsync<OpenCodeDiff>(
            sessionId,
            WorkerCommandKinds.OpenCodeDiff,
            new { sessionId, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    public Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        SendVoidAsync(
            sessionId,
            WorkerCommandKinds.OpenCodeInterrupt,
            new { sessionId, timeoutMilliseconds = CommandTimeoutMilliseconds },
            _serverTimeout,
            cancellationToken);

    private async Task SendVoidAsync(
        string sessionId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workerId = await ResolveWorkerAsync(sessionId, cancellationToken);
        if (workerId is null)
        {
            await InvokeLocalAsync(sessionId, kind, payload, cancellationToken);
            return;
        }

        try
        {
            await SendRawAsync(
                workerId.Value,
                kind,
                MarkSessionLane(sessionId, payload),
                timeout,
                cancellationToken);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            throw new OpenCodeUnavailableException(ex.Message);
        }
    }

    private async Task<T> SendAsync<T>(
        string sessionId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workerId = await ResolveWorkerAsync(sessionId, cancellationToken);
        if (workerId is not { } id)
        {
            return await InvokeLocalAsync<T>(sessionId, kind, payload, cancellationToken);
        }

        return await SendAsync<T>(
            id,
            kind,
            MarkSessionLane(sessionId, payload),
            timeout,
            cancellationToken);
    }

    /// <summary>
    /// Marks every command of a reviewer or remediation-chat session so the worker keeps it on the
    /// matching lane. The create-session call already carries the flag; later calls learn the kind
    /// from the session id the worker returned.
    /// </summary>
    private object MarkSessionLane(string sessionId, object payload)
    {
        if (!_sessionKinds.TryGetValue(sessionId, out var kind) ||
            kind == OpenCodeSessionKind.Run)
        {
            return payload;
        }

        var node = JsonSerializer.SerializeToNode(payload, JsonOptions) as JsonObject
            ?? new JsonObject();
        if (kind == OpenCodeSessionKind.Review)
        {
            node["reviewer"] = true;
        }
        else if (kind == OpenCodeSessionKind.Chat)
        {
            node["chat"] = true;
        }

        return node;
    }

    private async Task<T> SendAsync<T>(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await SendRawAsync(workerId, kind, payload, timeout, cancellationToken);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            throw new OpenCodeUnavailableException(ex.Message);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions)
                ?? throw new OpenCodeUnavailableException(
                    $"The worker returned an empty result for '{kind}'.");
        }
        catch (JsonException ex)
        {
            throw new OpenCodeUnavailableException(
                $"The worker returned malformed JSON for '{kind}': {ex.Message}",
                innerException: ex);
        }
    }

    private async Task<string> SendRawAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _commands.EnqueueAndWaitAsync(
                workerId,
                kind,
                payload,
                timeout,
                cancellationToken);
        }
        catch (WorkerUnavailableException ex)
        {
            throw new OpenCodeUnavailableException(ex.Message);
        }
        catch (WorkerCommandFailedException ex)
        {
            throw new OpenCodeUnavailableException(ex.Message);
        }
    }

    private async Task InvokeLocalAsync(
        string sessionId,
        string kind,
        object payload,
        CancellationToken cancellationToken)
    {
        _ = kind;
        _ = payload;
        switch (kind)
        {
            case WorkerCommandKinds.OpenCodeSetAgent:
            {
                var request = JsonSerializer.Deserialize<SetAgentPayload>(JsonSerializer.Serialize(payload), JsonOptions)!;
                await _local.SetAgentAsync(sessionId, request.Agent, request.Model, cancellationToken);
                return;
            }
            case WorkerCommandKinds.OpenCodePrompt:
            {
                var request = JsonSerializer.Deserialize<PromptPayload>(JsonSerializer.Serialize(payload), JsonOptions)!;
                await _local.PromptAsync(sessionId, request.Text, cancellationToken);
                return;
            }
            case WorkerCommandKinds.OpenCodeWait:
            {
                var request = JsonSerializer.Deserialize<WaitPayload>(JsonSerializer.Serialize(payload), JsonOptions)!;
                await _local.WaitAsync(sessionId, request.Deadline, cancellationToken);
                return;
            }
            case WorkerCommandKinds.OpenCodeInterrupt:
                await _local.InterruptAsync(sessionId, cancellationToken);
                return;
            default:
                throw new OpenCodeUnavailableException($"No local OpenCode command mapping for '{kind}'.");
        }
    }

    private async Task<T> InvokeLocalAsync<T>(
        string sessionId,
        string kind,
        object payload,
        CancellationToken cancellationToken)
    {
        _ = payload;
        return kind switch
        {
            WorkerCommandKinds.OpenCodeMessages => (T)(object)await _local.GetMessagesAsync(sessionId, cancellationToken),
            WorkerCommandKinds.OpenCodeStats => (T)(object)await _local.GetStatsAsync(sessionId, cancellationToken),
            WorkerCommandKinds.OpenCodeDiff => (T)(object)await _local.GetDiffAsync(sessionId, cancellationToken),
            _ => throw new OpenCodeUnavailableException($"No local OpenCode command mapping for '{kind}'.")
        };
    }

    private async Task<Guid?> ResolveWorkerAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_sessionWorkers.TryGetValue(sessionId, out var cached))
        {
            return cached;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var workerId = await db.Runs
            .AsNoTracking()
            .Where(run => run.OpenCodeSessionId == sessionId && run.WorkerId != null)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .Select(run => run.WorkerId)
            .FirstOrDefaultAsync(cancellationToken);
        if (workerId is { } id)
        {
            _sessionWorkers[sessionId] = id;
        }

        return workerId;
    }

    private async Task<Guid?> FindWorkerForDirectoryAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var latest = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorktreePath == directory)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .Select(run => new { run.WorkerId })
            .FirstOrDefaultAsync(cancellationToken);
        return latest?.WorkerId;
    }

    private sealed record SetAgentPayload(string SessionId, string Agent, OpenCodeModelRef? Model);
    private sealed record PromptPayload(string SessionId, string Text);
    private sealed record WaitPayload(string SessionId, DateTimeOffset Deadline);
}
