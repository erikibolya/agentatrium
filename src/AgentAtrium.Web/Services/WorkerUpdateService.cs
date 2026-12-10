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
public sealed class WorkerUpdateService(
    IDbContextFactory<AtriumDbContext> factory,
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

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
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
            now - lastSeen > WorkerHealthPolicy.OnlineWindow)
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

        var queued = await db.WorkerCommands
            .AsNoTracking()
            .AnyAsync(
                command => command.WorkerId == workerId &&
                    command.Kind == WorkerCommandKinds.WorkerUpdate &&
                    (command.Status == WorkerCommandStatus.Pending ||
                     command.Status == WorkerCommandStatus.Running),
                cancellationToken);
        if (queued)
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.UpdateAlreadyQueued,
                $"An update command is already pending for worker '{worker.Name}'.");
        }

        var activeRuns = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorkerId == workerId && ActiveRunStatuses.Contains(run.Status))
            .Select(run => run.Id)
            .ToListAsync(cancellationToken);
        if (activeRuns.Count > 0)
        {
            return WorkerUpdateDecision.Refuse(
                WorkerUpdateRefusal.RunsActive,
                $"Worker '{worker.Name}' has {activeRuns.Count} active run(s); an update waits for the worker to be idle.");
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
        var commandId = await commands.EnqueueAsync(
            workerId,
            WorkerCommandKinds.WorkerUpdate,
            new WorkerUpdatePayload(ExpectedCommit: expectedCommit),
            cancellationToken);

        return WorkerUpdateDecision.Accept(commandId, expectedCommit);
    }
}
