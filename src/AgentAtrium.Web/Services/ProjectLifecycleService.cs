using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The human-only project lifecycle: archive, restore and permanent delete.
/// </summary>
/// <remarks>
/// <para>
/// Archive is reversible and keeps every task, run, agent, approval, worktree, branch, evidence
/// and intake artifact. Delete is permanent: it stops the loop, interrupts recorded OpenCode
/// sessions, fails pending worker commands for the project, and removes the project's rows
/// child-first in one transaction. Only after that transaction commits does it remove the
/// recorded workspace artifacts, so a failed transaction never leaves files deleted for a project
/// that still exists. The repository checkout is never a delete target.
/// </para>
/// <para>
/// Both destructive actions stop the loop before the authoritative check and then re-validate
/// under row locks inside the transaction: the active <c>Projects</c> rows for the last-active
/// rule, the loop row for the stop, and the project's <c>TaskItems</c> rows so a supervisor claim
/// that uses <c>FOR UPDATE SKIP LOCKED</c> cannot start work between the check and the delete.
/// Any state that is not provably Stopped or idle is a typed conflict, never an optimistic
/// success.
/// </para>
/// <para>
/// Every method rejects an actor other than <see cref="ProjectLifecycleActors.Human"/> before it
/// reads or writes project state. There is no API surface and no agent path to these methods.
/// </para>
/// </remarks>
public sealed class ProjectLifecycleService(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    IWorktreeService worktrees,
    IOpenCodeClient openCodeClient,
    IOpenCodeRunApi openCodeRunApi,
    SupervisorSignal signal,
    SupervisorEvents events,
    TimeProvider time,
    ILogger<ProjectLifecycleService> logger,
    IProjectAccess? access = null) : IProjectLifecycleService
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    // Terminal receipts that carry data belonging to the deleted project. The full payload travels
    // in PayloadJson; the result of a capture is compacted to a summary by the command service, but
    // project deletion must still remove the transport receipt and any intake attachment bytes.
    private static readonly string[] DataBearingWorkerCommandKinds =
    [
        WorkerCommandKinds.FileWrite,
        WorkerCommandKinds.FilePrepareEvidence,
        WorkerCommandKinds.FileCaptureEvidence
    ];

    private const string HumanOnlyMessage =
        "Project archive and delete are human-only actions. No change was made.";

    private const string AdminOnlyMessage =
        "Project archive, restore and delete are administrator-only actions. No change was made.";

    private const int LoopStopAttempts = 3;

    /// <summary>
    /// Archives a project: refuses when it is the only non-archived project, stops a Running or
    /// Paused loop as a human, and stamps <see cref="Project.ArchivedAt"/>. No task, run, approval,
    /// agent or workspace artifact is changed.
    /// </summary>
    public async Task<ProjectArchiveResult> ArchiveAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!IsHuman(actor))
        {
            return ProjectArchiveResult.Failure(ProjectLifecycleError.HumanOnly, HumanOnlyMessage);
        }

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return ProjectArchiveResult.Failure(ProjectLifecycleError.AdminOnly, AdminOnlyMessage);
        }

        var now = time.GetUtcNow();

        // Fast preflight outside the write transaction: refuse a missing or already archived
        // project and the only-active-project case without touching the loop at all. The same
        // rules are re-validated under the project lock below, where a concurrent archive can no
        // longer invalidate them.
        await using (var preflight = await factory.CreateDbContextAsync(cancellationToken))
        {
            var activeIds = await preflight.Projects
                .AsNoTracking()
                .Where(project => project.ArchivedAt == null)
                .Select(project => project.Id)
                .ToListAsync(cancellationToken);

            if (!activeIds.Contains(projectId))
            {
                var exists = await preflight.Projects
                    .AsNoTracking()
                    .AnyAsync(project => project.Id == projectId, cancellationToken);

                return exists
                    ? ProjectArchiveResult.Failure(
                        ProjectLifecycleError.AlreadyArchived,
                        "The project is already archived.")
                    : ProjectArchiveResult.Failure(
                        ProjectLifecycleError.ProjectNotFound,
                        $"No project exists with id {projectId}.");
            }

            if (activeIds.Count <= 1)
            {
                return ProjectArchiveResult.Failure(
                    ProjectLifecycleError.LastActiveProject,
                    "This is the only non-archived project; at least one project must stay active. Delete it with a replacement instead.");
            }
        }

        // Stop the loop before the archive marker commits. An archive is only successful when the
        // durable loop row is actually Stopped, so a failure or conflict here refuses the archive
        // instead of returning success with a Running loop. The stop runs before the project row
        // lock because creating a missing loop row takes a key-share lock on that project.
        try
        {
            var stopped = await EnsureLoopStoppedAsync(
                projectId,
                "Project archived by human.",
                now,
                cancellationToken);

            if (stopped is null || stopped.Status != LoopStatus.Stopped)
            {
                return ProjectArchiveResult.Failure(
                    ProjectLifecycleError.Conflict,
                    "The project loop changed while it was being stopped, so nothing was archived. Reload and try again.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "Project {ProjectId} could not be archived because its loop could not be stopped.",
                projectId);

            return ProjectArchiveResult.Failure(
                ProjectLifecycleError.Conflict,
                "The project loop could not be stopped, so nothing was archived. Retry once the supervisor is reachable.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            // Lock every still-active project row first. Two concurrent archives cannot both see
            // "another active project" and then archive the last two rows.
            var active = await db.Projects
                .FromSqlRaw("SELECT * FROM \"Projects\" WHERE \"ArchivedAt\" IS NULL ORDER BY \"Id\" FOR UPDATE")
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            var target = active.FirstOrDefault(project => project.Id == projectId);
            if (target is null)
            {
                var stored = await db.Projects
                    .AsNoTracking()
                    .Where(project => project.Id == projectId)
                    .Select(project => new { project.Id, project.ArchivedAt })
                    .FirstOrDefaultAsync(cancellationToken);

                await transaction.RollbackAsync(cancellationToken);

                return stored is null
                    ? new ArchiveTransaction(
                        ProjectLifecycleError.ProjectNotFound,
                        $"No project exists with id {projectId}.",
                        null,
                        null)
                    : new ArchiveTransaction(
                        ProjectLifecycleError.AlreadyArchived,
                        "The project is already archived.",
                        null,
                        null);
            }

            if (active.Count <= 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ArchiveTransaction(
                    ProjectLifecycleError.LastActiveProject,
                    "This is the only non-archived project; at least one project must stay active. Nothing was archived.",
                    null,
                    null);
            }

            // The loop was stopped before this transaction; lock the row and re-check that the
            // stop survived a concurrent human Start. Holding the row lock until commit means
            // another actor can never observe an archived project with a Running loop from inside
            // this window.
            var loop = (await db.ProjectLoops
                    .FromSqlInterpolated($"SELECT * FROM \"ProjectLoops\" WHERE \"ProjectId\" = {projectId} FOR UPDATE")
                    .AsNoTracking()
                    .ToListAsync(cancellationToken))
                .FirstOrDefault();

            if (loop is null || loop.Status != LoopStatus.Stopped)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ArchiveTransaction(
                    ProjectLifecycleError.Conflict,
                    "The project loop was started while it was being archived, so nothing was archived. Reload and try again.",
                    null,
                    null);
            }

            var affected = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "Projects"
                SET "ArchivedAt" = {now}
                WHERE "Id" = {projectId}
                  AND "ArchivedAt" IS NULL
                """,
                cancellationToken);

            if (affected != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ArchiveTransaction(
                    ProjectLifecycleError.Conflict,
                    "The project changed while it was being archived. Reload and try again.",
                    null,
                    null);
            }

            var counts = await CountArtifactsAsync(db, target, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ArchiveTransaction(ProjectLifecycleError.None, null, counts, now);
        });

        if (outcome.Error != ProjectLifecycleError.None)
        {
            return ProjectArchiveResult.Failure(outcome.Error, outcome.Message!);
        }

        signal.Signal();
        events.NotifyChanged();

        logger.LogInformation(
            "Project {ProjectId} archived by {Actor} with {TaskCount} tasks and {RunCount} runs retained.",
            projectId,
            actor,
            outcome.Counts!.Tasks,
            outcome.Counts.Runs);

        return ProjectArchiveResult.Success(outcome.Counts!, outcome.ArchivedAt!.Value);
    }

    /// <summary>
    /// Restores an archived project. The loop stays Stopped until a human presses Start; no task,
    /// run, approval, agent or workspace artifact is changed.
    /// </summary>
    public async Task<ProjectRestoreResult> RestoreAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!IsHuman(actor))
        {
            return ProjectRestoreResult.Failure(ProjectLifecycleError.HumanOnly, HumanOnlyMessage);
        }

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return ProjectRestoreResult.Failure(ProjectLifecycleError.AdminOnly, AdminOnlyMessage);
        }

        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(candidate => candidate.Id == projectId)
            .Select(candidate => new { candidate.Id, candidate.ArchivedAt })
            .FirstOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return ProjectRestoreResult.Failure(
                ProjectLifecycleError.ProjectNotFound,
                $"No project exists with id {projectId}.");
        }

        if (project.ArchivedAt is null)
        {
            return ProjectRestoreResult.Failure(
                ProjectLifecycleError.NotArchived,
                "The project is not archived.");
        }

        var affected = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "Projects"
            SET "ArchivedAt" = NULL
            WHERE "Id" = {projectId}
              AND "ArchivedAt" IS NOT NULL
            """,
            cancellationToken);

        if (affected != 1)
        {
            return ProjectRestoreResult.Failure(
                ProjectLifecycleError.Conflict,
                "The project changed while it was being restored. Reload and try again.");
        }

        signal.Signal();
        events.NotifyChanged();

        logger.LogInformation("Project {ProjectId} restored by {Actor}; the loop remains stopped.", projectId, actor);

        return ProjectRestoreResult.Success(now);
    }

    /// <summary>
    /// Permanently deletes a project after the exact project name is confirmed.
    /// </summary>
    /// <param name="confirmation">The project name typed by the human, compared exactly after trimming.</param>
    /// <param name="replacementProjectId">
    /// Required when the target is the last non-archived project. The replacement must be a
    /// different existing project; an archived replacement is restored in the same transaction.
    /// </param>
    /// <param name="cleanupOptions">
    /// Defaults to <see cref="ProjectCleanupOptions.Default"/>. A live run, lease or session is a
    /// typed refusal unless <see cref="ProjectCleanupOptions.CleanupActiveWork"/> is explicitly set.
    /// </param>
    public async Task<ProjectDeleteResult> DeleteAsync(
        Guid projectId,
        string actor,
        string confirmation,
        Guid? replacementProjectId = null,
        ProjectCleanupOptions? cleanupOptions = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsHuman(actor))
        {
            return ProjectDeleteResult.Failure(ProjectLifecycleError.HumanOnly, HumanOnlyMessage);
        }

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return ProjectDeleteResult.Failure(ProjectLifecycleError.AdminOnly, AdminOnlyMessage);
        }

        var cleanup = cleanupOptions ?? ProjectCleanupOptions.Default;
        var now = time.GetUtcNow();

        Project project;
        Project? replacement;
        ProjectArtifactCounts counts;
        var runs = new List<RunArtifact>();
        var taskIds = new List<Guid>();
        var recordedSessions = new List<string>();
        var activeSessions = new List<OpenCodeSessionInfo>();

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var storedProject = await db.Projects
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.Id == projectId, cancellationToken);

            if (storedProject is null)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.ProjectNotFound,
                    $"No project exists with id {projectId}.");
            }

            project = storedProject;

            if (!string.Equals(confirmation.Trim(), project.Name, StringComparison.Ordinal))
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.NameMismatch,
                    $"The project name does not match \"{project.Name}\". Nothing was deleted.");
            }

            var otherActive = await db.Projects
                .AsNoTracking()
                .CountAsync(candidate => candidate.Id != projectId && candidate.ArchivedAt == null, cancellationToken);
            var isLastActive = project.ArchivedAt is null && otherActive == 0;

            replacement = null;
            if (replacementProjectId is { } replacementId)
            {
                if (replacementId == projectId)
                {
                    return ProjectDeleteResult.Failure(
                        ProjectLifecycleError.ReplacementInvalid,
                        "The replacement project must be a different project.");
                }

                if (!isLastActive)
                {
                    // A replacement is only meaningful when the target is the last non-archived
                    // project. Accepting one here could silently unarchive an unrelated project.
                    return ProjectDeleteResult.Failure(
                        ProjectLifecycleError.ReplacementInvalid,
                        "This is not the last non-archived project, so a replacement is not allowed. Nothing was deleted.");
                }

                replacement = await db.Projects
                    .AsNoTracking()
                    .SingleOrDefaultAsync(candidate => candidate.Id == replacementId, cancellationToken);

                if (replacement is null)
                {
                    return ProjectDeleteResult.Failure(
                        ProjectLifecycleError.ReplacementInvalid,
                        $"No replacement project exists with id {replacementId}.");
                }
            }
            else if (isLastActive)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.ReplacementRequired,
                    "This is the last non-archived project. Choose a replacement project before deleting it.");
            }
        }

        // Stop the loop first, as the durable action a human would take, before any active-work
        // refusal or delete decision. The authoritative active-work check runs again below, inside
        // the delete transaction, after the project's task rows are locked.
        try
        {
            var stopped = await EnsureLoopStoppedAsync(
                projectId,
                "Project deleted by human.",
                now,
                cancellationToken);

            if (stopped is null || stopped.Status != LoopStatus.Stopped)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.Conflict,
                    "The project loop changed while it was being stopped. Nothing was deleted; reload and try again.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "Project {ProjectId} could not be deleted because its loop could not be stopped.",
                projectId);

            return ProjectDeleteResult.Failure(
                ProjectLifecycleError.Conflict,
                "The project loop could not be stopped, so nothing was deleted. Retry once the supervisor is reachable.");
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var activeRuns = await db.Runs
                .AsNoTracking()
                .Where(run => run.Task.ProjectId == projectId && ActiveRunStatuses.Contains(run.Status))
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .Select(run => new ActiveRunArtifact(
                    run.Id,
                    run.Status,
                    run.Task.Title,
                    run.OpenCodeSessionId))
                .ToListAsync(cancellationToken);

            var liveLease = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.ProjectId == projectId
                    && task.Status == WorkItemStatus.Running
                    && task.LeaseOwner != null
                    && task.LeaseUntil != null
                    && task.LeaseUntil > now)
                .OrderBy(task => task.LeaseUntil)
                .ThenBy(task => task.Id)
                .Select(task => new { task.Title, task.LeaseUntil })
                .FirstOrDefaultAsync(cancellationToken);

            if (activeRuns.Count > 0 && !cleanup.CleanupActiveWork)
            {
                var first = activeRuns[0];
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.ActiveRun,
                    $"Run {ShortId(first.Id)} is {first.Status} for \"{first.Title}\". Stop the run and wait until it ends before deleting the project.");
            }

            if (liveLease is not null && !cleanup.CleanupActiveWork)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.LiveLease,
                    $"The supervisor holds a live lease on \"{liveLease.Title}\" until {liveLease.LeaseUntil:O}. Stop the loop or wait for the lease to expire before deleting the project.");
            }

            recordedSessions = await db.Runs
                .AsNoTracking()
                .Where(run => run.Task.ProjectId == projectId
                    && run.OpenCodeSessionId != null
                    && run.OpenCodeSessionId != string.Empty)
                .Select(run => run.OpenCodeSessionId!)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (recordedSessions.Count > 0)
            {
                try
                {
                    var reported = await openCodeClient.GetActiveSessionsAsync(cancellationToken);
                    activeSessions = reported
                        .Where(session => recordedSessions.Contains(session.Id, StringComparer.Ordinal))
                        .ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!cleanup.CleanupActiveWork)
                    {
                        logger.LogWarning(ex, "OpenCode could not be queried before deleting project {ProjectId}.", projectId);
                        return ProjectDeleteResult.Failure(
                            ProjectLifecycleError.OpenCodeUnreachable,
                            "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the connection and try again.");
                    }

                    logger.LogWarning(ex, "OpenCode could not be queried before deleting project {ProjectId}; cleanup was explicitly selected.", projectId);
                }
            }

            if (activeSessions.Count > 0 && !cleanup.CleanupActiveWork)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.ActiveSession,
                    $"OpenCode reports session {activeSessions[0].Id} as active. Interrupt it and wait until it is idle before deleting the project.");
            }

            runs = await db.Runs
                .AsNoTracking()
                .Where(run => run.Task.ProjectId == projectId)
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .Select(run => new RunArtifact(
                    run.Id,
                    run.WorktreePath,
                    run.BranchName,
                    run.OpenCodeSessionId,
                    run.WorkerId))
                .ToListAsync(cancellationToken);

            taskIds = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.ProjectId == projectId)
                .Select(task => task.Id)
                .ToListAsync(cancellationToken);

            counts = await CountArtifactsAsync(db, project, cancellationToken);
        }

        // Validate every server-owned path before any filesystem change. A foreign or escaping path
        // is a typed refusal, never a best-effort delete. Worker-owned paths are validated by the
        // worker's own git.remove because their paths are local to that worker.
        if (!TryValidateWorktreePaths(project, runs, out var pathError))
        {
            return ProjectDeleteResult.Failure(ProjectLifecycleError.InvalidWorktreePath, pathError!);
        }

        var runsToRemove = new List<RunArtifact>();
        var taskIdsToRemove = new List<Guid>();
        var removedCounts = counts;
        Project? removedProject = null;
        Guid? restoredReplacementId = null;

        // Rows first, then workspace files. If the row transaction fails, no worktree, branch,
        // evidence folder or intake folder has been touched, so the refusal is honest.
        var deleteOutcome = new DeleteTransaction(ProjectLifecycleError.None, null, 0);
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            deleteOutcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

                // Lock every active project row so the last-active/replacement invariant cannot be
                // invalidated by a concurrent archive or delete between this check and the delete.
                var activeProjects = await db.Projects
                    .FromSqlRaw("SELECT * FROM \"Projects\" WHERE \"ArchivedAt\" IS NULL ORDER BY \"Id\" FOR UPDATE")
                    .AsNoTracking()
                    .ToListAsync(cancellationToken);

                var lockedTarget = activeProjects.FirstOrDefault(candidate => candidate.Id == projectId);
                if (lockedTarget is null)
                {
                    // The target may itself be archived; lock and reload that row explicitly.
                    lockedTarget = (await db.Projects
                            .FromSqlInterpolated($"SELECT * FROM \"Projects\" WHERE \"Id\" = {projectId} FOR UPDATE")
                            .AsNoTracking()
                            .ToListAsync(cancellationToken))
                        .FirstOrDefault();
                }

                if (lockedTarget is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(
                        ProjectLifecycleError.ProjectNotFound,
                        $"No project exists with id {projectId}.",
                        0);
                }

                var otherActive = activeProjects.Count(candidate => candidate.Id != projectId);
                var isLastActive = lockedTarget.ArchivedAt is null && otherActive == 0;
                removedProject = lockedTarget;

                // Re-validate replacement scope under the same project lock as the delete. The
                // preflight accepted the request, but a concurrent archive/delete may have changed
                // the active set since then.
                Project? replacementLocked = null;
                if (replacementProjectId is { } replacementId)
                {
                    if (!isLastActive)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new DeleteTransaction(
                            ProjectLifecycleError.ReplacementInvalid,
                            "This is not the last non-archived project, so a replacement is not allowed. Nothing was deleted.",
                            0);
                    }

                    replacementLocked = (await db.Projects
                            .FromSqlInterpolated($"SELECT * FROM \"Projects\" WHERE \"Id\" = {replacementId} FOR UPDATE")
                            .AsNoTracking()
                            .ToListAsync(cancellationToken))
                        .FirstOrDefault();

                    if (replacementLocked is null || replacementLocked.Id == projectId)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new DeleteTransaction(
                            ProjectLifecycleError.ReplacementInvalid,
                            "The replacement project is missing or is the project being deleted. Nothing was deleted.",
                            0);
                    }
                }
                else if (isLastActive)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(
                        ProjectLifecycleError.ReplacementRequired,
                        "This is the last non-archived project. Choose a replacement project before deleting it.",
                        0);
                }

                // The loop was stopped before this transaction; lock the row and verify it stayed
                // Stopped. A concurrent human Start is a conflict, never something to delete under.
                var loop = (await db.ProjectLoops
                        .FromSqlInterpolated($"SELECT * FROM \"ProjectLoops\" WHERE \"ProjectId\" = {projectId} FOR UPDATE")
                        .AsNoTracking()
                        .ToListAsync(cancellationToken))
                    .FirstOrDefault();

                if (loop is not null && loop.Status != LoopStatus.Stopped)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(
                        ProjectLifecycleError.Conflict,
                        "The project loop was started while the delete was being prepared. Nothing was deleted; reload and try again.",
                        0);
                }

                // Lock the project's task rows. A supervisor claim is a FOR UPDATE SKIP LOCKED
                // statement, so once these rows are locked a concurrent tick cannot claim or lease
                // any of them. A claim that already committed is visible to the re-checks below.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT \"Id\" FROM \"TaskItems\" WHERE \"ProjectId\" = {projectId} FOR UPDATE",
                    cancellationToken);

                // Authoritative re-check under the delete lock. The preflight check is only a fast
                // refusal; this one closes the window where a supervisor tick claims work between
                // the preflight and the row delete.
                var activeRunsNow = await db.Runs
                    .AsNoTracking()
                    .Where(run => run.Task.ProjectId == projectId && ActiveRunStatuses.Contains(run.Status))
                    .OrderBy(run => run.StartedAt)
                    .ThenBy(run => run.Id)
                    .Select(run => new ActiveRunArtifact(
                        run.Id,
                        run.Status,
                        run.Task.Title,
                        run.OpenCodeSessionId))
                    .ToListAsync(cancellationToken);

                if (activeRunsNow.Count > 0 && !cleanup.CleanupActiveWork)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    var first = activeRunsNow[0];
                    return new DeleteTransaction(
                        ProjectLifecycleError.ActiveRun,
                        $"Run {ShortId(first.Id)} is {first.Status} for \"{first.Title}\". Stop the run and wait until it ends before deleting the project.",
                        0);
                }

                var liveLeaseNow = await db.TaskItems
                    .AsNoTracking()
                    .Where(task => task.ProjectId == projectId
                        && task.Status == WorkItemStatus.Running
                        && task.LeaseOwner != null
                        && task.LeaseUntil != null
                        && task.LeaseUntil > now)
                    .OrderBy(task => task.LeaseUntil)
                    .ThenBy(task => task.Id)
                    .Select(task => new { task.Title, task.LeaseUntil })
                    .FirstOrDefaultAsync(cancellationToken);

                if (liveLeaseNow is not null && !cleanup.CleanupActiveWork)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(
                        ProjectLifecycleError.LiveLease,
                        $"The supervisor holds a live lease on \"{liveLeaseNow.Title}\" until {liveLeaseNow.LeaseUntil:O}. Stop the loop or wait for the lease to expire before deleting the project.",
                        0);
                }

                // Re-query OpenCode under the same lock. No new claim can start now, so a session
                // reported active here belongs to work that existed before the delete lock.
                var recordedSessionsNow = await db.Runs
                    .AsNoTracking()
                    .Where(run => run.Task.ProjectId == projectId
                        && run.OpenCodeSessionId != null
                        && run.OpenCodeSessionId != string.Empty)
                    .Select(run => run.OpenCodeSessionId!)
                    .Distinct()
                    .ToListAsync(cancellationToken);

                var activeSessionsNow = new List<OpenCodeSessionInfo>();
                if (recordedSessionsNow.Count > 0)
                {
                    try
                    {
                        var reported = await openCodeClient.GetActiveSessionsAsync(cancellationToken);
                        activeSessionsNow = reported
                            .Where(session => recordedSessionsNow.Contains(session.Id, StringComparer.Ordinal))
                            .ToList();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!cleanup.CleanupActiveWork)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            logger.LogWarning(ex, "OpenCode could not be queried while deleting project {ProjectId}.", projectId);
                            return new DeleteTransaction(
                                ProjectLifecycleError.OpenCodeUnreachable,
                                "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the connection and try again.",
                                0);
                        }

                        logger.LogWarning(ex, "OpenCode could not be queried while deleting project {ProjectId}; cleanup was explicitly selected.", projectId);
                    }
                }

                if (activeSessionsNow.Count > 0 && !cleanup.CleanupActiveWork)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(
                        ProjectLifecycleError.ActiveSession,
                        $"OpenCode reports session {activeSessionsNow[0].Id} as active. Interrupt it and wait until it is idle before deleting the project.",
                        0);
                }

                // Reload the artifact inventory under the lock, so a run that started before the
                // lock is included in both the interruption and the workspace cleanup.
                runsToRemove = await db.Runs
                    .AsNoTracking()
                    .Where(run => run.Task.ProjectId == projectId)
                    .OrderBy(run => run.StartedAt)
                    .ThenBy(run => run.Id)
                    .Select(run => new RunArtifact(
                        run.Id,
                        run.WorktreePath,
                        run.BranchName,
                        run.OpenCodeSessionId,
                        run.WorkerId))
                    .ToListAsync(cancellationToken);

                taskIdsToRemove = await db.TaskItems
                    .AsNoTracking()
                    .Where(task => task.ProjectId == projectId)
                    .Select(task => task.Id)
                    .ToListAsync(cancellationToken);

                removedCounts = await CountArtifactsAsync(db, lockedTarget, cancellationToken);

                if (!TryValidateWorktreePaths(lockedTarget, runsToRemove, out var pathErrorNow))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new DeleteTransaction(ProjectLifecycleError.InvalidWorktreePath, pathErrorNow!, 0);
                }

                // Interrupt recorded sessions while their run rows still exist, so the OpenCode
                // router can still resolve the worker that owns each session.
                var sessionsToInterrupt = runsToRemove
                    .Where(run => !string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
                    .Where(run => cleanup.CleanupActiveWork
                        || activeSessionsNow.Any(session => string.Equals(session.Id, run.OpenCodeSessionId, StringComparison.Ordinal)))
                    .Select(run => run.OpenCodeSessionId!)
                    .Concat(activeSessionsNow.Select(session => session.Id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                foreach (var sessionId in sessionsToInterrupt)
                {
                    try
                    {
                        await openCodeRunApi.InterruptAsync(sessionId, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The session may already be gone. Deleting the stored ids is still safe;
                        // report the interruption attempt instead of leaving the project half-deleted.
                        logger.LogWarning(ex, "Could not interrupt OpenCode session {SessionId} before deleting project {ProjectId}.", sessionId, projectId);
                    }
                }

                // A queued worker command that names one of this project's runs, sessions or
                // worktrees must never execute after the rows are gone. It is failed in the same
                // transaction as the row delete, so a rollback restores it unchanged. Terminal
                // data-bearing receipts (evidence and intake attachments) are deleted here too;
                // ordinary git/OpenCode receipts stay as diagnostic history until retention.
                var commandCleanup = await CleanProjectWorkerCommandsAsync(
                    db,
                    lockedTarget,
                    runsToRemove,
                    taskIdsToRemove,
                    now,
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    DELETE FROM "Approvals"
                    WHERE "RunId" IN (
                        SELECT run."Id"
                        FROM "Runs" AS run
                        INNER JOIN "TaskItems" AS task ON task."Id" = run."TaskId"
                        WHERE task."ProjectId" = {projectId}
                    )
                    """,
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    DELETE FROM "RunEvents"
                    WHERE "RunId" IN (
                        SELECT run."Id"
                        FROM "Runs" AS run
                        INNER JOIN "TaskItems" AS task ON task."Id" = run."TaskId"
                        WHERE task."ProjectId" = {projectId}
                    )
                    """,
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    DELETE FROM "Runs"
                    WHERE "TaskId" IN (
                        SELECT "Id" FROM "TaskItems" WHERE "ProjectId" = {projectId}
                    )
                    """,
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM "TaskItems" WHERE "ProjectId" = {projectId}""",
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM "Agents" WHERE "ProjectId" = {projectId}""",
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM "ProjectLoops" WHERE "ProjectId" = {projectId}""",
                    cancellationToken);

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM "Projects" WHERE "Id" = {projectId}""",
                    cancellationToken);

                // An archived replacement is chosen as the next active project; restore it in the
                // same transaction that removes the target so zero active projects never commit.
                if (replacementLocked is { ArchivedAt: not null })
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE "Projects"
                        SET "ArchivedAt" = NULL
                        WHERE "Id" = {replacementLocked.Id}
                          AND "ArchivedAt" IS NOT NULL
                        """,
                        cancellationToken);
                }

                restoredReplacementId = replacementLocked?.Id;

                await transaction.CommitAsync(cancellationToken);
                return new DeleteTransaction(
                    ProjectLifecycleError.None,
                    null,
                    commandCleanup.FailedPending + commandCleanup.DeletedTerminal);
            });

            if (deleteOutcome.Error != ProjectLifecycleError.None)
            {
                return ProjectDeleteResult.Failure(deleteOutcome.Error, deleteOutcome.Message!);
            }
        }

        var cleanupErrors = await RemoveWorkspaceArtifactsAsync(
            removedProject ?? project,
            runsToRemove,
            taskIdsToRemove,
            cleanup,
            cancellationToken);
        if (cleanupErrors.Count > 0)
        {
            logger.LogWarning(
                "Project {ProjectId} rows were deleted but workspace cleanup is incomplete: {Errors}",
                projectId,
                string.Join("; ", cleanupErrors));

            signal.Signal();
            events.NotifyChanged();

            return new ProjectDeleteResult(
                ProjectLifecycleError.CleanupFailed,
                "The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: "
                    + string.Join("; ", cleanupErrors)
                    + ". The repository checkout was kept.",
                removedCounts,
                restoredReplacementId);
        }

        signal.Signal();
        events.NotifyChanged();

        logger.LogInformation(
            "Project {ProjectId} deleted by {Actor}; {TaskCount} tasks, {RunCount} runs, {WorktreeCount} worktrees, {BranchCount} branches and {WorkerCommandCount} worker command receipts failed or deleted.",
            projectId,
            actor,
            removedCounts.Tasks,
            removedCounts.Runs,
            removedCounts.Worktrees,
            removedCounts.Branches,
            deleteOutcome.CleanedWorkerCommands);

        return ProjectDeleteResult.Success(removedCounts, restoredReplacementId);
    }

    /// <summary>
    /// Fails every still-pending worker command whose JSON payload names one of this project's
    /// run ids, session ids, task ids, worktree paths or branches, and deletes terminal
    /// data-bearing receipts (evidence and intake attachments) for the project's workers. The
    /// pending row is kept as a failed receipt; ordinary terminal git/OpenCode receipts are kept
    /// for diagnostics and age out through <see cref="WorkerCommandLimits.TerminalRetention"/>.
    /// </summary>
    private static async Task<ProjectWorkerCommandCleanup> CleanProjectWorkerCommandsAsync(
        AtriumDbContext db,
        Project project,
        IReadOnlyList<RunArtifact> runs,
        IReadOnlyList<Guid> taskIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pending = await db.WorkerCommands
            .Where(command => command.Status == WorkerCommandStatus.Pending)
            .ToListAsync(cancellationToken);

        var needles = ProjectReferenceNeedles(project, runs, taskIds);
        var failedPending = 0;

        foreach (var command in pending)
        {
            if (!PayloadReferences(command.PayloadJson, needles))
            {
                continue;
            }

            command.Status = WorkerCommandStatus.Failed;
            command.Error = "The project was deleted before this command ran.";
            command.CompletedAt = now;
            command.LeaseUntil = null;
            failedPending++;
        }

        // Evidence capture and intake attachment payloads are the largest command data. A
        // terminal row for a deleted project is no longer readable by its owner, so keep only the
        // ordinary git/OpenCode diagnostic receipts.
        var workerIds = runs
            .Where(run => run.WorkerId is { } workerId)
            .Select(run => run.WorkerId!.Value)
            .Distinct()
            .ToArray();
        var deletedTerminal = 0;
        if (workerIds.Length > 0)
        {
            var terminal = await db.WorkerCommands
                .Where(command =>
                    workerIds.Contains(command.WorkerId) &&
                    (command.Status == WorkerCommandStatus.Completed ||
                     command.Status == WorkerCommandStatus.Failed) &&
                    DataBearingWorkerCommandKinds.Contains(command.Kind))
                .ToListAsync(cancellationToken);

            foreach (var command in terminal)
            {
                if (!PayloadReferences(command.PayloadJson, needles))
                {
                    continue;
                }

                db.WorkerCommands.Remove(command);
                deletedTerminal++;
            }
        }

        if (failedPending > 0 || deletedTerminal > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new ProjectWorkerCommandCleanup(failedPending, deletedTerminal);
    }

    private static IReadOnlyList<string> ProjectReferenceNeedles(
        Project project,
        IReadOnlyList<RunArtifact> runs,
        IReadOnlyList<Guid> taskIds)
    {
        var needles = new HashSet<string>(StringComparer.Ordinal)
        {
            project.Id.ToString(),
            project.Id.ToString("N")
        };

        foreach (var taskId in taskIds)
        {
            needles.Add(taskId.ToString());
            needles.Add(taskId.ToString("N"));
        }

        foreach (var run in runs)
        {
            needles.Add(run.Id.ToString());
            needles.Add(run.Id.ToString("N"));

            if (!string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
            {
                needles.Add(run.OpenCodeSessionId);
            }

            if (!string.IsNullOrWhiteSpace(run.WorktreePath))
            {
                needles.Add(run.WorktreePath);
            }

            if (!string.IsNullOrWhiteSpace(run.BranchName))
            {
                needles.Add(run.BranchName);
            }
        }

        return needles.ToList();
    }

    private static bool PayloadReferences(string payloadJson, IReadOnlyList<string> needles)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || needles.Count == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return JsonValueReferences(document.RootElement, needles);
        }
        catch (JsonException)
        {
            // A malformed payload cannot be attributed to this project; leave it untouched.
            return false;
        }
    }

    private static bool JsonValueReferences(JsonElement element, IReadOnlyList<string> needles)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (value is null)
                {
                    return false;
                }

                foreach (var needle in needles)
                {
                    if (value.Contains(needle, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (JsonValueReferences(property.Value, needles))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (JsonValueReferences(item, needles))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private async Task<ProjectArtifactCounts> CountArtifactsAsync(
        AtriumDbContext db,
        Project project,
        CancellationToken cancellationToken)
    {
        var taskIds = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == project.Id)
            .Select(task => task.Id)
            .ToListAsync(cancellationToken);

        var runRows = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == project.Id)
            .Select(run => new { run.Id, run.WorktreePath, run.BranchName, TaskStatus = run.Task.Status })
            .ToListAsync(cancellationToken);

        var approvalCount = await db.Approvals
            .AsNoTracking()
            .CountAsync(approval => approval.Run.Task.ProjectId == project.Id, cancellationToken);

        var eventCount = await db.RunEvents
            .AsNoTracking()
            .CountAsync(runEvent => runEvent.Run.Task.ProjectId == project.Id, cancellationToken);

        var agentCount = await db.Agents
            .AsNoTracking()
            .CountAsync(agent => agent.ProjectId == project.Id, cancellationToken);

        var evidenceRoot = EvidenceRoot(project);
        var intakeRoot = IntakeRoot(project);

        var branches = runRows
            .Where(run => !string.IsNullOrWhiteSpace(run.BranchName))
            .GroupBy(run => run.BranchName!, StringComparer.Ordinal)
            .ToArray();

        return new ProjectArtifactCounts(
            Tasks: taskIds.Count,
            Runs: runRows.Count,
            RunEvents: eventCount,
            Approvals: approvalCount,
            Agents: agentCount,
            Worktrees: runRows.Count(run => !string.IsNullOrWhiteSpace(run.WorktreePath)),
            Branches: branches.Length,
            EvidenceDirectories: runRows.Count(run => Directory.Exists(Path.Combine(evidenceRoot, run.Id.ToString()))),
            IntakeDirectories: taskIds.Count(taskId => Directory.Exists(Path.Combine(intakeRoot, taskId.ToString()))),
            UnmergedBranches: branches.Count(branch => branch.All(run => run.TaskStatus != WorkItemStatus.Done)));
    }

    private async Task<List<string>> RemoveWorkspaceArtifactsAsync(
        Project project,
        IReadOnlyList<RunArtifact> runs,
        IReadOnlyList<Guid> taskIds,
        ProjectCleanupOptions cleanup,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        if (cleanup.RemoveWorktrees)
        {
            foreach (var run in runs)
            {
                if (string.IsNullOrWhiteSpace(run.WorktreePath))
                {
                    continue;
                }

                // A local path that is already gone is clean. A worker-owned path lives on the
                // worker, so the server cannot test it; the remote remove is the authority.
                if (run.WorkerId is null && !Directory.Exists(run.WorktreePath))
                {
                    // A missing path is already clean; never recreate or prune the checkout.
                    continue;
                }

                try
                {
                    var handle = new WorktreeHandle(
                        run.WorktreePath,
                        run.BranchName ?? string.Empty,
                        string.Empty,
                        run.WorkerId);
                    await worktrees.RemoveAsync(handle, cleanup.ForceWorktreeRemoval, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"worktree '{run.WorktreePath}': {ex.Message}");
                }
            }
        }

        if (cleanup.DeleteBranches)
        {
            var branches = runs
                .Select(run => run.BranchName)
                .Where(branch => !string.IsNullOrWhiteSpace(branch))
                .Select(branch => branch!)
                .Where(branch => branch.StartsWith("atrium/", StringComparison.Ordinal))
                .Where(branch => !IsProtectedBranch(project, branch))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var branchWorkers = runs
                .Where(run => !string.IsNullOrWhiteSpace(run.BranchName))
                .GroupBy(run => run.BranchName!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().WorkerId, StringComparer.Ordinal);

            foreach (var branch in branches)
            {
                try
                {
                    await worktrees.DeleteBranchAsync(
                        project,
                        branch,
                        cleanup.ForceBranchDeletion,
                        cancellationToken,
                        branchWorkers.GetValueOrDefault(branch));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"branch '{branch}': {ex.Message}");
                }
            }
        }

        if (cleanup.DeleteEvidence)
        {
            var root = EvidenceRoot(project);
            foreach (var run in runs)
            {
                if (TryDeleteArtifactDirectory(root, run.Id.ToString(), out var error))
                {
                    continue;
                }

                if (error is not null)
                {
                    errors.Add(error);
                }
            }
        }

        if (cleanup.DeleteIntake)
        {
            var root = IntakeRoot(project);
            foreach (var taskId in taskIds)
            {
                if (TryDeleteArtifactDirectory(root, taskId.ToString(), out var error))
                {
                    continue;
                }

                if (error is not null)
                {
                    errors.Add(error);
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// Deletes exactly one child directory under a recorded artifact root. Missing directories are
    /// already clean; a path that resolves outside the root is a typed cleanup error, never a
    /// recursive delete of an arbitrary path.
    /// </summary>
    private static bool TryDeleteArtifactDirectory(string root, string name, out string? error)
    {
        error = null;
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(fullRoot, name));

        if (AreEquivalent(path, fullRoot) || !IsSameOrDescendant(path, fullRoot))
        {
            error = $"artifact path '{path}' is outside '{fullRoot}'";
            return false;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"artifact path '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool TryValidateWorktreePaths(
        Project project,
        IReadOnlyList<RunArtifact> runs,
        out string? error)
    {
        error = null;

        // A worker-owned worktree path is local to that worker and may be a Windows or UNC path.
        // Resolving it with the server's OS rules would corrupt it, so only server-owned paths are
        // checked here; the worker's git.remove validates its own path.
        var serverRuns = runs
            .Where(run => run.WorkerId is null && !string.IsNullOrWhiteSpace(run.WorktreePath))
            .ToList();

        if (serverRuns.Count == 0)
        {
            return true;
        }

        string repositoryPath;
        string worktreeRoot;
        try
        {
            repositoryPath = Path.GetFullPath(project.RepoPath.Trim());
            worktreeRoot = ResolveWorktreeRoot(project, repositoryPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            error = $"the project repository path is not valid: {ex.Message}";
            return false;
        }

        foreach (var run in serverRuns)
        {
            string path;
            try
            {
                path = Path.GetFullPath(run.WorktreePath!);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                error = $"recorded worktree path '{run.WorktreePath}' is not valid: {ex.Message}";
                return false;
            }

            if (AreEquivalent(path, repositoryPath) || IsSameOrDescendant(repositoryPath, path))
            {
                error = $"recorded worktree path '{path}' is the repository checkout or one of its ancestors; it is never deleted.";
                return false;
            }

            if (!IsSameOrDescendant(path, worktreeRoot))
            {
                error = $"recorded worktree path '{path}' is outside the project worktree root '{worktreeRoot}'.";
                return false;
            }
        }

        return true;
    }

    private static string ResolveWorktreeRoot(Project project, string repositoryPath)
    {
        var root = string.IsNullOrWhiteSpace(project.WorktreeRoot)
            ? Path.Combine(repositoryPath, ".atrium", "worktrees")
            : project.WorktreeRoot.Trim();

        if (!IsRootedPath(root))
        {
            root = Path.Combine(repositoryPath, root);
        }

        // Windows paths are common because projects run on a Windows worker while the server is
        // Linux. Path.GetFullPath would prepend the Linux current directory and corrupt them.
        return IsWindowsRooted(root) ? root : Path.GetFullPath(root);
    }

    private static bool IsRootedPath(string path) =>
        Path.IsPathRooted(path)
        || (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsWindowsRooted(string path) =>
        (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static string ProjectRoot(Project project)
    {
        var root = project.RepoPath.Trim();
        return IsWindowsRooted(root) ? root : Path.GetFullPath(root);
    }

    private static string EvidenceRoot(Project project) =>
        Path.Combine(ProjectRoot(project), ".atrium", "evidence");

    private static string IntakeRoot(Project project) =>
        Path.Combine(ProjectRoot(project), ".atrium", "intake");

    private static bool IsProtectedBranch(Project project, string branch) =>
        string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase)
        || string.Equals(branch, "master", StringComparison.OrdinalIgnoreCase)
        || string.Equals(branch, project.DefaultBranch, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stops a Running or Paused loop as a human and retries a conflicting transition. Returns the
    /// loop row only when it is actually <see cref="LoopStatus.Stopped"/>; a caller must treat any
    /// other state as a typed conflict instead of reporting an archive or delete success.
    /// </summary>
    private async Task<ProjectLoop?> EnsureLoopStoppedAsync(
        Guid projectId,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ProjectLoopTransitionResult? last = null;

        for (var attempt = 0; attempt < LoopStopAttempts; attempt++)
        {
            last = await loops.StopAsync(
                projectId,
                ProjectLifecycleActors.Human,
                detail,
                now,
                cancellationToken);

            if (last.Loop.Status == LoopStatus.Stopped)
            {
                return last.Loop;
            }

            if (last.Outcome != ProjectLoopTransitionOutcome.Conflict)
            {
                return last.Loop;
            }

            logger.LogInformation(
                "Stopping project {ProjectId} for a lifecycle action conflicted on attempt {Attempt}; retrying.",
                projectId,
                attempt + 1);
        }

        return last?.Loop;
    }

    private static bool IsHuman(string? actor) =>
        string.Equals(actor?.Trim(), ProjectLifecycleActors.Human, StringComparison.Ordinal);

    private static string ShortId(Guid id) => id.ToString("N")[..8];

    private static bool AreEquivalent(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    private static bool IsSameOrDescendant(string path, string ancestor)
    {
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(candidate, parent, comparison))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;

        return candidate.StartsWith(prefix, comparison);
    }

    private sealed record ArchiveTransaction(
        ProjectLifecycleError Error,
        string? Message,
        ProjectArtifactCounts? Counts,
        DateTimeOffset? ArchivedAt);

    private sealed record DeleteTransaction(
        ProjectLifecycleError Error,
        string? Message,
        int CleanedWorkerCommands);

    private sealed record ProjectWorkerCommandCleanup(int FailedPending, int DeletedTerminal);

    private sealed record ActiveRunArtifact(
        Guid Id,
        RunStatus Status,
        string Title,
        string? OpenCodeSessionId);

    private sealed record RunArtifact(
        Guid Id,
        string? WorktreePath,
        string? BranchName,
        string? OpenCodeSessionId,
        Guid? WorkerId);
}
