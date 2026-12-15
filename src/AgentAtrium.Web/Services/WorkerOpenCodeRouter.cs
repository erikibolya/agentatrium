using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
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
public sealed class WorkerOpenCodeRouter : IOpenCodeRunApi, IRecoveredRunSessionInterrupter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Lease recovery must not hold the task locks longer than this while it tries to stop an
    /// orphaned session on a worker that may be offline or whose lane may be full.
    /// </summary>
    private static readonly TimeSpan RecoveryInterruptTimeout = TimeSpan.FromSeconds(5);

    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly WorkerCommandService _commands;
    private readonly IOpenCodeRunApi _local;
    private readonly IWorkerPathMapper _workerPaths;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _serverTimeout;
    private readonly ConcurrentDictionary<string, SessionRoute> _sessions =
        new(StringComparer.Ordinal);

    public WorkerOpenCodeRouter(
        IDbContextFactory<AtriumDbContext> factory,
        WorkerCommandService commands,
        IHttpClientFactory httpClientFactory,
        ILogger<OpenCodeRunApi> localLogger,
        IOptions<SupervisorOptions>? options = null,
        IWorkerPathMapper? workerPaths = null)
    {
        _factory = factory;
        _commands = commands;
        _workerPaths = workerPaths ?? new WorkerPathMapper(factory);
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
        var workerId = await FindWorkerForDirectoryAsync(directory, sessionKind, cancellationToken);
        if (workerId is null)
        {
            var local = await _local.CreateSessionAsync(
                directory,
                title,
                sessionKind,
                cancellationToken);
            _sessions[local.Id] = new SessionRoute(null, sessionKind);
            await RecordOwnerAsync(local.Id, null, sessionKind, cancellationToken);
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
                chat = sessionKind == OpenCodeSessionKind.Chat,
                roleAssistant = sessionKind == OpenCodeSessionKind.RoleAssistant
            },
            _serverTimeout,
            cancellationToken);
        _sessions[result.Id] = new SessionRoute(workerId.Value, sessionKind);
        await RecordOwnerAsync(result.Id, workerId, sessionKind, cancellationToken);

        return await ResolveWorkerSessionAsync(
            workerId.Value,
            directory,
            result,
            cancellationToken);
    }

    /// <summary>
    /// Turns the worker's reported session directory into the directory the server records. The
    /// worker reports its own local path, so the router compares it with the mapped requested
    /// checkout and reverse-maps it before returning it. A session created in a different directory
    /// therefore reaches the run/review guard as a different server path and is rejected instead of
    /// comparing the request with itself.
    /// </summary>
    private async Task<OpenCodeCreatedSession> ResolveWorkerSessionAsync(
        Guid workerId,
        string requestedDirectory,
        OpenCodeCreatedSession result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.Directory))
        {
            // Legacy worker contract: an older worker does not report the actual session directory.
            // There is no evidence to compare, so the requested server path remains the record. The
            // run/review guard is unchanged and still applies to it.
            return new OpenCodeCreatedSession(result.Id, requestedDirectory, result.Title);
        }

        if (await _workerPaths.IsSameWorkerDirectoryAsync(
                workerId,
                requestedDirectory,
                result.Directory,
                cancellationToken))
        {
            return new OpenCodeCreatedSession(result.Id, requestedDirectory, result.Title);
        }

        // The worker created the session outside the mapped requested checkout. Return its actual
        // directory in server terms so the guard fails closed and the event log names the real path.
        var actualDirectory = await _workerPaths.UnmapAsync(
            workerId,
            result.Directory,
            cancellationToken);
        return new OpenCodeCreatedSession(result.Id, actualDirectory, result.Title);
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

        var route = await ResolveSessionAsync(sessionId, cancellationToken);
        if (route.WorkerId is null)
        {
            await _local.WaitAsync(sessionId, deadline, cancellationToken);
            return;
        }

        try
        {
            await SendRawAsync(
                route.WorkerId.Value,
                WorkerCommandKinds.OpenCodeWait,
                MarkSessionLane(route.Kind, new { sessionId, deadline }),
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

    /// <summary>
    /// Stops the session of a run whose lease expired. The run's persisted worker is used directly
    /// instead of the owner lookup: recovery already holds the run row and must name the machine it
    /// is invalidating. A null worker is the server-local OpenCode. The call is bounded and returns
    /// a result instead of throwing, so the recovery transaction can record the outcome.
    /// </summary>
    public async Task<RecoveredRunInterruptResult> InterruptAsync(
        RecoveredRunSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RecoveryInterruptTimeout);

        try
        {
            if (session.WorkerId is { } workerId)
            {
                await SendRawAsync(
                    workerId,
                    WorkerCommandKinds.OpenCodeInterrupt,
                    new
                    {
                        sessionId = session.SessionId,
                        timeoutMilliseconds = CommandTimeoutMilliseconds
                    },
                    _serverTimeout,
                    timeout.Token);
            }
            else
            {
                await _local.InterruptAsync(session.SessionId, timeout.Token);
            }

            return RecoveredRunInterruptResult.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // An offline worker, a full lane, a timeout or an already-gone session is a recoverable
            // failure: the caller records it and marks the checkout unsafe.
            return RecoveredRunInterruptResult.Failed($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task SendVoidAsync(
        string sessionId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var route = await ResolveSessionAsync(sessionId, cancellationToken);
        if (route.WorkerId is null)
        {
            await InvokeLocalAsync(sessionId, kind, payload, cancellationToken);
            return;
        }

        try
        {
            await SendRawAsync(
                route.WorkerId.Value,
                kind,
                MarkSessionLane(route.Kind, payload),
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
        var route = await ResolveSessionAsync(sessionId, cancellationToken);
        if (route.WorkerId is not { } workerId)
        {
            return await InvokeLocalAsync<T>(sessionId, kind, payload, cancellationToken);
        }

        return await SendAsync<T>(
            workerId,
            kind,
            MarkSessionLane(route.Kind, payload),
            timeout,
            cancellationToken);
    }

    /// <summary>
    /// Marks every command of a reviewer or remediation-chat session so the worker keeps it on the
    /// matching lane. The kind is read from the durable session owner (or the create call), so a
    /// restarted router keeps a review or chat session on its reserved lane.
    /// </summary>
    private static object MarkSessionLane(OpenCodeSessionKind kind, object payload)
    {
        if (kind == OpenCodeSessionKind.Run)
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
        else if (kind == OpenCodeSessionKind.RoleAssistant)
        {
            node["roleAssistant"] = true;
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

    /// <summary>
    /// Resolves the durable owner of a session. The persisted owner decides first because a chat
    /// or review session has no Run row of its own; the Run fallback remains for run sessions that
    /// were created before ownership was recorded, and such a session is adopted into the table.
    /// A session with no owner and no run stays local: nothing may invent a worker.
    /// </summary>
    private async Task<SessionRoute> ResolveSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(sessionId, out var cached))
        {
            return cached;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var owner = await db.OpenCodeSessionOwners
            .AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .Select(row => new { row.WorkerId, row.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is not null)
        {
            var known = new SessionRoute(owner.WorkerId, owner.Kind);
            _sessions[sessionId] = known;
            return known;
        }

        var workerId = await db.Runs
            .AsNoTracking()
            .Where(run => run.OpenCodeSessionId == sessionId && run.WorkerId != null)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .Select(run => run.WorkerId)
            .FirstOrDefaultAsync(cancellationToken);
        if (workerId is { } adopted)
        {
            await UpsertOwnerAsync(
                db,
                sessionId,
                adopted,
                OpenCodeSessionKind.Run,
                DateTimeOffset.UtcNow,
                cancellationToken);
            var route = new SessionRoute(adopted, OpenCodeSessionKind.Run);
            _sessions[sessionId] = route;
            return route;
        }

        return new SessionRoute(null, OpenCodeSessionKind.Run);
    }

    private async Task<Guid?> FindWorkerForDirectoryAsync(
        string directory,
        OpenCodeSessionKind sessionKind,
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
        if (latest is not null)
        {
            // A run at this checkout is the strongest evidence: a local run (null WorkerId) must
            // not fall through to the project default and hop to a worker.
            return latest.WorkerId;
        }

        // A chat with no run is created in the project checkout. The project's default worker is
        // the only durable evidence that this checkout is worker-local.
        if (sessionKind != OpenCodeSessionKind.Chat)
        {
            return null;
        }

        return await db.Projects
            .AsNoTracking()
            .Where(project => project.RepoPath == directory && project.DefaultWorkerId != null)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => project.DefaultWorkerId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Records the durable owner of a session; a repeated write is an idempotent update.</summary>
    private async Task RecordOwnerAsync(
        string sessionId,
        Guid? workerId,
        OpenCodeSessionKind kind,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await UpsertOwnerAsync(db, sessionId, workerId, kind, DateTimeOffset.UtcNow, cancellationToken);
    }

    private static async Task UpsertOwnerAsync(
        AtriumDbContext db,
        string sessionId,
        Guid? workerId,
        OpenCodeSessionKind kind,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "OpenCodeSessionOwners" ("Id", "SessionId", "WorkerId", "Kind", "CreatedAt", "UpdatedAt")
            VALUES ({Guid.CreateVersion7()}, {sessionId}, {workerId}, {kind.ToString()}, {now}, {now})
            ON CONFLICT ("SessionId") DO UPDATE
            SET "WorkerId" = EXCLUDED."WorkerId",
                "Kind" = EXCLUDED."Kind",
                "UpdatedAt" = EXCLUDED."UpdatedAt"
            """,
            cancellationToken);

    private sealed record SessionRoute(Guid? WorkerId, OpenCodeSessionKind Kind);

    private sealed record SetAgentPayload(string SessionId, string Agent, OpenCodeModelRef? Model);
    private sealed record PromptPayload(string SessionId, string Text);
    private sealed record WaitPayload(string SessionId, DateTimeOffset Deadline);
}
