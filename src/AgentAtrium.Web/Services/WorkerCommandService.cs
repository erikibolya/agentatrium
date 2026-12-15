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
public class WorkerCommandFailedException(string message) : Exception(message);

/// <summary>
/// The worker already has the maximum number of unclaimed commands of this kind. The command was
/// not queued, so its caller fails fast instead of adding a row that would only wait for the
/// worker's lane to drain (or expire). Existing Pending commands have earlier deadlines, so the
/// new request is the one shed at the cap.
/// </summary>
public sealed class WorkerCommandBackpressureException(string message)
    : WorkerCommandFailedException(message);

/// <summary>What one heartbeat changed on the worker's running command rows.</summary>
public sealed record WorkerCommandLeaseResult(int Extended, int Failed);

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

    // A worker cannot own more commands than its lanes can execute and queue; the bound only
    // protects the heartbeat statements from a malformed or hostile list.
    private const int MaxActiveCommandIds = 1024;

    /// <summary>
    /// The maximum unclaimed commands of one kind a single worker may hold in one lane family. The
    /// cap bounds the Pending rows a worker that is not polling (or whose lane is full) can
    /// accumulate. Counting the lane separately keeps the reserved review/chat lanes independent of
    /// a saturated run lane. At the cap the new command is shed with
    /// <see cref="WorkerCommandBackpressureException"/>; the existing rows have earlier deadlines,
    /// so keeping them and rejecting the newest is the deadline-first choice.
    /// </summary>
    public const int MaxPendingCommandsPerKind = 16;

    /// <summary>
    /// The live read is a recurring poll, not durable work: a few unclaimed reads are enough for
    /// the board's refresh. At the cap the oldest Pending live read is superseded in place of the
    /// new one, because a newer snapshot is the only one the board can use.
    /// </summary>
    public const int MaxPendingLiveCommands = 4;

    // The claim query reads one bounded page of candidate ids. The lane filter is applied to that
    // page; the live/short-deadline rows sort first, so a full long-running lane cannot hide the
    // commands that are about to expire.
    private const int MaxClaimCandidates = 512;

    private const string ExpiredCommandError =
        "The worker command expired before a worker claimed it; the waiter that enqueued it is gone.";

    private const string LeaseExpiredCommandError =
        "The worker command lease expired before the worker posted a result; the claiming worker no longer owns it.";

    private const string SupersededLiveCommandError =
        "A newer live read was enqueued before this pending read was claimed; the older poll was superseded.";

    // The board asks a worker for its live OpenCode state every few seconds for the whole run.
    // Completed reads are telemetry, not evidence, so keep only a short window: a few minutes of
    // history is enough to diagnose the last refresh without growing the queue without bound.
    private static readonly TimeSpan LiveCommandRetention = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LivePruneInterval = TimeSpan.FromMinutes(1);

    // The evidence bytes are persisted by ReviewEvidenceStore. Keeping the full base64 snapshot in
    // the command row as well would retain a second copy of up to 25 MiB per capture forever, so
    // the completed row is reduced to this short summary as soon as the waiting caller has read
    // the transport payload. The result JSON is already in memory at that point; the durable copy
    // is the evidence store.
    private const string CompactedEvidenceNote =
        "Evidence bytes were persisted in the server evidence store; this receipt keeps only a summary.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastLivePrune = new();

    // Serializes the cap decision and insert for one (worker, kind, lane) inside this app instance.
    // The DB remains the authority for claims; this gate only keeps two concurrent enqueues from
    // both observing a free slot. A second app instance can add at most its own in-flight batch, so
    // the total Pending set stays bounded.
    private readonly ConcurrentDictionary<(Guid WorkerId, string Kind, WorkerCommandLane Lane), SemaphoreSlim>
        _pendingGates = new();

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
        var (commandId, deadline) = await QueueAsync(
            workerId,
            kind,
            payload,
            timeout,
            cancellationToken);

        // The persisted deadline is the one the waiter enforces. A crash or a cancelled waiter can
        // therefore leave a Pending row that a worker must never execute later.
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
                        var resultJson = command.ResultJson ?? "null";
                        if (IsEvidenceCaptureKind(kind) && command.ResultJson is not null)
                        {
                            // The caller now owns the transport payload. Keep only a small
                            // reference so the database does not retain a second copy of the
                            // screenshots that ReviewEvidenceStore already persisted.
                            await CompactEvidenceResultAsync(db, commandId, command.ResultJson);
                        }

                        return resultJson;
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
        var (commandId, _) = await QueueAsync(
            workerId,
            kind,
            payload,
            timeout: null,
            cancellationToken);

        return commandId;
    }

    /// <summary>
    /// Runs <paramref name="body"/> in a transaction that holds a transaction-scoped advisory lock
    /// keyed by the worker. Every bridge enqueue for that worker takes the same lock, so a
    /// read-then-insert of the caller cannot interleave with another command: either the other
    /// command commits first and the caller sees it, or the caller commits first and the other
    /// enqueue sees its row. Different workers never block each other. The platform-triggered update
    /// uses this so its idle check and the <c>worker.update</c> insert are one critical section.
    /// </summary>
    public async Task<TResult> GuardedAsync<TResult>(
        Guid workerId,
        Func<AtriumDbContext, DateTimeOffset, CancellationToken, Task<TResult>> body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        await using var strategySource = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategySource.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    SELECT pg_advisory_xact_lock(
                        hashtextextended('atrium.worker-command:' || {workerId.ToString("D")}, 0))
                    """,
                    ct);

                var result = await body(db, time.GetUtcNow(), ct);
                await transaction.CommitAsync(CancellationToken.None);
                return result;
            },
            cancellationToken);
    }

    /// <summary>
    /// Persists one Pending <c>worker.update</c> command inside the caller's
    /// <see cref="GuardedAsync"/> body. The caller has already run the idle checks against the same
    /// context, so the checks and this insert are one serialized critical section. The command is
    /// not awaited: the detached applier may take minutes to publish, stop and restart the worker.
    /// </summary>
    public static Guid EnqueueUpdate(
        AtriumDbContext db,
        Guid workerId,
        string? expectedCommit,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(db);

        var commandId = Guid.CreateVersion7();
        db.WorkerCommands.Add(new WorkerCommand
        {
            Id = commandId,
            WorkerId = workerId,
            Kind = WorkerCommandKinds.WorkerUpdate,
            PayloadJson = JsonSerializer.Serialize(
                new WorkerUpdatePayload(ExpectedCommit: expectedCommit),
                JsonOptions),
            Status = WorkerCommandStatus.Pending,
            CreatedAt = now,
            ExpiresAt = now + WorkerCommandTimeouts.ForCommand(
                WorkerCommandKinds.WorkerUpdate,
                "{}")
        });
        return commandId;
    }

    /// <summary>
    /// Persists one Pending command and returns its id and absolute deadline. Both enqueue paths
    /// share this so the lane cap, the offline check and the update-in-progress guard can never be
    /// skipped by one of them.
    /// </summary>
    private async Task<(Guid CommandId, DateTimeOffset ExpiresAt)> QueueAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(payload);

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        var lane = WorkerCommandLanes.Resolve(kind, payloadJson);
        var gate = PendingGate(workerId, kind, lane);
        await gate.WaitAsync(cancellationToken);
        try
        {
            // The pending cap is per (worker, kind, lane) and the update guard is per worker. Both
            // decisions and the insert run under the worker's advisory lock, so a command enqueued
            // while the platform requests an update can never slip between the two checks.
            return await GuardedAsync(
                workerId,
                (db, now, ct) => QueueWithinGuardAsync(
                    db,
                    workerId,
                    kind,
                    payloadJson,
                    timeout,
                    now,
                    ct),
                cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(Guid CommandId, DateTimeOffset ExpiresAt)> QueueWithinGuardAsync(
        AtriumDbContext db,
        Guid workerId,
        string kind,
        string payloadJson,
        TimeSpan? timeout,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var commandId = Guid.CreateVersion7();
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null || worker.RevokedAt is not null)
        {
            throw new WorkerUnavailableException("The assigned worker does not exist or is revoked.");
        }

        if (worker.LastSeenAt is not { } seen ||
            now - seen > WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds))
        {
            throw new WorkerUnavailableException(
                $"The assigned worker '{worker.Name}' is offline.");
        }

        var expiresAt = now + (timeout ?? WorkerCommandTimeouts.ForCommand(kind, payloadJson));

        // The update restarts the worker. Once it is queued, every other bridge command is
        // refused until it finishes and the worker heartbeats again: the idle check at request
        // time would otherwise be undone by a reviewer or chat session enqueued during the
        // publish, and the restart would kill a session that passed the check a moment earlier.
        if (kind != WorkerCommandKinds.WorkerUpdate &&
            await IsWorkerUpdatingAsync(db, worker, now, cancellationToken))
        {
            throw new WorkerUpdateInProgressException(
                $"Worker '{worker.Name}' is updating itself; '{kind}' waits for the update to finish.");
        }

        if (kind == WorkerCommandKinds.OpenCodeLive)
        {
            // The live read is a recurring poll; prune its completed receipts before this one
            // is queued so a board left open all day cannot grow the command table forever.
            await PruneLiveCommandsAsync(db, workerId, now, cancellationToken);
        }

        var lane = WorkerCommandLanes.Resolve(kind, payloadJson);
        await EnforcePendingCapAsync(db, workerId, kind, lane, now, cancellationToken);

        db.WorkerCommands.Add(new WorkerCommand
        {
            Id = commandId,
            WorkerId = workerId,
            Kind = kind,
            PayloadJson = payloadJson,
            Status = WorkerCommandStatus.Pending,
            CreatedAt = now,
            ExpiresAt = expiresAt
        });
        await db.SaveChangesAsync(cancellationToken);

        return (commandId, expiresAt);
    }

    /// <summary>
    /// True while a <c>worker.update</c> makes the worker unavailable for other bridge work. A
    /// Pending or Running update is in progress. A Completed update still guards the worker until a
    /// heartbeat arrives after that completion: the command is completed as soon as the detached
    /// applier is started, and only the next heartbeat proves the new process is up. The
    /// <see cref="WorkerCommandTimeouts.UpdateGuardWindow"/> bound releases a worker that never
    /// comes back.
    /// </summary>
    public static async Task<bool> IsWorkerUpdatingAsync(
        AtriumDbContext db,
        WorkerNode worker,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var guardCutoff = now - WorkerCommandTimeouts.UpdateGuardWindow;
        return await db.WorkerCommands
            .AsNoTracking()
            .AnyAsync(
                command => command.WorkerId == worker.Id &&
                    command.Kind == WorkerCommandKinds.WorkerUpdate &&
                    (command.Status == WorkerCommandStatus.Pending ||
                     command.Status == WorkerCommandStatus.Running ||
                     (command.Status == WorkerCommandStatus.Completed &&
                      command.CompletedAt != null &&
                      command.CompletedAt >= guardCutoff &&
                      (worker.LastSeenAt == null ||
                       worker.LastSeenAt <= command.CompletedAt))),
                cancellationToken);
    }


    /// <summary>Claims the next pending command for a worker, or returns null.</summary>
    public Task<WorkerCommandView?> NextAsync(
        Guid workerId,
        CancellationToken cancellationToken = default) =>
        NextAsync(workerId, availableLanes: null, cancellationToken);

    /// <summary>
    /// Claims the next command whose lane the worker can currently accept. Candidates are ordered
    /// by the nearest absolute deadline first (live and short commands before long runs), then by
    /// enqueue order. A Pending command for a lane the worker did not advertise is skipped and left
    /// Pending, so one full lane cannot starve the others. A null lane list keeps the unconditional
    /// claim for an older worker; an empty list claims nothing.
    /// </summary>
    public async Task<WorkerCommandView?> NextAsync(
        Guid workerId,
        IReadOnlyList<string>? availableLanes,
        CancellationToken cancellationToken = default)
    {
        var lanes = ParseLaneFilter(availableLanes);
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var now = time.GetUtcNow();

                // Revocation is a kill switch and presence is a claim precondition. The worker is
                // read under the claim transaction, and the claim SQL below repeats both predicates
                // in its own statement. That closes the auth-to-claim window in WorkerApi: a token
                // that authenticated just before the revoke commit cannot claim a command after it.
                var worker = await db.Workers
                    .AsNoTracking()
                    .Where(row => row.Id == workerId)
                    .Select(row => new { row.RevokedAt, row.LastSeenAt, row.HeartbeatSeconds })
                    .SingleOrDefaultAsync(ct);
                if (worker is null || worker.RevokedAt is not null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return null;
                }

                var presenceCutoff = now - WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds);
                if (worker.LastSeenAt is not { } lastSeen || lastSeen < presenceCutoff)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return null;
                }

                // Expired rows can never be executed. Settle them conditionally (only while they
                // are still Pending) so a result posted by a worker that was already running is
                // never overwritten. This is the per-worker half of the maintenance sweep; it
                // catches a command whose enqueuing waiter disappeared between two ticks.
                var expired = await db.WorkerCommands
                    .Where(command =>
                        command.WorkerId == workerId &&
                        command.Status == WorkerCommandStatus.Pending &&
                        command.ExpiresAt != null &&
                        command.ExpiresAt <= now)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                            .SetProperty(command => command.Error, ExpiredCommandError)
                            .SetProperty(command => command.FailureReason, WorkerCommandFailureReason.WorkerCommandExpired)
                            .SetProperty(command => command.CompletedAt, now)
                            .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
                        ct);

                // A Running row whose lease expired is orphaned even when there is no Pending row
                // behind it. Settle it here as well and commit the sweep below even if the claim
                // finds nothing: rolling the sweep back with an empty claim was exactly what left
                // stale Running rows in the live incident. The predicate re-checks the lease, so a
                // heartbeat that extends it concurrently keeps the command Running.
                var leaseExpired = await db.WorkerCommands
                    .Where(command =>
                        command.WorkerId == workerId &&
                        command.Status == WorkerCommandStatus.Running &&
                        command.LeaseUntil != null &&
                        command.LeaseUntil < now)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                            .SetProperty(command => command.Error, LeaseExpiredCommandError)
                            .SetProperty(command => command.FailureReason, WorkerCommandFailureReason.CommandLeaseExpired)
                            .SetProperty(command => command.CompletedAt, now)
                            .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
                        ct);

                var command = await ClaimNextCommandAsync(
                    db,
                    workerId,
                    lanes,
                    now,
                    presenceCutoff,
                    ct);

                if (command is null)
                {
                    if (expired > 0 || leaseExpired > 0)
                    {
                        await transaction.CommitAsync(CancellationToken.None);
                    }
                    else
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }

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
                    command.LeaseUntil,
                    command.ExpiresAt);
            },
            cancellationToken);
    }

    /// <summary>
    /// Selects and locks the next claimable command for the worker. The raw query keeps only ids
    /// and the lane discriminator, so a large file-write payload never has to be read just to skip
    /// a command for a full lane. Candidate order is deadline-first; a command for a lane the
    /// worker did not advertise is skipped and remains Pending. When the SQL discriminator and the
    /// shared <see cref="WorkerCommandLanes"/> resolver disagree, the resolver wins and nothing is
    /// claimed.
    /// </summary>
    private static async Task<WorkerCommand?> ClaimNextCommandAsync(
        AtriumDbContext db,
        Guid workerId,
        HashSet<string>? lanes,
        DateTimeOffset now,
        DateTimeOffset presenceCutoff,
        CancellationToken cancellationToken)
    {
        // An empty lane set means every lane is full: do not claim at all.
        if (lanes is { Count: 0 })
        {
            return null;
        }

        // The claim joins Workers instead of trusting the token check that ran earlier. RevokedAt
        // and the per-worker presence window are repeated in the locking statement below, so a
        // revoke or an expired presence that commits after the candidate read still cannot hand a
        // command to the worker.
        var candidates = await db.Database
            .SqlQuery<ClaimCandidate>(
                $"""
                SELECT c."Id" AS "Id",
                       c."CreatedAt" AS "CreatedAt",
                       c."ExpiresAt" AS "ExpiresAt",
                       CASE
                           WHEN c."Kind" = 'opencode.live' THEN 'OpenCodeLive'
                           WHEN c."Kind" LIKE 'opencode.%'
                                AND (c."PayloadJson" ->> 'chat') = 'true' THEN 'OpenCodeChat'
                           WHEN c."Kind" LIKE 'opencode.%'
                                AND (c."PayloadJson" ->> 'reviewer') = 'true' THEN 'OpenCodeReview'
                           WHEN c."Kind" LIKE 'opencode.%' THEN 'OpenCode'
                           WHEN c."Kind" = 'command.run'
                                AND (c."PayloadJson" -> 'fullTestSuite') = 'true'::jsonb
                                THEN 'TestSuite'
                           WHEN c."Kind" = 'command.run' THEN 'CommandRun'
                           WHEN c."Kind" IN ('files.write', 'files.prepareEvidence', 'files.captureEvidence')
                                THEN 'FileWrite'
                           WHEN c."Kind" = 'design.render' THEN 'DesignRender'
                           ELSE 'Git'
                       END AS "Lane"
                FROM "WorkerCommands" c
                WHERE c."WorkerId" = {workerId}
                  AND c."Status" = 'Pending'
                  AND (c."ExpiresAt" IS NULL OR c."ExpiresAt" > {now})
                  AND EXISTS (
                      SELECT 1
                      FROM "Workers" w
                      WHERE w."Id" = c."WorkerId"
                        AND w."RevokedAt" IS NULL
                        AND w."LastSeenAt" IS NOT NULL
                        AND w."LastSeenAt" >= {presenceCutoff})
                ORDER BY c."ExpiresAt" NULLS LAST, c."CreatedAt"
                LIMIT {MaxClaimCandidates}
                """)
            .ToListAsync(cancellationToken);

        var ordered = candidates
            .Where(candidate => lanes is null || lanes.Contains(candidate.Lane))
            .OrderBy(candidate => candidate.ExpiresAt is null ? 1 : 0)
            .ThenBy(candidate => candidate.ExpiresAt)
            .ThenBy(candidate => candidate.CreatedAt)
            .ThenBy(candidate => candidate.Id);

        foreach (var candidate in ordered)
        {
            // Lock exactly the one row this claim will own. A concurrent claim that selected the
            // same candidate first holds its row lock, so this query skips it and the loop tries
            // the next candidate; the transaction never locks the whole candidate page. The worker
            // join is repeated here so the lock itself is conditional on revocation and presence.
            var command = await db.WorkerCommands
                .FromSqlInterpolated(
                    $"""
                    SELECT c.* FROM "WorkerCommands" c
                    WHERE c."Id" = {candidate.Id}
                      AND c."WorkerId" = {workerId}
                      AND c."Status" = 'Pending'
                      AND (c."ExpiresAt" IS NULL OR c."ExpiresAt" > {now})
                      AND EXISTS (
                          SELECT 1
                          FROM "Workers" w
                          WHERE w."Id" = c."WorkerId"
                            AND w."RevokedAt" IS NULL
                            AND w."LastSeenAt" IS NOT NULL
                            AND w."LastSeenAt" >= {presenceCutoff})
                    FOR UPDATE OF c SKIP LOCKED
                    """)
                .SingleOrDefaultAsync(cancellationToken);
            if (command is null)
            {
                continue;
            }

            // The SQL CASE is only a pre-filter. The shared resolver is the authority for the lane;
            // a disagreement must not hand the worker a command its advertised lanes cannot run.
            if (lanes is not null &&
                !lanes.Contains(WorkerCommandLanes.Resolve(command.Kind, command.PayloadJson).ToString()))
            {
                continue;
            }

            return command;
        }

        return null;
    }

    private static HashSet<string>? ParseLaneFilter(IReadOnlyList<string>? availableLanes)
    {
        if (availableLanes is null)
        {
            // An older worker cannot describe lane pressure; keep the unconditional claim.
            return null;
        }

        var lanes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lane in availableLanes)
        {
            if (string.IsNullOrWhiteSpace(lane))
            {
                continue;
            }

            if (Enum.TryParse<WorkerCommandLane>(lane, ignoreCase: true, out var parsed) &&
                Enum.IsDefined(parsed))
            {
                lanes.Add(parsed.ToString());
            }
        }

        return lanes;
    }

    /// <summary>One locked claim candidate; only the small lane discriminator crosses the wire.</summary>
    private sealed class ClaimCandidate
    {
        public Guid Id { get; set; }

        public string Lane { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset? ExpiresAt { get; set; }
    }

    /// <summary>
    /// Fails every pending command that reached its absolute deadline, every pending command whose
    /// worker has been silent past the online window, and every running command whose lease has
    /// expired or whose worker is offline. Unlike the waiter path, this pass needs no caller, so a
    /// server restart cannot leave a command for a later worker to execute. Every terminal write is
    /// conditional on the row still being in the state the pass observed: a result the worker posts
    /// concurrently wins and keeps its <c>Completed</c> status, and the audit row is written only
    /// for a command this pass actually changed.
    /// </summary>
    public async Task<IReadOnlyList<StaleWorkerCommand>> FailStaleCommandsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();

        // Age out terminal receipts before loading the stale candidates. This is the periodic
        // bound that keeps evidence/command history from growing forever; live and pending rows
        // are excluded by the predicate.
        await PruneTerminalCommandsAsync(db, now, cancellationToken);

        // The broad pre-filter uses the smallest accepted window, so it cannot hide a worker that is
        // stale under a shorter interval. Each candidate is then checked against its own worker's
        // derived window below.
        var candidateCutoff = now - WorkerCommandTimeouts.WorkerOfflineAfter;

        var candidates = await db.WorkerCommands
            .AsNoTracking()
            .Include(command => command.Worker)
            .Where(command =>
                (command.Status == WorkerCommandStatus.Pending ||
                 command.Status == WorkerCommandStatus.Running) &&
                (command.Worker.RevokedAt != null ||
                 (command.Status == WorkerCommandStatus.Pending &&
                  command.ExpiresAt != null &&
                  command.ExpiresAt <= now) ||
                 (command.Status == WorkerCommandStatus.Running &&
                  command.LeaseUntil != null &&
                  command.LeaseUntil < now) ||
                 command.Worker.LastSeenAt == null ||
                 command.Worker.LastSeenAt < candidateCutoff))
            .OrderBy(command => command.CreatedAt)
            .ToListAsync(cancellationToken);

        var failed = new List<StaleWorkerCommand>(candidates.Count);
        foreach (var command in candidates)
        {
            var offlineCutoff = now -
                WorkerHealthPolicy.OnlineWindowFor(command.Worker.HeartbeatSeconds);
            var expiredBeforeClaim = command.Status == WorkerCommandStatus.Pending &&
                command.ExpiresAt is { } expires &&
                expires <= now;
            var leaseExpired = command.Status == WorkerCommandStatus.Running &&
                command.LeaseUntil is { } lease &&
                lease < now;
            var heartbeatStale = command.Worker.LastSeenAt is null ||
                command.Worker.LastSeenAt < offlineCutoff;

            WorkerCommandFailureReason reason;
            if (command.Worker.RevokedAt is not null)
            {
                // Revocation wins over expiry/offline: the kill switch is why the command must not
                // run, and the typed reason is what the waiter reports to its caller.
                reason = WorkerCommandFailureReason.WorkerRevoked;
            }
            else if (leaseExpired)
            {
                reason = WorkerCommandFailureReason.CommandLeaseExpired;
            }
            else if (expiredBeforeClaim)
            {
                reason = WorkerCommandFailureReason.WorkerCommandExpired;
            }
            else if (heartbeatStale)
            {
                reason = WorkerCommandFailureReason.WorkerOffline;
            }
            else
            {
                continue;
            }

            var error = Cap(reason switch
            {
                WorkerCommandFailureReason.WorkerRevoked =>
                    $"The worker command was abandoned: worker '{command.Worker.Name}' was revoked at {command.Worker.RevokedAt?.ToString("O") ?? "an unknown time"}; a revoked worker must not execute work.",
                WorkerCommandFailureReason.WorkerCommandExpired =>
                    $"The worker command expired at {command.ExpiresAt?.ToString("O") ?? "an unknown time"} before a worker claimed it.",
                WorkerCommandFailureReason.CommandLeaseExpired =>
                    $"The worker command lease expired at {command.LeaseUntil?.ToString("O") ?? "an unknown time"}.",
                _ =>
                    $"The worker command was abandoned: worker '{command.Worker.Name}' has not sent a heartbeat since {command.Worker.LastSeenAt?.ToString("O") ?? "never"} (deadline {offlineCutoff:O})."
            });

            // The update repeats the observed predicate in its WHERE clause. If the worker claimed
            // or completed the row in the meantime (or renewed the lease, or came back online), the
            // update affects no row and the live result stays authoritative.
            var applied = await FailCommandIfStillStaleAsync(
                db,
                command.Id,
                reason,
                error,
                now,
                offlineCutoff,
                cancellationToken);

            if (applied == 0)
            {
                continue;
            }

            // Audit the recovery only after the conditional update actually changed a row. Recording
            // first would claim a failure that a concurrent completion or heartbeat prevented. The
            // idempotent store still makes a repeated audit from another instance a no-op rather
            // than a unique violation that aborts the whole tick.
            var revoked = reason == WorkerCommandFailureReason.WorkerRevoked;
            await audits.RecordAsync(
                new PlatformMaintenanceAction
                {
                    Kind = revoked
                        ? PlatformMaintenanceActionKinds.WorkerCommandRevoked
                        : PlatformMaintenanceActionKinds.StaleWorkerCommandFailed,
                    WorkerId = command.WorkerId,
                    WorkerCommandId = command.Id,
                    Reason = reason.ToString(),
                    Detail = revoked
                        ? $"Command '{command.Kind}' was {command.Status} when worker '{command.Worker.Name}' was revoked."
                        : reason == WorkerCommandFailureReason.WorkerCommandExpired
                            ? $"Command '{command.Kind}' expired before a worker claimed it."
                            : $"Command '{command.Kind}' could not finish because its worker was offline or its lease expired.",
                    IdempotencyKey = revoked
                        ? $"worker-command.revoked:{command.Id}"
                        : $"worker-command.stale:{command.Id}",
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

        return failed;
    }

    private static Task<int> FailCommandIfStillStaleAsync(
        AtriumDbContext db,
        Guid commandId,
        WorkerCommandFailureReason reason,
        string error,
        DateTimeOffset now,
        DateTimeOffset offlineCutoff,
        CancellationToken cancellationToken)
    {
        var rows = db.WorkerCommands.Where(command => command.Id == commandId);
        var stale = reason switch
        {
            WorkerCommandFailureReason.WorkerRevoked => rows.Where(command =>
                (command.Status == WorkerCommandStatus.Pending ||
                 command.Status == WorkerCommandStatus.Running) &&
                db.Workers.Any(worker =>
                    worker.Id == command.WorkerId &&
                    worker.RevokedAt != null)),
            WorkerCommandFailureReason.WorkerCommandExpired => rows.Where(command =>
                command.Status == WorkerCommandStatus.Pending &&
                command.ExpiresAt != null &&
                command.ExpiresAt <= now),
            WorkerCommandFailureReason.CommandLeaseExpired => rows.Where(command =>
                command.Status == WorkerCommandStatus.Running &&
                command.LeaseUntil != null &&
                command.LeaseUntil < now),
            _ => rows.Where(command =>
                (command.Status == WorkerCommandStatus.Pending ||
                 command.Status == WorkerCommandStatus.Running) &&
                db.Workers.Any(worker =>
                    worker.Id == command.WorkerId &&
                    (worker.LastSeenAt == null || worker.LastSeenAt < offlineCutoff)))
        };

        return stale.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                .SetProperty(command => command.Error, error)
                .SetProperty(command => command.FailureReason, (WorkerCommandFailureReason?)reason)
                .SetProperty(command => command.CompletedAt, now)
                .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
            cancellationToken);
    }

    /// <summary>
    /// Applies a worker result exactly once. A live <c>Running</c> row is updated with a conditional
    /// statement, so two duplicate posts cannot both win. A terminal row is never rewritten: the
    /// caller gets a typed outcome (idempotent ack for the same completed result, or the retained
    /// failure/different result) instead of a 404 that the worker would mistake for a lost response.
    /// Returns null only when the command does not exist for this worker.
    /// </summary>
    public async Task<WorkerCommandCompletionResult?> CompleteAsync(
        Guid workerId,
        Guid commandId,
        WorkerCommandResultRequest result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Success && WorkerCommandLimits.IsResultTooLarge(result.ResultJson))
        {
            // A direct caller (or a future transport) must not write a JSONB value above the
            // transport bound. The row is left untouched; the typed outcome tells the caller the
            // result was dropped rather than applied.
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.TooLarge,
                null,
                $"The command result exceeds the {WorkerCommandLimits.CompletionResultChars}-character limit and was not stored.");
        }

        var now = time.GetUtcNow();
        var status = result.Success
            ? WorkerCommandStatus.Completed
            : WorkerCommandStatus.Failed;
        var resultJson = result.Success ? result.ResultJson : null;
        var error = result.Success ? null : Cap(result.Error ?? "The worker command failed.");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // A single conditional UPDATE is the concurrency fence: only a row that is still Running is
        // settled, so a stale duplicate can never overwrite a terminal result written by another
        // completion or by the stale-command sweep.
        var applied = await db.WorkerCommands
            .Where(command =>
                command.Id == commandId &&
                command.WorkerId == workerId &&
                command.Status == WorkerCommandStatus.Running)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(command => command.Status, status)
                    .SetProperty(command => command.ResultJson, resultJson)
                    .SetProperty(command => command.Error, error)
                    .SetProperty(command => command.FailureReason, (WorkerCommandFailureReason?)null)
                    .SetProperty(command => command.CompletedAt, now)
                    .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
                cancellationToken);
        if (applied > 0)
        {
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.Applied,
                status,
                null);
        }

        var command = await db.WorkerCommands
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == commandId && row.WorkerId == workerId,
                cancellationToken);
        if (command is null)
        {
            return null;
        }

        return command.Status switch
        {
            WorkerCommandStatus.Completed when result.Success &&
                (SameResult(command.ResultJson, result.ResultJson) ||
                 (IsEvidenceCaptureKind(command.Kind) &&
                  IsCompactedEvidenceResult(command.ResultJson))) =>
                new WorkerCommandCompletionResult(
                    commandId,
                    WorkerCommandCompletionOutcome.AlreadyCompleted,
                    WorkerCommandStatus.Completed,
                    null),
            WorkerCommandStatus.Completed => new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.CompletedMismatch,
                WorkerCommandStatus.Completed,
                "The server already recorded a different completed result for this command."),
            WorkerCommandStatus.Failed => new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.AlreadyFailed,
                WorkerCommandStatus.Failed,
                command.Error),
            WorkerCommandStatus.Pending when command.ExpiresAt is { } expires && expires <= now =>
                new WorkerCommandCompletionResult(
                    commandId,
                    WorkerCommandCompletionOutcome.NotRunning,
                    WorkerCommandStatus.Pending,
                    "The command expired before a worker claimed it, so the result was not applied."),
            _ => new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.NotRunning,
                command.Status,
                "The command was not Running, so the result was not applied.")
        };
    }

    /// <summary>
    /// Renews the command leases the heartbeat still owns and fails the running rows it does not.
    /// A worker that does not send an instance id is an older build; it keeps the previous
    /// extend-everything behavior so a mixed fleet does not fail commands during a rolling deploy.
    /// A worker that sends an instance id is authoritative: only the listed ids are extended, and
    /// any other <c>Running</c> row for that worker is abandoned (the worker restarted, lost the
    /// claim response or shut down before the result), so its waiter observes a terminal failure
    /// instead of waiting for the full timeout. A command claimed within
    /// <see cref="WorkerCommandTimeouts.ClaimOwnershipGrace"/> is exempt: the heartbeat's list was
    /// snapshotted before the request was sent, so a claim that committed in flight is absent from
    /// it through no fault of the worker.
    /// </summary>
    public async Task<WorkerCommandLeaseResult> ExtendLeasesAsync(
        Guid workerId,
        Guid? workerInstanceId,
        IReadOnlyList<Guid>? activeCommandIds,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();

        // A revoked worker must never renew a lease. The token is rejected at authentication, so
        // in production this guard covers a heartbeat that authenticated just before the revoke
        // committed (or any direct caller). Running commands are terminally failed here instead of
        // being extended: the worker cannot be signalled through a revoked token, so the server
        // abandons the execution and its result is refused by CompleteAsync.
        var worker = await db.Workers
            .AsNoTracking()
            .Where(row => row.Id == workerId)
            .Select(row => new { row.Name, row.RevokedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (worker?.RevokedAt is not null)
        {
            var revokedFailed = await FailRunningCommandsForRevokedWorkerAsync(
                db,
                workerId,
                worker.Name,
                now,
                cancellationToken);
            return new WorkerCommandLeaseResult(0, revokedFailed);
        }

        if (workerInstanceId is not { } instance || instance == Guid.Empty)
        {
            // Older worker: it cannot describe ownership, so keep every running command alive.
            var legacyExtended = await db.WorkerCommands
                .Where(command =>
                    command.WorkerId == workerId &&
                    command.Status == WorkerCommandStatus.Running)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(command => command.LeaseUntil, now + CommandLease),
                    cancellationToken);
            return new WorkerCommandLeaseResult(legacyExtended, 0);
        }

        var activeIds = (activeCommandIds ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(MaxActiveCommandIds)
            .ToArray();

        var extended = 0;
        if (activeIds.Length > 0)
        {
            extended = await db.WorkerCommands
                .Where(command =>
                    command.WorkerId == workerId &&
                    command.Status == WorkerCommandStatus.Running &&
                    activeIds.Contains(command.Id))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(command => command.LeaseUntil, now + CommandLease),
                    cancellationToken);
        }

        var running = db.WorkerCommands.Where(command =>
            command.WorkerId == workerId &&
            command.Status == WorkerCommandStatus.Running &&
            (command.StartedAt == null ||
             command.StartedAt < now - WorkerCommandTimeouts.ClaimOwnershipGrace));
        if (activeIds.Length > 0)
        {
            running = running.Where(command => !activeIds.Contains(command.Id));
        }

        // Only the failing update settles the row: a command completed by the worker between the
        // two statements is no longer Running and is left alone. The affected count is returned so
        // the caller and the tests can see exactly how many waiters were released.
        WorkerCommandFailureReason? abandoned = WorkerCommandFailureReason.WorkerInstanceAbandoned;
        var error =
            $"The worker command was abandoned by worker instance {instance}: the heartbeat no longer lists it as active. The worker restarted, lost the claim response, or cancelled the command.";
        var failed = await running.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                .SetProperty(command => command.Error, error)
                .SetProperty(command => command.FailureReason, abandoned)
                .SetProperty(command => command.CompletedAt, now)
                .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
            cancellationToken);

        return new WorkerCommandLeaseResult(extended, failed);
    }

    /// <summary>
    /// Fails the Running rows of a revoked worker without extending them. Each write repeats the
    /// Running predicate so a completion that wins the race keeps its result, and each applied
    /// failure writes one audit row before the helper returns.
    /// </summary>
    private async Task<int> FailRunningCommandsForRevokedWorkerAsync(
        AtriumDbContext db,
        Guid workerId,
        string workerName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var running = await db.WorkerCommands
            .AsNoTracking()
            .Where(command =>
                command.WorkerId == workerId &&
                command.Status == WorkerCommandStatus.Running)
            .OrderBy(command => command.CreatedAt)
            .Select(command => new { command.Id, command.Kind })
            .ToListAsync(cancellationToken);

        var error =
            $"The worker command was abandoned: worker '{workerName}' was revoked; a revoked worker must not execute work.";
        var failed = 0;
        foreach (var command in running)
        {
            var applied = await db.WorkerCommands
                .Where(row =>
                    row.Id == command.Id &&
                    row.Status == WorkerCommandStatus.Running)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.Status, WorkerCommandStatus.Failed)
                        .SetProperty(row => row.Error, Cap(error))
                        .SetProperty(
                            row => row.FailureReason,
                            (WorkerCommandFailureReason?)WorkerCommandFailureReason.WorkerRevoked)
                        .SetProperty(row => row.CompletedAt, now)
                        .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
                    cancellationToken);
            if (applied == 0)
            {
                continue;
            }

            failed++;
            await audits.RecordAsync(
                new PlatformMaintenanceAction
                {
                    Kind = PlatformMaintenanceActionKinds.WorkerCommandRevoked,
                    WorkerId = workerId,
                    WorkerCommandId = command.Id,
                    Reason = nameof(WorkerCommandFailureReason.WorkerRevoked),
                    Detail = $"Command '{command.Kind}' was running when worker '{workerName}' was revoked; the lease was not renewed.",
                    IdempotencyKey = $"worker-command.revoked:{command.Id}",
                    CreatedAt = now
                },
                cancellationToken);
        }

        return failed;
    }

    private SemaphoreSlim PendingGate(Guid workerId, string kind, WorkerCommandLane lane) =>
        _pendingGates.GetOrAdd((workerId, kind, lane), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Bounds the Pending rows one worker can hold for one kind in one lane family. Counting the
    /// lane separately keeps the reserved review/chat lanes independent: a saturated run lane can
    /// backpressure more run commands without also rejecting a reviewer or chat command of the same
    /// kind. A live poll at its cap supersedes the oldest unclaimed poll because only the newest
    /// snapshot is useful; other lanes are backpressured to their caller instead of growing the
    /// queue. Only claimable rows (unexpired) are counted, so a backlog left by a stopped worker
    /// cannot reject new work after its deadline passes.
    /// </summary>
    private async Task EnforcePendingCapAsync(
        AtriumDbContext db,
        Guid workerId,
        string kind,
        WorkerCommandLane lane,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Settle expired rows for this kind first. A worker whose lane is full (or that stopped
        // polling entirely) may never reach the claim-side sweep; without this, its expired
        // Pending backlog would count against the cap and reject live work. The predicate is
        // conditional, so a concurrent claim or result is never overwritten.
        await db.WorkerCommands
            .Where(command =>
                command.WorkerId == workerId &&
                command.Kind == kind &&
                command.Status == WorkerCommandStatus.Pending &&
                command.ExpiresAt != null &&
                command.ExpiresAt <= now)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                    .SetProperty(command => command.Error, ExpiredCommandError)
                    .SetProperty(
                        command => command.FailureReason,
                        (WorkerCommandFailureReason?)WorkerCommandFailureReason.WorkerCommandExpired)
                    .SetProperty(command => command.CompletedAt, now)
                    .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
                cancellationToken);

        var pending = await db.WorkerCommands
            .Where(command =>
                command.WorkerId == workerId &&
                command.Kind == kind &&
                command.Status == WorkerCommandStatus.Pending &&
                (command.ExpiresAt == null || command.ExpiresAt > now))
            .OrderBy(command => command.CreatedAt)
            .Select(command => new { command.Id, command.PayloadJson })
            .ToListAsync(cancellationToken);

        // The lane split matters only for opencode.* kinds. Git/CommandRun/FileWrite commands have
        // a single lane, so their payload (which can be a large attachment) is never read here.
        var pendingIds = pending
            .Where(command =>
                lane == WorkerCommandLane.OpenCodeLive ||
                !kind.StartsWith("opencode.", StringComparison.Ordinal) ||
                WorkerCommandLanes.Resolve(kind, command.PayloadJson) == lane)
            .Select(command => command.Id)
            .ToList();

        var cap = lane == WorkerCommandLane.OpenCodeLive
            ? MaxPendingLiveCommands
            : MaxPendingCommandsPerKind;
        if (pendingIds.Count < cap)
        {
            return;
        }

        if (lane != WorkerCommandLane.OpenCodeLive)
        {
            throw new WorkerCommandBackpressureException(
                $"The worker already has {pendingIds.Count} pending '{kind}' command(s) for the {lane} lane (cap {cap}); the command was not queued.");
        }

        // Keep the newest cap-1 polls and settle the rest. The update repeats the Pending predicate:
        // a command the worker claimed in the meantime is left Running and is never overwritten.
        var superseded = pendingIds.Take(pendingIds.Count - cap + 1).ToArray();
        if (superseded.Length == 0)
        {
            return;
        }

        await db.WorkerCommands
            .Where(command => superseded.Contains(command.Id) && command.Status == WorkerCommandStatus.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(command => command.Status, WorkerCommandStatus.Failed)
                    .SetProperty(command => command.Error, Cap(SupersededLiveCommandError))
                    .SetProperty(
                        command => command.FailureReason,
                        (WorkerCommandFailureReason?)WorkerCommandFailureReason.WorkerCommandSuperseded)
                    .SetProperty(command => command.CompletedAt, now)
                    .SetProperty(command => command.LeaseUntil, (DateTimeOffset?)null),
                cancellationToken);
    }

    private static bool IsEvidenceCaptureKind(string kind) =>
        string.Equals(kind, WorkerCommandKinds.FileCaptureEvidence, StringComparison.Ordinal);

    /// <summary>
    /// Replaces a completed evidence-capture result with a short receipt after the waiter has read
    /// it. The update repeats the Completed predicate so it cannot overwrite a concurrent terminal
    /// failure, and it never touches any other kind. The stored marker is recognized by
    /// <see cref="CompleteAsync"/> so a duplicate post stays an idempotent success.
    /// </summary>
    private static async Task CompactEvidenceResultAsync(
        AtriumDbContext db,
        Guid commandId,
        string resultJson)
    {
        var summary = CompactEvidenceResult(resultJson);
        await db.WorkerCommands
            .Where(command =>
                command.Id == commandId &&
                command.Status == WorkerCommandStatus.Completed)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(command => command.ResultJson, summary),
                CancellationToken.None);
    }

    private static string CompactEvidenceResult(string resultJson)
    {
        string? path = null;
        var files = 0;
        long bytes = 0;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("path", out var pathElement))
                {
                    path = pathElement.GetString();
                }

                if (root.TryGetProperty("files", out var filesElement) &&
                    filesElement.ValueKind == JsonValueKind.Array)
                {
                    files = filesElement.GetArrayLength();
                    foreach (var file in filesElement.EnumerateArray())
                    {
                        if (file.ValueKind == JsonValueKind.Object &&
                            file.TryGetProperty("byteLength", out var lengthElement) &&
                            lengthElement.TryGetInt64(out var length))
                        {
                            bytes += length;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // A malformed transport result is still replaced; the summary just cannot describe it.
        }

        return JsonSerializer.Serialize(
            new
            {
                compacted = true,
                note = CompactedEvidenceNote,
                path,
                files,
                bytes
            },
            JsonOptions);
    }

    private static bool IsCompactedEvidenceResult(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("compacted", out var compacted) &&
                compacted.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes terminal non-live receipts beyond <see cref="WorkerCommandLimits.TerminalRetention"/>.
    /// Pending and running rows are live work and are never aged out here; live polls keep their
    /// own short window in <see cref="PruneLiveCommandsAsync"/>.
    /// </summary>
    public async Task<int> PruneTerminalCommandsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await PruneTerminalCommandsAsync(db, time.GetUtcNow(), cancellationToken);
    }

    private static Task<int> PruneTerminalCommandsAsync(
        AtriumDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var cutoff = now - WorkerCommandLimits.TerminalRetention;
        return db.WorkerCommands
            .Where(command =>
                command.Kind != WorkerCommandKinds.OpenCodeLive &&
                (command.Status == WorkerCommandStatus.Completed ||
                 command.Status == WorkerCommandStatus.Failed) &&
                ((command.CompletedAt != null && command.CompletedAt < cutoff) ||
                 (command.CompletedAt == null && command.CreatedAt < cutoff)))
            .ExecuteDeleteAsync(cancellationToken);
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
            // Conditional, like the maintenance sweep: a result the worker posted concurrently is
            // terminal and must not be overwritten by the waiter's own timeout.
            await db.WorkerCommands
                .Where(row =>
                    row.Id == commandId &&
                    (row.Status == WorkerCommandStatus.Pending ||
                     row.Status == WorkerCommandStatus.Running))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.Status, WorkerCommandStatus.Failed)
                        .SetProperty(row => row.Error, Cap(error))
                        .SetProperty(row => row.CompletedAt, time.GetUtcNow())
                        .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
                    cancellationToken);
        }
        catch (Exception)
        {
            // The server waiter is already failing; a cleanup write must not mask it.
        }
    }

    /// <summary>
    /// Compares a stored result with a duplicate post. PostgreSQL stores the result as JSON and
    /// normalizes whitespace (and property order), so a byte comparison would turn an idempotent
    /// retry into a mismatch. The fast path handles identical text; the fallback compares values.
    /// </summary>
    private static bool SameResult(string? stored, string? posted)
    {
        if (string.Equals(stored, posted, StringComparison.Ordinal))
        {
            return true;
        }

        if (stored is null || posted is null)
        {
            return false;
        }

        try
        {
            using var storedDocument = JsonDocument.Parse(stored);
            using var postedDocument = JsonDocument.Parse(posted);
            return JsonElement.DeepEquals(storedDocument.RootElement, postedDocument.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Cap(string value) =>
        value.Length <= 4000 ? value : value[..4000] + "…";
}
