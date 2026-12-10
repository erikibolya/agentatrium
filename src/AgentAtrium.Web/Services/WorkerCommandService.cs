using System.Collections.Concurrent;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>The worker is unknown, revoked or has no fresh heartbeat.</summary>
public class WorkerUnavailableException(string message) : Exception(message);

/// <summary>
/// A bridge command was refused because a <c>worker.update</c> is pending or running. The update
/// will restart the worker, so accepting new work would let the restart kill a session that passed
/// the idle check a moment earlier.
/// </summary>
public sealed class WorkerUpdateInProgressException(string message) : WorkerUnavailableException(message);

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
    TimeProvider time,
    PlatformMaintenanceAuditStore audits) : IWorkerCommandBridge
{
    private static readonly TimeSpan CommandLease = WorkerCommandTimeouts.CommandLease;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    // The board asks a worker for its live OpenCode state every few seconds for the whole run.
    // Completed reads are telemetry, not evidence, so keep only a short window: a few minutes of
    // history is enough to diagnose the last refresh without growing the queue without bound.
    private static readonly TimeSpan LiveCommandRetention = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LivePruneInterval = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastLivePrune = new();

    // The audit sink is the singleton registered in DependencyInjection. It catches a concurrent
    // duplicate idempotency key, so a second app instance recording the same stale command is a
    // no-op instead of aborting the maintenance tick.

    public async Task<string> EnqueueAndWaitAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var commandId = await EnqueueAsync(workerId, kind, payload, cancellationToken);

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

    /// <summary>
    /// Queues one command and returns immediately. The self-update uses this because a publish can
    /// take minutes; the board must not hold the HTTP request open for the whole rebuild.
    /// </summary>
    public async Task<Guid> EnqueueAsync(
        Guid workerId,
        string kind,
        object payload,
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

            // The update restarts the worker. Once it is queued, every other bridge command is
            // refused until it finishes: the idle check at request time would otherwise be undone
            // by a reviewer or chat session enqueued during the publish.
            if (kind != WorkerCommandKinds.WorkerUpdate)
            {
                var updating = await db.WorkerCommands
                    .AsNoTracking()
                    .AnyAsync(
                        command => command.WorkerId == workerId &&
                            command.Kind == WorkerCommandKinds.WorkerUpdate &&
                            (command.Status == WorkerCommandStatus.Pending ||
                             command.Status == WorkerCommandStatus.Running),
                        cancellationToken);
                if (updating)
                {
                    throw new WorkerUpdateInProgressException(
                        $"Worker '{worker.Name}' is updating itself; '{kind}' waits for the update to finish.");
                }
            }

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

        return commandId;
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

    /// <summary>
    /// Fails every pending command whose worker has been silent past the online window and every
    /// running command whose lease has expired. The typed failure reason and the later audit row are
    /// the recovery evidence; a repeated pass finds nothing and writes nothing.
    /// </summary>
    public async Task<IReadOnlyList<StaleWorkerCommand>> FailStaleCommandsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var offlineCutoff = now - WorkerCommandTimeouts.WorkerOfflineAfter;

        var candidates = await db.WorkerCommands
            .Include(command => command.Worker)
            .Where(command =>
                (command.Status == WorkerCommandStatus.Pending ||
                 command.Status == WorkerCommandStatus.Running) &&
                ((command.Status == WorkerCommandStatus.Running &&
                  command.LeaseUntil != null &&
                  command.LeaseUntil < now) ||
                 command.Worker.LastSeenAt == null ||
                 command.Worker.LastSeenAt < offlineCutoff))
            .OrderBy(command => command.CreatedAt)
            .ToListAsync(cancellationToken);

        var failed = new List<StaleWorkerCommand>(candidates.Count);
        foreach (var command in candidates)
        {
            var leaseExpired = command.Status == WorkerCommandStatus.Running &&
                command.LeaseUntil is { } lease &&
                lease < now;
            var heartbeatStale = command.Worker.LastSeenAt is null ||
                command.Worker.LastSeenAt < offlineCutoff;

            WorkerCommandFailureReason reason;
            if (leaseExpired)
            {
                reason = WorkerCommandFailureReason.CommandLeaseExpired;
            }
            else if (heartbeatStale)
            {
                reason = WorkerCommandFailureReason.WorkerOffline;
            }
            else
            {
                continue;
            }

            command.Status = WorkerCommandStatus.Failed;
            command.FailureReason = reason;
            command.Error = Cap(reason == WorkerCommandFailureReason.CommandLeaseExpired
                ? $"The worker command lease expired at {command.LeaseUntil?.ToString("O") ?? "an unknown time"}."
                : $"The worker command was abandoned: worker '{command.Worker.Name}' has not sent a heartbeat since {command.Worker.LastSeenAt?.ToString("O") ?? "never"} (deadline {offlineCutoff:O}).");
            command.CompletedAt = now;
            command.LeaseUntil = null;

            // Record the recovery evidence through the idempotent audit store before changing the
            // command row. A concurrent instance that already recorded this key is a no-op instead
            // of a unique violation that would abort the whole tick. If the process dies between
            // the audit and the command save, the next tick re-reads the still-pending command,
            // the audit key is already present and the command state is applied.
            await audits.RecordAsync(
                new PlatformMaintenanceAction
                {
                    Kind = PlatformMaintenanceActionKinds.StaleWorkerCommandFailed,
                    WorkerId = command.WorkerId,
                    WorkerCommandId = command.Id,
                    Reason = reason.ToString(),
                    Detail = $"Command '{command.Kind}' could not finish because its worker was offline or its lease expired.",
                    IdempotencyKey = $"worker-command.stale:{command.Id}",
                    CreatedAt = now
                },
                cancellationToken);

            failed.Add(new StaleWorkerCommand(
                command.Id,
                command.WorkerId,
                command.Kind,
                reason,
                now));
        }

        if (failed.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return failed;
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
        command.FailureReason = null;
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
