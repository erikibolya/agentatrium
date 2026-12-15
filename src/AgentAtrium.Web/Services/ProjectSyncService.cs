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
///
/// The project publish policy controls only when the auto-sync branch/PR is published. Local
/// review, reviewer gate, per-task verify and the autonomous merge into the local default branch
/// are never batched or altered by this service.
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

    private readonly SemaphoreSlim _gate = new(1, 1);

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

        await _gate.WaitAsync(cancellationToken);
        try
        {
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
                reports.Add(report);
            }

            return new ProjectSyncTickResult(now, reports);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Handles an explicit human Publish now action. The request is written durably before work
    /// begins, and the call is serialized with the hosted tick so two publishes cannot race. When
    /// the checkout is already up to date or an open auto-sync PR already covers the head the call
    /// is idempotent and creates no branch or PR. Returns null only when the project is missing.
    /// </summary>
    public async Task<ProjectSyncReport?> PublishNowAsync(
        Guid projectId,
        string actor = ProjectLoopActors.Human,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Project? project;
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                project = await db.Projects
                    .AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
            }

            if (project is null)
            {
                return null;
            }

            if (project.DefaultWorkerId is null)
            {
                var noWorker = new ProjectSyncReport(
                    project.Id,
                    null,
                    ProjectSyncState.NoWorker,
                    "The project has no assigned worker; the platform cannot publish its checkout.",
                    time.GetUtcNow(),
                    PublishPolicy: project.PublishPolicy);
                await PersistReportAsync(noWorker, cancellationToken);
                state.Record(noWorker);
                return noWorker;
            }

            if (lease is { IsOwner: false })
            {
                var passive = new ProjectSyncReport(
                    project.Id,
                    project.DefaultWorkerId,
                    ProjectSyncState.Disabled,
                    "This app instance is passive; publication waits for the active supervisor.",
                    time.GetUtcNow(),
                    PublishPolicy: project.PublishPolicy);
                await PersistReportAsync(passive, cancellationToken);
                state.Record(passive);
                return passive;
            }

            var requestedAt = time.GetUtcNow();
            var requestedBy = string.IsNullOrWhiteSpace(actor)
                ? ProjectLoopActors.Human
                : actor.Trim();
            await MarkManualPublishRequestedAsync(
                project.Id,
                project.PublishPolicy,
                requestedBy,
                requestedAt,
                cancellationToken);
            logger.LogInformation(
                "Publish now requested for project {ProjectId} by {Actor}.",
                project.Id,
                requestedBy);

            return await SyncProjectSafeAsync(project, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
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
        ProjectSyncReport report;
        try
        {
            report = await SyncProjectAsync(project, cancellationToken);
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
            var previous = await LoadStateRowAsync(project.Id, cancellationToken);
            report = new ProjectSyncReport(
                project.Id,
                project.DefaultWorkerId,
                ProjectSyncState.Failed,
                "Project checkout sync failed: " + ex.Message,
                time.GetUtcNow(),
                Error: ex.Message,
                PublishPolicy: project.PublishPolicy,
                PendingCommitCount: previous?.PendingCommitCount ?? 0,
                OldestPendingCommitAt: previous?.OldestPendingCommitAt,
                WaitingReason: "Synchronization failed; the next pass retries.",
                LastTrigger: previous?.LastTrigger,
                LastPublishAt: previous?.LastPublishAt,
                ManualPublishRequestedAt: previous?.ManualPublishRequestedAt,
                ManualPublishRequestedBy: previous?.ManualPublishRequestedBy,
                ManualPublishCompletedAt: previous?.ManualPublishCompletedAt);
        }

        await PersistReportAsync(report, cancellationToken);
        state.Record(report);
        return report;
    }

    private async Task<ProjectSyncReport> SyncProjectAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        var workerId = project.DefaultWorkerId!.Value;
        var at = time.GetUtcNow();
        var policy = project.PublishPolicy;
        var minCommits = PublishPolicyRules.NormalizeMinCommits(project.PublishBatchMinCommits);
        var maxAgeMinutes = PublishPolicyRules.NormalizeMaxAgeMinutes(project.PublishBatchMaxAgeMinutes);

        var previousRow = await LoadStateRowAsync(project.Id, cancellationToken);
        var previous = previousRow?.ToReport() ?? state.Get(project.Id);
        var manualRequested = previousRow?.ManualPublishRequestedAt is not null;

        ProjectSyncReport Make(
            ProjectSyncState reportState,
            string message,
            DateTimeOffset occurredAt,
            ProjectCheckoutStatus? checkoutStatus = null,
            string? branch = null,
            string? commitSha = null,
            string? pullRequestUrl = null,
            IReadOnlyList<string>? supersededBranches = null,
            IReadOnlyList<string>? backupBranches = null,
            IReadOnlyList<string>? supersededPullRequests = null,
            string? error = null,
            int? pendingCommitCount = null,
            DateTimeOffset? oldestPendingCommitAt = null,
            string? waitingReason = null,
            DateTimeOffset? nextTriggerAt = null,
            PublishBatchTrigger? trigger = null,
            bool completeManual = false)
        {
            var completedAt = completeManual && previousRow?.ManualPublishRequestedAt is not null
                ? occurredAt
                : previousRow?.ManualPublishCompletedAt;
            return new ProjectSyncReport(
                project.Id,
                workerId,
                reportState,
                message,
                occurredAt,
                checkoutStatus,
                branch,
                commitSha,
                pullRequestUrl,
                supersededBranches,
                backupBranches,
                supersededPullRequests,
                error,
                policy,
                pendingCommitCount ?? checkoutStatus?.Ahead ?? previous?.PendingCommitCount ?? 0,
                oldestPendingCommitAt
                    ?? checkoutStatus?.OldestUnpublishedCommitAt
                    ?? previous?.OldestPendingCommitAt,
                waitingReason,
                nextTriggerAt,
                trigger ?? previous?.LastTrigger,
                reportState is ProjectSyncState.Published or ProjectSyncState.Superseded
                    ? occurredAt
                    : previous?.LastPublishAt,
                completeManual ? null : previousRow?.ManualPublishRequestedAt,
                completeManual ? null : previousRow?.ManualPublishRequestedBy,
                completedAt);
        }

        if (maintenance?.ClaimsBlocked == true)
        {
            return Make(
                ProjectSyncState.Disabled,
                "A deployment drain is active; checkout synchronization is waiting.",
                at,
                waitingReason: "A deployment drain is active; publication is waiting.");
        }

        if (lease is { IsOwner: false })
        {
            return Make(
                ProjectSyncState.Disabled,
                "This app instance is passive; checkout synchronization waits for the active supervisor.",
                at,
                waitingReason: "This app instance is passive; publication waits for the active supervisor.");
        }

        var activity = await GetProjectActivityAsync(project.Id, cancellationToken);
        if (activity.Busy)
        {
            return Make(
                ProjectSyncState.Busy,
                "A run is in flight; checkout synchronization was skipped and the run was not touched.",
                at,
                waitingReason: "A run is in flight; checkout synchronization and publication were skipped.");
        }

        var before = await checkout.InspectAsync(project, workerId, cancellationToken);
        if (before.State is ProjectCheckoutState.RepositoryMissing
            or ProjectCheckoutState.WrongBranch
            or ProjectCheckoutState.DirtyCheckout)
        {
            return Make(
                ProjectSyncState.Blocked,
                before.Detail ?? $"The checkout is not a safe merge target ({before.State}).",
                time.GetUtcNow(),
                checkoutStatus: before,
                error: before.ReasonCode,
                waitingReason: "The checkout is not a safe merge target; publication is blocked.");
        }

        async Task<ProjectSyncReport> PublishFromSyncResultAsync(
            ProjectSyncResult result,
            PublishBatchTrigger trigger)
        {
            // The sync backs up every stale local branch before deleting it. Keep that evidence in
            // the report even when there is no remote PR to supersede.
            var supersededBranches = result.ReplacedBranches.ToList();
            var backupBranches = result.BackupBranches.ToList();
            var supersededPullRequests = new List<string>();

            if (result.OpenPullRequestBranches.Count > 0)
            {
                // The local default is already repaired, but a stale remote branch still owns an
                // open pull request. Back it up, close the PR and delete the branch, then run one
                // more sync so a fresh auto-sync branch exists for the replacement PR. This path
                // is only reached at a publish boundary (Stable or a Rapid batch trigger/manual).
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
                    return Make(
                        ProjectSyncState.Failed,
                        "The stale auto-sync pull request could not be superseded: " +
                        string.Join(", ", result.OpenPullRequestBranches),
                        time.GetUtcNow(),
                        checkoutStatus: result.After,
                        supersededBranches: supersededBranches,
                        backupBranches: backupBranches,
                        supersededPullRequests: supersededPullRequests,
                        error: "AutoSyncPullRequestOpen",
                        waitingReason: "The stale auto-sync pull request could not be superseded.");
                }
            }

            if (!result.Succeeded)
            {
                return Make(
                    ProjectSyncState.Blocked,
                    result.Message ?? "The project checkout could not be synchronized.",
                    time.GetUtcNow(),
                    checkoutStatus: result.After,
                    supersededBranches: supersededBranches,
                    backupBranches: backupBranches,
                    supersededPullRequests: supersededPullRequests,
                    error: result.Blocker.ToString(),
                    waitingReason: "The checkout could not be synchronized; publication is blocked.");
            }

            if (result.Outcome == ProjectSyncOutcome.NoRemote)
            {
                return Make(
                    ProjectSyncState.NoRemote,
                    result.Message ?? "No remote-tracking default branch exists.",
                    time.GetUtcNow(),
                    checkoutStatus: result.After);
            }

            var branch = result.ActiveLocalBranches.FirstOrDefault()
                         ?? result.CreatedBranches.FirstOrDefault();
            var after = result.After;

            if (after.Ahead > 0)
            {
                if (branch is null)
                {
                    return Make(
                        ProjectSyncState.Failed,
                        "The local default is ahead of its remote but no auto-sync branch was produced.",
                        time.GetUtcNow(),
                        checkoutStatus: after,
                        error: "MissingAutoSyncBranch");
                }

                if (after.HeadSha is null)
                {
                    return Make(
                        ProjectSyncState.Failed,
                        $"The default branch '{project.DefaultBranch}' has no HEAD commit to publish.",
                        time.GetUtcNow(),
                        checkoutStatus: after,
                        branch: branch,
                        error: "MissingHead");
                }

                if (IsOpenPullRequestAtBranchAndHead(previous, branch, after.HeadSha))
                {
                    return Make(
                        previous!.State,
                        $"Already published '{branch}' at '{after.HeadSha[..Math.Min(12, after.HeadSha.Length)]}'; no new branch or pull request was created.",
                        time.GetUtcNow(),
                        checkoutStatus: after,
                        branch: previous.Branch,
                        commitSha: after.HeadSha,
                        pullRequestUrl: previous.PullRequestUrl,
                        supersededBranches: supersededBranches.Count > 0
                            ? supersededBranches
                            : previous.SupersededBranches,
                        backupBranches: backupBranches.Count > 0
                            ? backupBranches
                            : previous.BackupBranches,
                        supersededPullRequests: supersededPullRequests.Count > 0
                            ? supersededPullRequests
                            : previous.SupersededPullRequests,
                        pendingCommitCount: after.Ahead,
                        oldestPendingCommitAt: after.OldestUnpublishedCommitAt,
                        waitingReason: "Open auto-sync pull request is waiting for CI and merge.",
                        trigger: trigger,
                        completeManual: true);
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

                return Make(
                    publishState,
                    publish.CreatedPullRequest
                        ? $"Pushed '{branch}' and opened its auto-sync pull request."
                        : $"Pushed '{branch}' and reused its open auto-sync pull request.",
                    time.GetUtcNow(),
                    checkoutStatus: after,
                    branch: publish.Branch,
                    commitSha: after.HeadSha,
                    pullRequestUrl: publish.PullRequestUrl,
                    supersededBranches: supersededBranches,
                    backupBranches: backupBranches,
                    supersededPullRequests: supersededPullRequests,
                    pendingCommitCount: after.Ahead,
                    oldestPendingCommitAt: after.OldestUnpublishedCommitAt,
                    waitingReason: "Published in the open auto-sync pull request; waiting for CI and merge.",
                    trigger: trigger,
                    completeManual: true);
            }

            if (supersededBranches.Count > 0 || supersededPullRequests.Count > 0)
            {
                return Make(
                    ProjectSyncState.Superseded,
                    result.Message ?? "Superseded a stale auto-sync pull request.",
                    time.GetUtcNow(),
                    checkoutStatus: after,
                    supersededBranches: supersededBranches,
                    backupBranches: backupBranches,
                    supersededPullRequests: supersededPullRequests,
                    trigger: trigger,
                    completeManual: true);
            }

            return Make(
                result.Outcome == ProjectSyncOutcome.Synchronized
                    ? ProjectSyncState.Synchronized
                    : ProjectSyncState.UpToDate,
                result.Message ?? "The project checkout is current.",
                time.GetUtcNow(),
                checkoutStatus: after,
                trigger: trigger,
                completeManual: true);
        }

        if (policy == PublishPolicy.Rapid)
        {
            // Rapid mode still fetches and reconciles the local default with its remote, but it
            // never touches or replaces an auto-sync branch on a non-publish tick. That keeps an
            // open PR alive while new reviewed commits accumulate on the local default.
            var rapid = await checkout.SynchronizeAsync(
                project,
                replaceStaleAutoSyncBranches: false,
                workerId,
                cancellationToken);
            var supersededBranches = rapid.ReplacedBranches.ToList();
            var backupBranches = rapid.BackupBranches.ToList();

            if (!rapid.Succeeded)
            {
                return Make(
                    ProjectSyncState.Blocked,
                    rapid.Message ?? "The project checkout could not be synchronized.",
                    time.GetUtcNow(),
                    checkoutStatus: rapid.After,
                    supersededBranches: supersededBranches,
                    backupBranches: backupBranches,
                    error: rapid.Blocker.ToString(),
                    waitingReason: "The checkout could not be synchronized; publication is blocked.");
            }

            if (rapid.Outcome == ProjectSyncOutcome.NoRemote)
            {
                return Make(
                    ProjectSyncState.NoRemote,
                    rapid.Message ?? "No remote-tracking default branch exists.",
                    time.GetUtcNow(),
                    checkoutStatus: rapid.After);
            }

            var after = rapid.After;
            var openPrCommit = previous is
                {
                    PullRequestUrl: { Length: > 0 },
                    CommitSha: { Length: > 0 }
                }
                ? previous.CommitSha
                : null;

            if (after.Ahead <= 0)
            {
                return Make(
                    rapid.Outcome == ProjectSyncOutcome.Synchronized
                        ? ProjectSyncState.Synchronized
                        : ProjectSyncState.UpToDate,
                    rapid.Message ?? "The project checkout is current.",
                    time.GetUtcNow(),
                    checkoutStatus: after,
                    trigger: null,
                    completeManual: true);
            }

            if (openPrCommit is not null &&
                string.Equals(openPrCommit, after.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                var openPrevious = previous!;
                var openHeadSha = after.HeadSha!;
                var sameHeadState = openPrevious.State == ProjectSyncState.Superseded
                    ? ProjectSyncState.Superseded
                    : ProjectSyncState.Published;
                return Make(
                    sameHeadState,
                    $"Already published '{openPrevious.Branch ?? "auto-sync"}' at '{openHeadSha[..Math.Min(12, openHeadSha.Length)]}'; the open auto-sync pull request already covers this head.",
                    time.GetUtcNow(),
                    checkoutStatus: after,
                    branch: openPrevious.Branch,
                    commitSha: after.HeadSha,
                    pullRequestUrl: openPrevious.PullRequestUrl,
                    pendingCommitCount: after.Ahead,
                    oldestPendingCommitAt: after.OldestUnpublishedCommitAt,
                    waitingReason: "Open auto-sync pull request is waiting for CI and merge.",
                    trigger: null,
                    completeManual: true);
            }

            // Pending batch = commits after the open PR head when git supplied the unpublished
            // list; without that evidence (a test double) fall back to the whole ahead count.
            var pendingCount = after.Ahead;
            DateTimeOffset? oldestPending = after.OldestUnpublishedCommitAt;
            var clearOpenPullRequest = false;
            if (openPrCommit is not null && after.UnpublishedCommits is { Count: > 0 } commits)
            {
                var openIndex = -1;
                for (var index = 0; index < commits.Count; index++)
                {
                    if (string.Equals(commits[index].Sha, openPrCommit, StringComparison.OrdinalIgnoreCase))
                    {
                        openIndex = index;
                        break;
                    }
                }

                if (openIndex < 0)
                {
                    // The published commit is already in the remote default (PR merged) or no
                    // longer in the range; do not keep linking the old PR as the active batch.
                    clearOpenPullRequest = true;
                }
                else
                {
                    var remaining = commits.Count - openIndex - 1;
                    pendingCount = remaining;
                    oldestPending = remaining > 0 ? commits[openIndex + 1].CommittedAt : null;
                }
            }

            var idle = activity.ReadyCount == 0;
            var decision = PublishBatchPolicy.Decide(
                PublishPolicy.Rapid,
                minCommits,
                maxAgeMinutes,
                pendingCount,
                oldestPending,
                idle,
                manualRequested,
                time.GetUtcNow());

            if (!decision.ShouldPublish)
            {
                return Make(
                    ProjectSyncState.Batching,
                    decision.Reason,
                    time.GetUtcNow(),
                    checkoutStatus: after,
                    branch: clearOpenPullRequest ? null : previous?.Branch,
                    commitSha: clearOpenPullRequest ? null : previous?.CommitSha,
                    pullRequestUrl: clearOpenPullRequest ? null : previous?.PullRequestUrl,
                    pendingCommitCount: pendingCount,
                    oldestPendingCommitAt: oldestPending,
                    waitingReason: decision.Reason,
                    nextTriggerAt: decision.NextTriggerAt);
            }

            // A batch trigger fired: run the normal replace/supersede/publish path at this
            // boundary only. A stale open PR is backed up and closed here, never per task.
            var boundary = await checkout.SynchronizeAsync(
                project,
                replaceStaleAutoSyncBranches: true,
                workerId,
                cancellationToken);
            return await PublishFromSyncResultAsync(boundary, decision.Trigger);
        }

        var result = await checkout.SynchronizeAsync(
            project,
            replaceStaleAutoSyncBranches: true,
            workerId,
            cancellationToken);
        return await PublishFromSyncResultAsync(result, PublishBatchTrigger.StableAhead);
    }

    private static bool IsOpenPullRequestAtBranchAndHead(
        ProjectSyncReport? previous,
        string branch,
        string headSha) =>
        previous is
        {
            State: ProjectSyncState.Published or ProjectSyncState.Superseded,
            Branch: { Length: > 0 } previousBranch,
            CommitSha: { Length: > 0 } previousCommit,
            PullRequestUrl: { Length: > 0 }
        } &&
        string.Equals(previousBranch, branch, StringComparison.Ordinal) &&
        string.Equals(previousCommit, headSha, StringComparison.OrdinalIgnoreCase);

    private async Task<(bool Busy, int ReadyCount)> GetProjectActivityAsync(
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

        if (!active)
        {
            var inFlight = runCoordinator?.ActiveTaskIds;
            if (inFlight is { Count: > 0 })
            {
                var ids = inFlight.ToArray();
                active = await db.TaskItems
                    .AsNoTracking()
                    .AnyAsync(
                        task => ids.Contains(task.Id) && task.ProjectId == projectId,
                        cancellationToken);
            }
        }

        var readyCount = await db.TaskItems
            .AsNoTracking()
            .CountAsync(
                task => task.ProjectId == projectId && task.Status == WorkItemStatus.Ready,
                cancellationToken);
        return (active, readyCount);
    }

    private async Task<ProjectSyncStateRecord?> LoadStateRowAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectSyncStates
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.ProjectId == projectId, cancellationToken);
    }

    private async Task MarkManualPublishRequestedAsync(
        Guid projectId,
        PublishPolicy policy,
        string actor,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.ProjectSyncStates
            .SingleOrDefaultAsync(state => state.ProjectId == projectId, cancellationToken);
        if (row is null)
        {
            row = new ProjectSyncStateRecord
            {
                ProjectId = projectId,
                State = ProjectSyncState.Idle,
                Message = string.Empty,
                OccurredAt = requestedAt,
                UpdatedAt = requestedAt
            };
            db.ProjectSyncStates.Add(row);
        }

        row.PublishPolicy = policy;
        row.ManualPublishRequestedAt = requestedAt;
        row.ManualPublishRequestedBy = actor;
        row.ManualPublishCompletedAt = null;
        row.UpdatedAt = requestedAt;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistReportAsync(
        ProjectSyncReport report,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.ProjectSyncStates
            .SingleOrDefaultAsync(state => state.ProjectId == report.ProjectId, cancellationToken);
        if (row is null)
        {
            row = new ProjectSyncStateRecord { ProjectId = report.ProjectId };
            db.ProjectSyncStates.Add(row);
        }

        row.Apply(report);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string BuildSupersedeReason(Project project) =>
        $"Superseded by AgentAtrium's platform auto-sync for '{project.DefaultBranch}'. " +
        "The stale head branch was backed up as an atrium-backup ref before this pull request was closed.";
}
