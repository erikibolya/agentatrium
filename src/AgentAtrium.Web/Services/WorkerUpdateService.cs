using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Platform-triggered worker update. The app enqueues one documented <c>worker.update</c> command
/// only when the worker is idle and advertises that it can resolve its own source checkout. A run
/// starting/running/waiting, a reviewer session or any other bridge command blocks the update with
/// a typed refusal. The worker publishes to a staging directory beside its install before it is
/// stopped, so a failed build never takes the machine down.
/// </summary>
/// <remarks>
/// The idle check and the insert run inside <see cref="WorkerCommandService.GuardedAsync"/>, the
/// same per-worker critical section every bridge enqueue takes. Without it a prompt or reviewer
/// session could be inserted between the reads below and the update insert, and the restart would
/// kill a session that passed the idle check a moment earlier.
/// </remarks>
public sealed class WorkerUpdateService(
    WorkerCommandService commands,
    TimeProvider time,
    IPlatformBuildIdentity? buildIdentity = null)
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    public async Task<WorkerUpdateDecision> RequestAsync(
        Guid workerId,
        CancellationToken cancellationToken = default)
    {
        var expectedCommit = (buildIdentity ?? PlatformBuildIdentity.Instance).Commit;

        try
        {
            return await commands.GuardedAsync(
                workerId,
                (db, now, token) => DecideAsync(db, workerId, expectedCommit, now, token),
                cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Two requests can pass the pre-check together. The partial unique index on an active
            // worker.update command is the real guard; the loser answers with the same typed
            // refusal as the serial path instead of surfacing a database error.
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.UpdateAlreadyQueued,
                $"An update command is already pending for worker '{workerId}'.");
        }
    }

    private async Task<WorkerUpdateDecision> DecideAsync(
        AtriumDbContext db,
        Guid workerId,
        string? expectedCommit,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.WorkerNotFound,
                "The worker does not exist.");
        }

        if (worker.RevokedAt is not null)
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.WorkerRevoked,
                $"Worker '{worker.Name}' is revoked and cannot update itself.");
        }

        if (worker.LastSeenAt is not { } lastSeen ||
            now - lastSeen > WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds))
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.WorkerOffline,
                $"Worker '{worker.Name}' has not sent a heartbeat inside the online window.");
        }

        if (!WorkerCapabilities.SupportsUpdate(WorkerCapabilities.Parse(worker.CapabilitiesJson)))
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.UpdateUnsupported,
                $"Worker '{worker.Name}' does not advertise the worker.update capability. It cannot resolve its own AgentAtrium checkout and needs one manual update.");
        }

        if (await WorkerCommandService.IsWorkerUpdatingAsync(db, worker, now, cancellationToken))
        {
            // Also covers a scheduled update whose restart the worker has not confirmed yet: a second
            // attempt could start a second applier while the first is still swapping the install.
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.UpdateAlreadyQueued,
                $"Worker '{worker.Name}' is already updating or has not confirmed its restart with a heartbeat yet.");
        }

        var activeRuns = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorkerId == workerId && ActiveRunStatuses.Contains(run.Status))
            .Select(run => run.Id)
            .ToListAsync(cancellationToken);

        // A task can be claimed long before its Run row and first bridge command exist: the queue
        // sets TaskItems.Status = Running and ClaimedAgentId inside the claim transaction. Reuse
        // the claim's worker resolution (agent override, else the project default) so that window
        // counts as busy instead of letting the update restart the worker mid-claim.
        var claimedTasks = await db.TaskItems
            .AsNoTracking()
            .Where(task =>
                task.Status == WorkItemStatus.Running &&
                task.ClaimedAgentId != null &&
                db.Agents.Any(agent =>
                    agent.Id == task.ClaimedAgentId &&
                    (agent.WorkerId ?? agent.Project.DefaultWorkerId) == workerId))
            .CountAsync(cancellationToken);

        if (activeRuns.Count > 0 || claimedTasks > 0)
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.RunsActive,
                $"Worker '{worker.Name}' has {activeRuns.Count} active run(s) and {claimedTasks} claimed task(s); an update waits for the worker to be idle.");
        }

        var commandsInFlight = await db.WorkerCommands
            .AsNoTracking()
            .Where(command => command.WorkerId == workerId &&
                (command.Status == WorkerCommandStatus.Pending ||
                 command.Status == WorkerCommandStatus.Running) &&
                command.Kind != WorkerCommandKinds.OpenCodeLive &&
                command.Kind != WorkerCommandKinds.WorkerUpdate)
            .Select(command => new { command.Kind, command.PayloadJson })
            .ToListAsync(cancellationToken);
        if (commandsInFlight.Count > 0)
        {
            var reviewer = commandsInFlight.Any(command =>
                command.Kind.StartsWith("opencode.", StringComparison.Ordinal) &&
                WorkerCommandPayloadFlags.HasTrueFlag(
                    command.PayloadJson,
                    WorkerCommandPayloadFlags.Reviewer));
            return WorkerUpdateDecision.Refuse(
                reviewer
                    ? WorkerUpdateRefusal.ReviewerSessionActive
                    : WorkerUpdateRefusal.RunsActive,
                reviewer
                    ? $"Worker '{worker.Name}' is still serving a reviewer session; an update waits for it to finish."
                    : $"Worker '{worker.Name}' is still running a bridge command ({commandsInFlight[0].Kind}); an update waits for it to finish.");
        }

        // The worker resolves its own AgentAtrium checkout, so the platform never guesses from a
        // project repository. A non-AgentAtrium target repo is therefore not a valid update source.
        var commandId = WorkerCommandService.EnqueueUpdate(db, workerId, expectedCommit, now);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.UpdateAlreadyQueued,
                $"An update command is already pending for worker '{worker.Name}'.");
        }

        return WorkerUpdateDecision.Accept(commandId, expectedCommit);
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation
        };
}
