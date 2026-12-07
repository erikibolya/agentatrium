using System.Collections.Concurrent;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>The worker is unknown, revoked or has no fresh heartbeat.</summary>
public sealed class WorkerUnavailableException(string message) : Exception(message);

/// <summary>The worker did not finish the command in time.</summary>
public sealed class WorkerCommandTimeoutException(string message) : Exception(message);

/// <summary>The worker ran the command but reported a failure.</summary>
public sealed class WorkerCommandFailedException(string message) : Exception(message);

/// <summary>
/// The narrow bridge seam used by read models that need one worker round trip. The durable
/// implementation is <see cref="WorkerCommandService"/>; tests substitute it directly.
/// </summary>
public interface IWorkerCommandBridge
{
    Task<string> EnqueueAndWaitAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Durable reverse-RPC bridge to a worker. The server enqueues a command, the worker polls and
/// executes it locally, and the server waits for the persisted result. No inbound connection to
/// the worker is required.
/// </summary>
public sealed class WorkerCommandService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time) : IWorkerCommandBridge
{
    private static readonly TimeSpan CommandLease = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    // The board asks a worker for its live OpenCode state every few seconds for the whole run.
    // Completed reads are telemetry, not evidence, so keep only a short window: a few minutes of
    // history is enough to diagnose the last refresh without growing the queue without bound.
    private static readonly TimeSpan LiveCommandRetention = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LivePruneInterval = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastLivePrune = new();

    public async Task<string> EnqueueAndWaitAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(payload);

        var commandId = Guid.CreateVersion7();
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
            if (worker is null || worker.RevokedAt is not null)
            {
                throw new WorkerUnavailableException("The assigned worker does not exist or is revoked.");
            }

            if (worker.LastSeenAt is not { } seen ||
                time.GetUtcNow() - seen > TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds))
            {
                throw new WorkerUnavailableException(
                    $"The assigned worker '{worker.Name}' is offline.");
            }

            var now = time.GetUtcNow();
            if (kind == WorkerCommandKinds.OpenCodeLive)
            {
                // The live read is a recurring poll; prune its completed receipts before this one
                // is queued so a board left open all day cannot grow the command table forever.
                await PruneLiveCommandsAsync(db, workerId, now, cancellationToken);
            }

            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = commandId,
                WorkerId = workerId,
                Kind = kind,
                PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        var deadline = time.GetUtcNow() + timeout;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await using (var db = await factory.CreateDbContextAsync(cancellationToken))
                {
                    var command = await db.WorkerCommands
                        .AsNoTracking()
                        .SingleOrDefaultAsync(row => row.Id == commandId, cancellationToken);
                    if (command is null)
                    {
                        throw new WorkerCommandFailedException("The worker command disappeared.");
                    }

                    if (command.Status == WorkerCommandStatus.Completed)
                    {
                        return command.ResultJson ?? "null";
                    }

                    if (command.Status == WorkerCommandStatus.Failed)
                    {
                        throw new WorkerCommandFailedException(
                            command.Error ?? "The worker command failed without a message.");
                    }
                }

                if (time.GetUtcNow() >= deadline)
                {
                    await MarkFailedAsync(commandId, "The worker command timed out.", CancellationToken.None);
                    throw new WorkerCommandTimeoutException(
                        $"The worker did not finish '{kind}' in {timeout.TotalSeconds:0} seconds.");
                }

                await Task.Delay(PollInterval, time, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkFailedAsync(commandId, "The server stopped waiting for the worker command.", CancellationToken.None);
            throw;
        }
    }

    /// <summary>Claims the oldest pending command for a worker, or returns null.</summary>
    public async Task<WorkerCommandView?> NextAsync(
        Guid workerId,
        CancellationToken cancellationToken = default)
    {
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var now = time.GetUtcNow();

                // A dead worker's running command must not stay claimed forever. The worker's
                // heartbeat extends the lease while it is alive.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "WorkerCommands"
                    SET "Status" = {"Failed"},
                        "Error" = {"The worker command lease expired."},
                        "CompletedAt" = {now}
                    WHERE "WorkerId" = {workerId}
                      AND "Status" = {"Running"}
                      AND "LeaseUntil" < {now}
                    """,
                    ct);

                var command = await db.WorkerCommands
                    .FromSqlInterpolated(
                        $"""
                        SELECT * FROM "WorkerCommands"
                        WHERE "WorkerId" = {workerId}
                          AND "Status" = {"Pending"}
                        ORDER BY "CreatedAt"
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED
                        """)
                    .SingleOrDefaultAsync(ct);

                if (command is null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return null;
                }

                command.Status = WorkerCommandStatus.Running;
                command.StartedAt = now;
                command.LeaseUntil = now + CommandLease;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(CancellationToken.None);

                return new WorkerCommandView(
                    command.Id,
                    command.Kind,
                    command.PayloadJson,
                    command.CreatedAt,
                    command.LeaseUntil);
            },
            cancellationToken);
    }

    public async Task<bool> CompleteAsync(
        Guid workerId,
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var command = await db.WorkerCommands.SingleOrDefaultAsync(
            row => row.Id == commandId &&
                   row.WorkerId == workerId &&
                   row.Status == WorkerCommandStatus.Running,
            cancellationToken);
        if (command is null)
        {
            return false;
        }

        command.Status = result.Success
            ? WorkerCommandStatus.Completed
            : WorkerCommandStatus.Failed;
        command.ResultJson = result.Success ? result.ResultJson : null;
        command.Error = result.Success ? null : Cap(result.Error ?? "The worker command failed.");
        command.CompletedAt = time.GetUtcNow();
        command.LeaseUntil = null;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Extends running command leases; called from the worker heartbeat.</summary>
    public async Task ExtendLeasesAsync(
        Guid workerId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "WorkerCommands"
            SET "LeaseUntil" = {now + CommandLease}
            WHERE "WorkerId" = {workerId}
              AND "Status" = {"Running"}
            """,
            cancellationToken);
    }

    /// <summary>
    /// Deletes completed or failed <c>opencode.live</c> receipts older than the retention window
    /// for one worker. The prune is throttled per worker so a three-second board refresh does not
    /// run a delete on every read, and only the live poll kind is pruned: other commands are
    /// durable receipts for the run they belong to.
    /// </summary>
    private async Task PruneLiveCommandsAsync(
        AtriumDbContext db,
        Guid workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_lastLivePrune.TryGetValue(workerId, out var lastPrune) &&
            now - lastPrune < LivePruneInterval)
        {
            return;
        }

        var cutoff = now - LiveCommandRetention;
        await db.WorkerCommands
            .Where(command => command.WorkerId == workerId
                && command.Kind == WorkerCommandKinds.OpenCodeLive
                && (command.Status == WorkerCommandStatus.Completed ||
                    command.Status == WorkerCommandStatus.Failed)
                && command.CreatedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        _lastLivePrune[workerId] = now;
    }

    private async Task MarkFailedAsync(
        Guid commandId,
        string error,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var command = await db.WorkerCommands.SingleOrDefaultAsync(
                row => row.Id == commandId &&
                       (row.Status == WorkerCommandStatus.Pending ||
                        row.Status == WorkerCommandStatus.Running),
                cancellationToken);
            if (command is null)
            {
                return;
            }

            command.Status = WorkerCommandStatus.Failed;
            command.Error = Cap(error);
            command.CompletedAt = time.GetUtcNow();
            command.LeaseUntil = null;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception)
        {
            // The server waiter is already failing; a cleanup write must not mask it.
        }
    }

    private static string Cap(string value) =>
        value.Length <= 4000 ? value : value[..4000] + "…";
}
