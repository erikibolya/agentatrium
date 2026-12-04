using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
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
    ILogger<ProjectLifecycleService> logger)
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    private const string HumanOnlyMessage =
        "Project archive and delete are human-only actions. No change was made.";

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

        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            // Lock every still-active project row first. Two concurrent archives cannot both see
            // "another active project" and then archive the last two rows.
            var active = await db.Projects
                .FromSqlRaw("SELECT * FROM \"Projects\" WHERE \"ArchivedAt\" IS NULL FOR UPDATE")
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
                    "This is the only non-archived project; at least one project must stay active. Delete it with a replacement instead.",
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

        // The archived row is durable and every selector excludes it, so no supervisor can start
        // new work even before the loop transition lands. Stop the loop through the same store the
        // board uses; a failure here must not turn the already-committed archive into a reported
        // failure. The loop is reloaded/retried by the normal Start path, and the project stays
        // hidden meanwhile.
        try
        {
            var stop = await loops.StopAsync(
                projectId,
                ProjectLifecycleActors.Human,
                "Project archived by human.",
                now,
                cancellationToken);

            if (stop.Outcome == ProjectLoopTransitionOutcome.Conflict)
            {
                logger.LogWarning(
                    "Project {ProjectId} was archived but the loop changed concurrently; the supervisor selector now excludes it.",
                    projectId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "Project {ProjectId} was archived but its loop could not be stopped through the loop store; it remains excluded from every supervisor selector.",
                projectId);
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
                    $"Run {ShortId(first.Id)} is {first.Status} for \"{first.Title}\". Stop the run and wait until it ends, or explicitly select cleanup.");
            }

            if (liveLease is not null && !cleanup.CleanupActiveWork)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.LiveLease,
                    $"The supervisor holds a live lease on \"{liveLease.Title}\" until {liveLease.LeaseUntil:O}. Stop the loop or wait for the lease to expire, or explicitly select cleanup.");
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
                            "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the connection or explicitly select cleanup.");
                    }

                    logger.LogWarning(ex, "OpenCode could not be queried before deleting project {ProjectId}; cleanup was explicitly selected.", projectId);
                }
            }

            if (activeSessions.Count > 0 && !cleanup.CleanupActiveWork)
            {
                return ProjectDeleteResult.Failure(
                    ProjectLifecycleError.ActiveSession,
                    $"OpenCode reports session {activeSessions[0].Id} as active. Interrupt it and wait until it is idle, or explicitly select cleanup.");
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

        // Validate every recorded path before any filesystem change. A foreign or escaping path is
        // a typed refusal, never a best-effort delete.
        if (!TryValidateWorktreePaths(project, runs, out var pathError))
        {
            return ProjectDeleteResult.Failure(ProjectLifecycleError.InvalidWorktreePath, pathError!);
        }

        // Stop the loop first, as the durable action a human would take. A conflict means another
        // actor changed the row; refuse rather than delete under a loop that may still run.
        var stop = await loops.StopAsync(
            projectId,
            ProjectLifecycleActors.Human,
            "Project deleted by human.",
            now,
            cancellationToken);

        if (stop.Outcome == ProjectLoopTransitionOutcome.Conflict)
        {
            return ProjectDeleteResult.Failure(
                ProjectLifecycleError.Conflict,
                "The project loop changed while the delete was being prepared. Nothing was deleted; reload and try again.");
        }

        // Interrupt recorded sessions while their run rows still exist, so the OpenCode router can
        // still resolve the worker that owns each session. Workspace files are cleaned up only
        // after the row transaction commits.
        var sessionsToInterrupt = runs
            .Where(run => !string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
            .Where(run => cleanup.CleanupActiveWork
                || activeSessions.Any(session => string.Equals(session.Id, run.OpenCodeSessionId, StringComparison.Ordinal)))
            .Select(run => run.OpenCodeSessionId!)
            .Concat(activeSessions.Select(session => session.Id))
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
                // The session may already be gone. Deleting the stored ids is still safe; report
                // the interruption attempt in the log instead of leaving the project half-deleted.
                logger.LogWarning(ex, "Could not interrupt OpenCode session {SessionId} before deleting project {ProjectId}.", sessionId, projectId);
            }
        }

        // Rows first, then workspace files. If the row transaction fails, no worktree, branch,
        // evidence folder or intake folder has been touched, so the refusal is honest.
        var deleteOutcome = new DeleteTransaction(ProjectLifecycleError.None, null, 0);
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var replacementId = replacement?.Id;
            deleteOutcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

                if (replacementId is { } id)
                {
                    var exists = await db.Projects
                        .AsNoTracking()
                        .AnyAsync(candidate => candidate.Id == id, cancellationToken);

                    if (!exists)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new DeleteTransaction(
                            ProjectLifecycleError.ReplacementInvalid,
                            "A replacement project disappeared before the delete committed. Nothing was deleted.",
                            0);
                    }

                    // An archived replacement is chosen as the next active project; restore it in
                    // the same transaction that removes the target.
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE "Projects"
                        SET "ArchivedAt" = NULL
                        WHERE "Id" = {id}
                          AND "ArchivedAt" IS NOT NULL
                        """,
                        cancellationToken);
                }

                // A queued worker command that names one of this project's runs, sessions or
                // worktrees must never execute after the rows are gone. It is failed in the same
                // transaction as the row delete, so a rollback restores it unchanged.
                var expiredCommands = await ExpirePendingWorkerCommandsAsync(
                    db,
                    project,
                    runs,
                    taskIds,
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

                await transaction.CommitAsync(cancellationToken);
                return new DeleteTransaction(ProjectLifecycleError.None, null, expiredCommands);
            });

            if (deleteOutcome.Error != ProjectLifecycleError.None)
            {
                var message = deleteOutcome.Message!;
                if (sessionsToInterrupt.Count > 0)
                {
                    message += " Recorded OpenCode sessions were already interrupted; no project row or workspace artifact was removed.";
                }

                return ProjectDeleteResult.Failure(deleteOutcome.Error, message);
            }
        }

        var cleanupErrors = await RemoveWorkspaceArtifactsAsync(project, runs, taskIds, cleanup, cancellationToken);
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
                counts,
                replacement?.Id);
        }

        signal.Signal();
        events.NotifyChanged();

        logger.LogInformation(
            "Project {ProjectId} deleted by {Actor}; {TaskCount} tasks, {RunCount} runs, {WorktreeCount} worktrees, {BranchCount} branches and {ExpiredCommandCount} pending worker commands removed.",
            projectId,
            actor,
            counts.Tasks,
            counts.Runs,
            counts.Worktrees,
            counts.Branches,
            deleteOutcome.ExpiredWorkerCommands);

        return ProjectDeleteResult.Success(counts, replacement?.Id);
    }

    /// <summary>
    /// Fails every still-pending worker command whose JSON payload names one of this project's
    /// run ids, session ids, task ids, worktree paths or branches. The command row is kept as a
    /// failed receipt; it is never deleted or rewritten into another project's command.
    /// </summary>
    private static async Task<int> ExpirePendingWorkerCommandsAsync(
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

        if (pending.Count == 0)
        {
            return 0;
        }

        var needles = ProjectReferenceNeedles(project, runs, taskIds);
        var expired = 0;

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
            expired++;
        }

        if (expired > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return expired;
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
            .Select(run => new { run.Id, run.WorktreePath, run.BranchName })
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

        return new ProjectArtifactCounts(
            Tasks: taskIds.Count,
            Runs: runRows.Count,
            RunEvents: eventCount,
            Approvals: approvalCount,
            Agents: agentCount,
            Worktrees: runRows.Count(run => !string.IsNullOrWhiteSpace(run.WorktreePath)),
            Branches: runRows.Count(run => !string.IsNullOrWhiteSpace(run.BranchName)),
            EvidenceDirectories: runRows.Count(run => Directory.Exists(Path.Combine(evidenceRoot, run.Id.ToString()))),
            IntakeDirectories: taskIds.Count(taskId => Directory.Exists(Path.Combine(intakeRoot, taskId.ToString()))));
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

        foreach (var run in runs)
        {
            if (string.IsNullOrWhiteSpace(run.WorktreePath))
            {
                continue;
            }

            string path;
            try
            {
                path = Path.GetFullPath(run.WorktreePath);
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

        if (!Path.IsPathRooted(root))
        {
            root = Path.Combine(repositoryPath, root);
        }

        return Path.GetFullPath(root);
    }

    private static string EvidenceRoot(Project project) =>
        Path.Combine(Path.GetFullPath(project.RepoPath.Trim()), ".atrium", "evidence");

    private static string IntakeRoot(Project project) =>
        Path.Combine(Path.GetFullPath(project.RepoPath.Trim()), ".atrium", "intake");

    private static bool IsProtectedBranch(Project project, string branch) =>
        string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase)
        || string.Equals(branch, "master", StringComparison.OrdinalIgnoreCase)
        || string.Equals(branch, project.DefaultBranch, StringComparison.OrdinalIgnoreCase);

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
        int ExpiredWorkerCommands);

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
