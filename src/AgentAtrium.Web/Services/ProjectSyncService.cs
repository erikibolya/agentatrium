using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>Hosted checkout synchronization policy.</summary>
public sealed class ProjectSyncOptions
{
    public const string SectionName = "ProjectSync";

    /// <summary>Runs the platform sync. Disabling it never changes a checkout.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long the hosted service waits between passes.</summary>
    public int PollIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Keeps every active project's worker-local integration checkout level with its remote and opens
/// the auto-sync pull request from the platform. The service never runs a local script, never
/// restarts the app and never kills a run: it skips a project while a run is in flight and only
/// mutates a clean checkout on the default branch.
/// </summary>
public sealed class ProjectSyncService(
    IDbContextFactory<AtriumDbContext> factory,
    IProjectCheckoutSyncService checkout,
    IAutoSyncForge forge,
    ProjectSyncStateStore state,
    TimeProvider time,
    IOptions<ProjectSyncOptions> options,
    ILogger<ProjectSyncService> logger,
    SupervisorRunCoordinator? runCoordinator = null,
    MaintenanceGate? maintenance = null,
    SupervisorLeaseService? lease = null) : BackgroundService
{
    private const string PullRequestBody =
        "This branch was assembled by AgentAtrium's ProjectSyncService from the local integration " +
        "checkout of reviewer-approved development work. It is not a feature branch and needs no " +
        "code review of its own.\n\n" +
        "**CI is the gate.** Do not merge, tag or release while the required checks are red.";

    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    /// <summary>One pass over every active project with a worker. Tests call this directly.</summary>
    public async Task<ProjectSyncTickResult> RunTickAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return new ProjectSyncTickResult(now, []);
        }

        // Checkout synchronization mutates the shared checkout. Only the supervisor lease owner may
        // do that; a passive web instance must not race the active process even on its hosted tick.
        if (lease is { IsOwner: false })
        {
            logger.LogDebug(
                "Project checkout sync skipped because this app instance is passive.");
            return new ProjectSyncTickResult(now, []);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var projects = await db.Projects
            .AsNoTracking()
            .Where(project => project.ArchivedAt == null && project.DefaultWorkerId != null)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .ToListAsync(cancellationToken);

        var reports = new List<ProjectSyncReport>(projects.Count);
        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var report = await SyncProjectSafeAsync(project, cancellationToken);
            state.Record(report);
            reports.Add(report);
        }

        return new ProjectSyncTickResult(now, reports);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Project checkout sync is disabled.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await RunTickAsync(stoppingToken);
                if (result.Reports.Any(report =>
                        report.State is ProjectSyncState.Failed or ProjectSyncState.Blocked))
                {
                    logger.LogWarning(
                        "Project checkout sync finished with {Failed} failed or blocked project(s).",
                        result.Reports.Count(report =>
                            report.State is ProjectSyncState.Failed or ProjectSyncState.Blocked));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A database outage or a worker failure must not stop the hosted service; the next
                // pass re-observes every project.
                logger.LogError(ex, "Project checkout sync pass failed.");
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds)),
                    time,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<ProjectSyncReport> SyncProjectSafeAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SyncProjectAsync(project, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Project checkout sync failed for project {ProjectId}.",
                project.Id);
            return new ProjectSyncReport(
                project.Id,
                project.DefaultWorkerId,
                ProjectSyncState.Failed,
                "Project checkout sync failed: " + ex.Message,
                time.GetUtcNow(),
                Error: ex.Message);
        }
    }

    private async Task<ProjectSyncReport> SyncProjectAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        var workerId = project.DefaultWorkerId!.Value;
        var at = time.GetUtcNow();

        if (maintenance?.ClaimsBlocked == true)
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Disabled,
                "A deployment drain is active; checkout synchronization is waiting.",
                at);
        }

        if (lease is { IsOwner: false })
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Disabled,
                "This app instance is passive; checkout synchronization waits for the active supervisor.",
                at);
        }

        if (await IsProjectBusyAsync(project.Id, cancellationToken))
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Busy,
                "A run is in flight; checkout synchronization was skipped and the run was not touched.",
                at);
        }

        var before = await checkout.InspectAsync(project, workerId, cancellationToken);
        if (before.State is ProjectCheckoutState.RepositoryMissing
            or ProjectCheckoutState.WrongBranch
            or ProjectCheckoutState.DirtyCheckout)
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Blocked,
                before.Detail ?? $"The checkout is not a safe merge target ({before.State}).",
                time.GetUtcNow(),
                before,
                Error: before.ReasonCode);
        }

        var result = await checkout.SynchronizeAsync(
            project,
            replaceStaleAutoSyncBranches: true,
            workerId,
            cancellationToken);

        // The sync backs up every stale local branch before deleting it. Keep that evidence in the
        // report even when there is no remote PR to supersede.
        var supersededBranches = result.ReplacedBranches.ToList();
        var backupBranches = result.BackupBranches.ToList();
        var supersededPullRequests = new List<string>();

        if (result.OpenPullRequestBranches.Count > 0)
        {
            // The local default is already repaired, but a stale remote branch still owns an open
            // pull request. Back it up, close the PR and delete the branch, then run one more sync
            // so a fresh auto-sync branch exists for the replacement PR.
            var supersede = await forge.SupersedeAsync(
                workerId,
                new WorkerAutoSyncSupersedeRequest(
                    WorkerProjectCheckoutService.ToRef(project),
                    project.DefaultBranch,
                    result.OpenPullRequestBranches,
                    BuildSupersedeReason(project)),
                cancellationToken);

            supersededBranches.AddRange(supersede.DeletedBranches);
            backupBranches.AddRange(supersede.BackupBranches);
            supersededPullRequests.AddRange(supersede.ClosedPullRequests);

            result = await checkout.SynchronizeAsync(
                project,
                replaceStaleAutoSyncBranches: true,
                workerId,
                cancellationToken);
            backupBranches.AddRange(result.BackupBranches);
            supersededBranches.AddRange(result.ReplacedBranches);

            if (result.OpenPullRequestBranches.Count > 0)
            {
                return new ProjectSyncReport(
                    project.Id,
                    workerId,
                    ProjectSyncState.Failed,
                    "The stale auto-sync pull request could not be superseded: " +
                    string.Join(", ", result.OpenPullRequestBranches),
                    time.GetUtcNow(),
                    result.After,
                    SupersededBranches: supersededBranches,
                    BackupBranches: backupBranches,
                    SupersededPullRequests: supersededPullRequests,
                    Error: "AutoSyncPullRequestOpen");
            }
        }

        if (!result.Succeeded)
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Blocked,
                result.Message ?? "The project checkout could not be synchronized.",
                time.GetUtcNow(),
                result.After,
                SupersededBranches: supersededBranches,
                BackupBranches: backupBranches,
                SupersededPullRequests: supersededPullRequests,
                Error: result.Blocker.ToString());
        }

        if (result.Outcome == ProjectSyncOutcome.NoRemote)
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.NoRemote,
                result.Message ?? "No remote-tracking default branch exists.",
                time.GetUtcNow(),
                result.After);
        }

        var branch = result.ActiveLocalBranches.FirstOrDefault()
                     ?? result.CreatedBranches.FirstOrDefault();
        var after = result.After;

        if (after.Ahead > 0)
        {
            if (branch is null)
            {
                return new ProjectSyncReport(
                    project.Id,
                    workerId,
                    ProjectSyncState.Failed,
                    "The local default is ahead of its remote but no auto-sync branch was produced.",
                    time.GetUtcNow(),
                    after,
                    Error: "MissingAutoSyncBranch");
            }

            if (after.HeadSha is null)
            {
                return new ProjectSyncReport(
                    project.Id,
                    workerId,
                    ProjectSyncState.Failed,
                    $"The default branch '{project.DefaultBranch}' has no HEAD commit to publish.",
                    time.GetUtcNow(),
                    after,
                    Branch: branch,
                    Error: "MissingHead");
            }

            var previous = state.Get(project.Id);
            if (previous is
                {
                    State: ProjectSyncState.Published,
                    Branch: { } previousBranch,
                    CommitSha: { } previousCommit,
                    PullRequestUrl: { Length: > 0 } previousUrl
                } &&
                string.Equals(previousBranch, branch, StringComparison.Ordinal) &&
                string.Equals(previousCommit, after.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                return previous with
                {
                    Message =
                        $"Already published '{branch}' at '{after.HeadSha[..Math.Min(12, after.HeadSha.Length)]}'; no new branch or pull request was created.",
                    OccurredAt = time.GetUtcNow(),
                    Checkout = after,
                    SupersededBranches = supersededBranches.Count > 0
                        ? supersededBranches
                        : previous.SupersededBranches,
                    BackupBranches = backupBranches.Count > 0
                        ? backupBranches
                        : previous.BackupBranches,
                    SupersededPullRequests = supersededPullRequests.Count > 0
                        ? supersededPullRequests
                        : previous.SupersededPullRequests,
                    PullRequestUrl = previousUrl
                };
            }

            var publish = await forge.PublishAsync(
                workerId,
                new WorkerAutoSyncPublishRequest(
                    WorkerProjectCheckoutService.ToRef(project),
                    branch,
                    project.DefaultBranch,
                    after.HeadSha,
                    $"chore: sync {project.DefaultBranch} from local dev",
                    PullRequestBody),
                cancellationToken);

            var publishState = supersededBranches.Count > 0
                ? ProjectSyncState.Superseded
                : ProjectSyncState.Published;

            return new ProjectSyncReport(
                project.Id,
                workerId,
                publishState,
                publish.CreatedPullRequest
                    ? $"Pushed '{branch}' and opened its auto-sync pull request."
                    : $"Pushed '{branch}' and reused its open auto-sync pull request.",
                time.GetUtcNow(),
                after,
                Branch: publish.Branch,
                CommitSha: after.HeadSha,
                PullRequestUrl: publish.PullRequestUrl,
                SupersededBranches: supersededBranches,
                BackupBranches: backupBranches,
                SupersededPullRequests: supersededPullRequests);
        }

        if (supersededBranches.Count > 0 || supersededPullRequests.Count > 0)
        {
            return new ProjectSyncReport(
                project.Id,
                workerId,
                ProjectSyncState.Superseded,
                result.Message ?? "Superseded a stale auto-sync pull request.",
                time.GetUtcNow(),
                after,
                SupersededBranches: supersededBranches,
                BackupBranches: backupBranches,
                SupersededPullRequests: supersededPullRequests);
        }

        return new ProjectSyncReport(
            project.Id,
            workerId,
            result.Outcome == ProjectSyncOutcome.Synchronized
                ? ProjectSyncState.Synchronized
                : ProjectSyncState.UpToDate,
            result.Message ?? "The project checkout is current.",
            time.GetUtcNow(),
            after);
    }

    private async Task<bool> IsProjectBusyAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var active = await db.Runs
            .AsNoTracking()
            .Where(run => ActiveRunStatuses.Contains(run.Status))
            .Join(
                db.TaskItems.AsNoTracking(),
                run => run.TaskId,
                task => task.Id,
                (_, task) => task.ProjectId)
            .AnyAsync(id => id == projectId, cancellationToken);

        if (active)
        {
            return true;
        }

        var inFlight = runCoordinator?.ActiveTaskIds;
        if (inFlight is { Count: > 0 })
        {
            var ids = inFlight.ToArray();
            return await db.TaskItems
                .AsNoTracking()
                .AnyAsync(
                    task => ids.Contains(task.Id) && task.ProjectId == projectId,
                    cancellationToken);
        }

        return false;
    }

    private static string BuildSupersedeReason(Project project) =>
        $"Superseded by AgentAtrium's platform auto-sync for '{project.DefaultBranch}'. " +
        "The stale head branch was backed up as an atrium-backup ref before this pull request was closed.";
}
