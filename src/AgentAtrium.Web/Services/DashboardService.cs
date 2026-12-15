using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The board read model. It never substitutes demo data: a database failure propagates to the
/// page (which keeps the last good snapshot and reports the failure), a cancellation propagates,
/// and a database without a project reads as <c>null</c> — an empty board, not a fake one.
/// </summary>
public sealed class DashboardService(
    IDbContextFactory<AtriumDbContext> factory,
    IOpenCodeClient openCode,
    SupervisorState supervisor,
    IOpenCodeLiveState? liveState = null,
    IWorkerOpenCodeLiveService? workerLive = null,
    IProjectAccess? access = null,
    ProjectSyncStateStore? syncState = null) : IDashboardService
{
    public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        GetSnapshotAsync(null, cancellationToken);

    public async Task<DashboardSnapshot?> GetSnapshotAsync(
        Guid? projectId,
        CancellationToken cancellationToken = default)
    {
        // Resolve the board and its active worker runs first. A worker run's live state comes
        // from that worker; the app container's idle OpenCode server must never answer for it.
        var (snapshot, activeWorkers) = await LoadFromDatabaseAsync(projectId, cancellationToken);

        if (snapshot is null)
        {
            return null;
        }

        if (activeWorkers.Count > 0)
        {
            return await ComposeWorkerSnapshotAsync(snapshot, activeWorkers, cancellationToken)
                .ConfigureAwait(false);
        }

        var health = await openCode.GetHealthAsync(cancellationToken);
        var sessions = health.IsOnline
            ? await openCode.GetActiveSessionsAsync(cancellationToken)
            : [];
        var live = liveState?.Snapshot();
        var liveSessions = live?.Sessions ?? [];

        // No worker owns an active run, so the server-local OpenCode is the honest source.
        return snapshot with
        {
            OpenCode = health,
            // The live projection is the primary count; the API count is only a fallback for
            // the window before the first event or when the projection is empty.
            SessionCount = liveSessions.Count > 0 ? liveSessions.Count : sessions.Count,
            LiveSessions = liveSessions,
            OpenCodeStreamConnected = live?.IsConnected ?? false,
            OpenCodeWorkerId = null,
            OpenCodeWorkerName = null,
            OpenCodeWorkerFetchedAt = null,
            OpenCodeWorkerStale = false,
            OpenCodeProbeDelayed = false,
            Supervisor = supervisor.Snapshot()
        };
    }

    /// <summary>
    /// Builds the OpenCode section from the workers that own the project's active runs. A worker
    /// that does not answer is reported as unreachable; its slot is never filled with the app's
    /// own OpenCode state.
    /// </summary>
    private async Task<DashboardSnapshot> ComposeWorkerSnapshotAsync(
        DashboardSnapshot snapshot,
        IReadOnlyList<ActiveWorker> activeWorkers,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkerLiveResult> results;
        if (workerLive is null)
        {
            var at = DateTimeOffset.UtcNow;
            results = activeWorkers
                .Select(worker => new WorkerLiveResult(
                    worker.Id,
                    worker.Name,
                    WorkerOpenCodeLive.Offline(
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.ProjectPanel.WorkerNotConfigured, worker.Name),
                        at),
                    Reachable: false))
                .ToArray();
        }
        else
        {
            var requests = activeWorkers
                .Select(worker => new WorkerLiveRequest(worker.Id, worker.Name))
                .ToArray();
            results = await workerLive.GetAsync(requests, cancellationToken).ConfigureAwait(false);
        }

        var sessions = new List<OpenCodeLiveSession>();
        foreach (var result in results)
        {
            var connected = result.Reachable && result.Live.IsOnline;
            foreach (var session in result.Live.Sessions ?? [])
            {
                sessions.Add(session with { Connected = connected });
            }
        }

        var online = results
            .Where(result => result.Reachable && result.Live.IsOnline)
            .ToArray();
        var version = online
            .Select(result => result.Live.Version)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var names = results
            .Select(result => result.WorkerName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // "Last seen" and "stale" must describe the same read. With more than one worker the
        // minimum across all reads can belong to a fresh worker while another worker is the one
        // whose refresh is still running, so the card would pair a fresh timestamp with the stale
        // flag. When a read is stale, show the oldest stale read (the weakest link in the merged
        // session list); otherwise the oldest read is the honest freshness of the projection.
        var staleReads = results
            .Where(result => result.Reachable && result.Stale)
            .ToArray();
        var lastSeen = staleReads.Length > 0
            ? staleReads.Min(result => result.Live.FetchedAt)
            : results.Count == 0
                ? (DateTimeOffset?)null
                : results.Min(result => result.Live.FetchedAt);

        return snapshot with
        {
            OpenCode = new OpenCodeHealth(
                online.Length > 0,
                version,
                DescribeWorkers(results)),
            SessionCount = sessions.Count,
            LiveSessions = sessions,
            OpenCodeStreamConnected = results.Count > 0 && online.Length == results.Count,
            OpenCodeWorkerId = results.Count == 1 ? results[0].WorkerId : null,
            OpenCodeWorkerName = names.Length == 0 ? null : string.Join(", ", names),
            OpenCodeWorkerFetchedAt = lastSeen,
            OpenCodeWorkerStale = staleReads.Length > 0,
            OpenCodeProbeDelayed = results.Any(result => result.Delayed),
            Supervisor = supervisor.Snapshot()
        };
    }

    private static string DescribeWorkers(IReadOnlyList<WorkerLiveResult> results)
    {
        var allLive = results.Count > 0 &&
                      results.All(result => result.Reachable && result.Live.IsOnline);
        if (allLive)
        {
            if (results.Count == 1)
            {
                var only = results[0];
                var sessionCount = only.Live.Sessions?.Count ?? 0;
                return sessionCount == 0
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.ProjectPanel.WorkerConnected, only.WorkerName)
                    : string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        UiText.ProjectPanel.WorkerConnectedSessions,
                        only.WorkerName,
                        sessionCount);
            }

            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                UiText.ProjectPanel.WorkersConnected,
                string.Join(", ", results.Select(result => $"'{result.WorkerName}'")));
        }

        return string.Join(
            " ",
            results.Select(result => !string.IsNullOrWhiteSpace(result.Live.Message)
                ? result.Live.Message
                : result.Reachable
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.ProjectPanel.WorkerOffline, result.WorkerName)
                    : string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.ProjectPanel.WorkerProbeNoAnswer, result.WorkerName)));
    }

    private static bool IsActiveRun(RunStatus status) =>
        status is RunStatus.Starting or RunStatus.Running or RunStatus.WaitingForApproval;

    private async Task<(DashboardSnapshot? Snapshot, IReadOnlyList<ActiveWorker> Workers)>
        LoadFromDatabaseAsync(
            Guid? projectId,
            CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var visibleProjectIds = await access.VisibleProjectIdsOrAllAsync(cancellationToken);
        if (visibleProjectIds is { Count: 0 })
        {
            return (null, []);
        }

        // The board default is always an active project. An archived project may still be the
        // oldest row, but it is read-only history and must not become the visible board. An
        // explicit selection may still open an archived project as read-only history.
        // The active boosts ride along with the project row (one command), so a board refresh
        // does not add a sixth read just to show temporary capacity.
        var project = projectId is { } selectedProjectId
            ? await db.Projects
                .AsNoTracking()
                .Include(p => p.TemporaryBoosts.Where(boost =>
                    boost.Status == TemporaryBoostStatus.Active))
                .SingleOrDefaultAsync(
                    p => p.Id == selectedProjectId &&
                         (visibleProjectIds == null || visibleProjectIds.Contains(p.Id)),
                    cancellationToken)
            : await db.Projects
                .AsNoTracking()
                .Include(p => p.TemporaryBoosts.Where(boost =>
                    boost.Status == TemporaryBoostStatus.Active))
                .Where(p => p.ArchivedAt == null)
                .Where(p => visibleProjectIds == null || visibleProjectIds.Contains(p.Id))
                .OrderBy(p => p.CreatedAt)
                .ThenBy(p => p.Id)
                .FirstOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return (null, []);
        }

        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => visibleProjectIds == null || visibleProjectIds.Contains(p.Id))
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Select(p => new ProjectSummary(p.Id, p.Name))
            .ToListAsync(cancellationToken);

        var activeAt = DateTimeOffset.UtcNow;
        var agents = await db.Agents
            .AsNoTracking()
            .Include(a => a.Role)
            .Where(a => a.ProjectId == project.Id
                && (a.TemporaryUntil == null || a.TemporaryUntil > activeAt)
                && (a.TemporaryBoostId == null
                    || a.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .OrderBy(a => a.DeskIndex)
            .ToListAsync(cancellationToken);

        // The team projection is one read group with the roster and the tasks: the board panel and
        // the office roster render this list and never query teams themselves.
        var teams = await db.Teams
            .AsNoTracking()
            .Where(team => team.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var teamsById = teams.ToDictionary(team => team.Id);
        var teamRoleRows = await db.Roles
            .AsNoTracking()
            .Where(role => role.TeamId != null && role.Team!.ProjectId == project.Id)
            .Select(role => new { role.Id, role.TeamId })
            .ToListAsync(cancellationToken);
        var roleTeamIds = teamRoleRows
            .Where(role => role.TeamId is not null)
            .ToDictionary(role => role.Id, role => role.TeamId!.Value);
        var retainedAgentCounts = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == project.Id
                && agent.TeamId != null
                && agent.TemporaryBoostId != null
                && ((agent.TemporaryUntil != null && agent.TemporaryUntil <= activeAt)
                    || agent.TemporaryBoost!.Status != TemporaryBoostStatus.Active))
            .GroupBy(agent => agent.TeamId!.Value)
            .Select(group => new { TeamId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.TeamId, row => row.Count, cancellationToken);

        // One query, one row per task. The newest run is selected in SQL with ORDER BY
        // (StartedAt DESC, Id DESC) LIMIT 1 per task, so the database never ships the run history
        // of the project to discard all but the last row in memory.
        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(t => t.ProjectId == project.Id)
            .Select(t => new
            {
                t.Id,
                t.Title,
                t.RoleId,
                RoleName = t.Role != null ? t.Role.Name : null,
                t.Status,
                t.Priority,
                t.StartedAt,
                t.Description,
                t.AcceptanceCriteria,
                t.CreatedAt,
                t.ParentTaskId,
                t.StopReason,
                t.StopDetail,
                t.RetryGuidance,
                t.RetryGuidanceActor,
                t.RetryGuidancePending,
                t.RetryGuidanceUpdatedAt,
                t.RetryGuidanceAppliedAt,
                t.Attempts,
                t.AgentAttempts,
                t.MaxAttempts,
                t.InfrastructureAttempts,
                t.Kind,
                t.SourceDesignStudyId,
                DesignStudyId = t.Kind == TaskKind.DesignStudy
                    ? (t.DesignStudy != null ? t.DesignStudy.Id : (Guid?)null)
                    : t.SourceDesignStudyId,
                DesignStudyTitle = t.Kind == TaskKind.DesignStudy
                    ? (t.DesignStudy != null ? t.DesignStudy.Title : null)
                    : (t.SourceDesignStudy != null ? t.SourceDesignStudy.Title : null),
                DesignStudyStatus = t.Kind == TaskKind.DesignStudy
                    ? (t.DesignStudy != null ? t.DesignStudy.Status : (DesignStudyStatus?)null)
                    : (t.SourceDesignStudy != null ? t.SourceDesignStudy.Status : (DesignStudyStatus?)null),
                AuditId = t.AuditReport != null ? t.AuditReport.Id : (Guid?)null,
                AuditStatus = t.AuditReport != null ? t.AuditReport.Status : (ProjectAuditStatus?)null,
                ParentTitle = t.ParentTask != null ? t.ParentTask.Title : null,
                LatestRun = t.Runs
                    .Where(r => r.Task.ProjectId == project.Id)
                    .OrderByDescending(r => r.StartedAt)
                    .ThenByDescending(r => r.Id)
                    .Select(r => new LatestRunRow(
                        r.Id,
                        r.Status,
                        r.Attempt,
                        r.FailureReason,
                        r.VerifyExitCode,
                        r.CommitSha,
                        r.BranchName,
                        r.CostUsd + r.ReviewCostUsd,
                        r.StartedAt,
                        r.EndedAt,
                        r.Agent.DisplayName,
                        r.Agent.Initials,
                        r.Agent.Color,
                        r.WorkerId,
                        r.Worker != null ? r.Worker.Name : null,
                        r.Approvals
                            .Where(a => a.Kind == ReviewSchema.ReviewKind)
                            .OrderByDescending(a => a.CreatedAt)
                            .ThenByDescending(a => a.Id)
                            .Select(a => new ApprovalRow(a.Id, a.PayloadJson, a.CreatedAt))
                            .FirstOrDefault(),
                        r.Approvals
                            .Where(a => a.Kind == ReviewSchema.DecisionKind)
                            .OrderByDescending(a => a.CreatedAt)
                            .ThenByDescending(a => a.Id)
                            .Select(a => new ApprovalRow(a.Id, a.PayloadJson, a.CreatedAt))
                            .FirstOrDefault()))
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        // Active boosts are first-class capacity evidence. The rows came with the project and the
        // per-task statuses came with the board read, so this projection adds no command.
        var taskStatuses = tasks.ToDictionary(task => task.Id, task => task.Status);
        var boostSummaries = project.TemporaryBoosts
            .Where(boost => boost.Status == TemporaryBoostStatus.Active
                && (boost.ExpiresAt == null || boost.ExpiresAt > activeAt))
            .OrderBy(boost => boost.CreatedAt)
            .ThenBy(boost => boost.Id)
            .Select(boost => new TemporaryBoostSummary(
                boost.Id,
                boost.Mode,
                boost.GrantedAgents,
                boost.ExpiresAt,
                boost.Mode == TemporaryBoostMode.TaskSet
                    ? boost.TaskSetTaskIds.Count(id =>
                        !taskStatuses.TryGetValue(id, out var status)
                        || status is not (WorkItemStatus.Done
                            or WorkItemStatus.Blocked
                            or WorkItemStatus.Cancelled))
                    : null,
                boost.Warning,
                boost.Mode == TemporaryBoostMode.TaskSet ? boost.TaskSetTaskIds.Count : 0))
            .ToArray();

        // Child progress is a separate grouped read so the board card can say "2/3 done" and
        // show that a collapsed goal has a step running, without shipping every child row or
        // inventing a count from the visible columns. Cancelled children are not progress.
        var childStats = await db.TaskItems
            .AsNoTracking()
            .Where(t => t.ProjectId == project.Id && t.ParentTaskId != null && t.Status != WorkItemStatus.Cancelled)
            .GroupBy(t => t.ParentTaskId!.Value)
            .Select(group => new
            {
                ParentId = group.Key,
                Total = group.Count(),
                Done = group.Count(child => child.Status == WorkItemStatus.Done),
                Running = group.Count(child => child.Status == WorkItemStatus.Running)
            })
            .ToDictionaryAsync(
                row => row.ParentId,
                row => (row.Total, row.Done, row.Running),
                cancellationToken);

        var taskStatusesNonTerminal = tasks
            .Where(task => task.Status is WorkItemStatus.Backlog
                or WorkItemStatus.Ready
                or WorkItemStatus.Running
                or WorkItemStatus.Review
                or WorkItemStatus.Blocked)
            .ToArray();
        var taskCountsByTeam = new Dictionary<Guid, int>();
        foreach (var task in taskStatusesNonTerminal)
        {
            if (task.RoleId is { } taskRoleId && roleTeamIds.TryGetValue(taskRoleId, out var taskTeamId))
            {
                taskCountsByTeam[taskTeamId] = taskCountsByTeam.GetValueOrDefault(taskTeamId) + 1;
            }
        }

        var agentCountsByTeam = agents
            .Where(agent => agent.TeamId is not null)
            .GroupBy(agent => agent.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        var busyAgentCountsByTeam = agents
            .Where(agent => agent.TeamId is not null && IsBusyState(agent.State))
            .GroupBy(agent => agent.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        var roleCountsByTeam = teamRoleRows
            .Where(role => role.TeamId is not null)
            .GroupBy(role => role.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());

        var teamCards = teams
            .OrderByDescending(team => team.IsDefault)
            .ThenBy(team => team.ArchivedAt is not null)
            .ThenBy(team => team.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(team => team.Id)
            .Select(team => new TeamCard(
                team.Id,
                team.Name,
                team.Slug,
                team.Color,
                team.Description,
                team.IsDefault,
                team.ArchivedAt is not null,
                agentCountsByTeam.GetValueOrDefault(team.Id),
                retainedAgentCounts.GetValueOrDefault(team.Id),
                busyAgentCountsByTeam.GetValueOrDefault(team.Id),
                roleCountsByTeam.GetValueOrDefault(team.Id),
                taskCountsByTeam.GetValueOrDefault(team.Id)))
            .ToArray();

        // A task belongs to the team of its team role. A shared-role task has no single team and
        // stays outside every team count, exactly like the settings card.
        Guid? TeamIdOfTask(Guid? roleId) =>
            roleId is { } id && roleTeamIds.TryGetValue(id, out var teamId) ? teamId : null;
        string? TeamNameOf(Guid? teamId) =>
            teamId is { } id && teamsById.TryGetValue(id, out var team) ? team.Name : null;
        string? TeamColorOf(Guid? teamId) =>
            teamId is { } id && teamsById.TryGetValue(id, out var team) ? team.Color : null;

        var agentCards = agents
            .Select(a => new AgentCard(
                a.Id,
                a.DisplayName,
                a.Role.Name,
                a.Initials,
                a.Color,
                a.State,
                a.CurrentTask,
                a.DeskIndex,
                a.StateChangedAt,
                a.CostToday,
                a.Avatar,
                AgentAvatars.RowFor(a.Avatar),
                a.TemporaryBoostId != null,
                a.TemporaryBoostId,
                a.TeamId,
                TeamNameOf(a.TeamId),
                TeamColorOf(a.TeamId),
                a.TeamId is { } archivedTeamId
                    && teamsById.TryGetValue(archivedTeamId, out var archivedTeam)
                    && archivedTeam.ArchivedAt is not null))
            .ToList();

        var taskCards = BoardOrdering.Sort(
            tasks.Select(t => new TaskCard(
                t.Id,
                t.Title,
                t.RoleName ?? "Unassigned",
                t.Status,
                t.Priority,
                t.LatestRun?.AgentName,
                t.LatestRun?.AgentInitials,
                t.LatestRun?.AgentColor,
                t.StartedAt,
                t.Description,
                t.CreatedAt,
                t.LatestRun is null
                    ? null
                    : new TaskRunEvidence(
                        t.LatestRun.Id,
                        t.LatestRun.Status,
                        t.LatestRun.Attempt,
                        t.LatestRun.FailureReason,
                        t.LatestRun.VerifyExitCode,
                        t.LatestRun.CommitSha,
                        t.LatestRun.BranchName,
                        t.LatestRun.CostUsd,
                        t.LatestRun.StartedAt,
                        t.LatestRun.EndedAt,
                        t.LatestRun.Review is null
                            ? null
                            : ReviewEvidence.FromPayload(
                                t.LatestRun.Review.Id,
                                t.LatestRun.Review.PayloadJson,
                                t.LatestRun.Review.CreatedAt),
                        t.LatestRun.Decision is null
                            ? null
                            : ReviewDecisionEvidence.FromPayload(
                                t.LatestRun.Decision.Id,
                                t.LatestRun.Decision.PayloadJson,
                                t.LatestRun.Decision.CreatedAt)),
                t.ParentTaskId,
                t.ParentTitle,
                childStats.TryGetValue(t.Id, out var child) ? child.Total : 0,
                childStats.TryGetValue(t.Id, out var childDone) ? childDone.Done : 0,
                childStats.TryGetValue(t.Id, out var childRunning) ? childRunning.Running : 0,
                t.AcceptanceCriteria,
                t.StopReason,
                t.StopDetail,
                t.RetryGuidance,
                t.RetryGuidanceActor,
                t.RetryGuidancePending,
                t.RetryGuidanceUpdatedAt,
                t.RetryGuidanceAppliedAt,
                t.Attempts,
                t.AgentAttempts,
                t.MaxAttempts,
                t.Kind,
                t.DesignStudyId,
                t.DesignStudyTitle,
                t.DesignStudyStatus,
                TeamIdOfTask(t.RoleId),
                TeamNameOf(TeamIdOfTask(t.RoleId)),
                TeamColorOf(TeamIdOfTask(t.RoleId)),
                t.AuditId,
                t.AuditStatus,
                t.InfrastructureAttempts)));

        var activeWorkers = tasks
            .Where(t => t.LatestRun is { } run &&
                        run.WorkerId is not null &&
                        IsActiveRun(run.Status))
            .GroupBy(t => t.LatestRun!.WorkerId!.Value)
            .Select(group => new ActiveWorker(
                group.Key,
                group.Select(t => t.LatestRun!.WorkerName)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
                    ?? "worker"))
            .ToArray();

        var projectAccess = access is null
            ? null
            : await access.CheckAsync(project.Id, ProjectCapability.Read, cancellationToken);
        var canManage = projectAccess?.IsAdmin ?? true;
        var canReview = projectAccess?.CanReview ?? true;
        var canSubmitTask = access is null ||
            (await access.CheckAsync(project.Id, ProjectCapability.SubmitTask, cancellationToken)).Allowed;

        // The durable row survives a process restart; the in-memory store is only a fast path.
        var syncReport = syncState?.Get(project.Id);
        if (syncReport is null)
        {
            var durable = await db.ProjectSyncStates
                .AsNoTracking()
                .SingleOrDefaultAsync(state => state.ProjectId == project.Id, cancellationToken);
            if (durable is not null)
            {
                syncReport = durable.ToReport();
                syncState?.Record(syncReport);
            }
        }

        return (new DashboardSnapshot(
            project.Id,
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            agentCards,
            taskCards,
            new OpenCodeHealth(false, null, UiText.ProjectPanel.OpenCodeNotQueried),
            0,
            supervisor.Snapshot(),
            projects,
            TemporaryBoosts: boostSummaries,
            CanManage: canManage,
            CanReview: canReview,
            ProjectSync: syncReport,
            CanSubmitTask: canSubmitTask,
            Teams: teamCards),
            activeWorkers);
    }

    /// <summary>An agent is busy when its persisted state says it is working, thinking or waiting.</summary>
    private static bool IsBusyState(AgentState state) =>
        state is AgentState.Working or AgentState.Thinking or AgentState.WaitingForApproval;

    /// <summary>
    /// The newest run columns for a task. The projection is resolved inside the per-task
    /// subquery, so the ids come back with the row instead of being matched in memory.
    /// </summary>
    private sealed record LatestRunRow(
        Guid Id,
        RunStatus Status,
        int Attempt,
        string? FailureReason,
        int? VerifyExitCode,
        string? CommitSha,
        string? BranchName,
        decimal CostUsd,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        string AgentName,
        string AgentInitials,
        string AgentColor,
        Guid? WorkerId = null,
        string? WorkerName = null,
        ApprovalRow? Review = null,
        ApprovalRow? Decision = null);

    /// <summary>One worker that owns an active run in the project.</summary>
    private sealed record ActiveWorker(Guid Id, string Name);

    /// <summary>Only the columns the read model needs from an approval payload.</summary>
    private sealed record ApprovalRow(Guid Id, string PayloadJson, DateTimeOffset CreatedAt);
}
