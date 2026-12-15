using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Administrator-only permanent deletion of one task.
/// </summary>
/// <remarks>
/// <para>
/// The destructive action is gated three ways before it reads task state: only the explicit human
/// actor constant is accepted, an administrator must be acting through <see cref="IProjectAccess"/>,
/// and the exact task title must be typed (trimmed, case-sensitive). Unknown tasks and tasks in
/// another project return the same typed refusal so the endpoint never confirms another project's
/// task ids.
/// </para>
/// <para>
/// Preflight rejects active work before opening a transaction, and the same checks are repeated
/// under row locks inside the transaction: the task row is locked with <c>FOR UPDATE</c>, the task's
/// runs are locked, and the locked state is re-read before a single row is deleted. Active runs,
/// live leases, active review-decision claims, Running/Review tasks, goals that still have children
/// and unsafe task kinds are typed refusals that roll back with zero row or file changes.
/// </para>
/// <para>
/// The row transaction removes only rows owned by the task (runs and their children, retry audits,
/// recoveries, remediation chats/messages, owned design/audit rows and task-scoped budget
/// reservations) and removes stale task ids from other tasks' dependency lists, temporary boosts
/// and recovery remediation lists. After commit it reconciles a surviving parent goal and then
/// removes only the task's recorded workspace artifacts: recorded worktrees, the local
/// <c>atrium/&lt;taskId&gt;</c> branch after the worktree, evidence folders under
/// <c>.atrium/evidence/&lt;runId&gt;</c> and the intake folder at
/// <c>.atrium/intake/&lt;taskId&gt;</c>. A missing path or branch is already clean; a post-commit
/// cleanup failure returns a typed partial failure naming the failed paths while the rows stay
/// deleted.
/// </para>
/// </remarks>
public sealed class TaskDeleteService(
    IDbContextFactory<AtriumDbContext> factory,
    IWorktreeService worktrees,
    TimeProvider time,
    ILogger<TaskDeleteService>? logger = null,
    IProjectAccess? access = null,
    IGoalStatusReconciler? goalStatus = null) : ITaskDeleteService
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    private static readonly DesignPreviewStatus[] ActivePreviewStatuses =
    [
        DesignPreviewStatus.Starting,
        DesignPreviewStatus.Ready,
        DesignPreviewStatus.StopFailed
    ];

    private const string HumanOnlyMessage =
        "Task deletion is a human-only action. No change was made.";

    private const string AdminOnlyMessage =
        "Task deletion is an administrator-only action. No change was made.";

    private readonly ILogger<TaskDeleteService> _logger = logger ?? NullLogger<TaskDeleteService>.Instance;
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    public async Task<TaskDeleteResult> DeleteAsync(
        Guid projectId,
        Guid taskId,
        string actor,
        string confirmation,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(actor?.Trim(), TaskDeleteActors.Human, StringComparison.Ordinal))
        {
            return TaskDeleteResult.Failure(
                TaskDeleteError.HumanOnly,
                HumanOnlyMessage,
                taskId);
        }

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return TaskDeleteResult.Failure(
                TaskDeleteError.AdminOnly,
                AdminOnlyMessage,
                taskId);
        }

        var now = time.GetUtcNow();
        var typedTitle = confirmation?.Trim() ?? string.Empty;

        // Non-mutating fast preflight. The full eligibility check is repeated under row locks in
        // the delete transaction so a supervisor claim, lease or child insert between these two
        // reads is still refused without touching any row or artifact.
        await using (var preflight = await factory.CreateDbContextAsync(cancellationToken))
        {
            var task = await preflight.TaskItems
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    candidate => candidate.Id == taskId && candidate.ProjectId == projectId,
                    cancellationToken);

            if (task is null)
            {
                return TaskDeleteResult.Failure(
                    TaskDeleteError.TaskNotFound,
                    $"No task exists with id {taskId} in project {projectId}.",
                    taskId);
            }

            if (!string.Equals(typedTitle, task.Title, StringComparison.Ordinal))
            {
                return TaskDeleteResult.Failure(
                    TaskDeleteError.TitleMismatch,
                    $"The task title does not match \"{task.Title}\". Nothing was deleted.",
                    taskId);
            }

            var preflightCheck = await EvaluateEligibilityAsync(
                preflight,
                task,
                now,
                lockedRuns: null,
                cancellationToken);
            if (preflightCheck.Error != TaskDeleteError.None)
            {
                return TaskDeleteResult.Failure(preflightCheck.Error, preflightCheck.Message!, taskId);
            }
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var lockedTask = (await db.TaskItems
                    .FromSqlInterpolated(
                        $"SELECT * FROM \"TaskItems\" WHERE \"Id\" = {taskId} AND \"ProjectId\" = {projectId} FOR UPDATE")
                    .AsNoTracking()
                    .ToListAsync(cancellationToken))
                .SingleOrDefault();

            if (lockedTask is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    TaskDeleteError.TaskNotFound,
                    $"No task exists with id {taskId} in project {projectId}.",
                    null,
                    null,
                    null,
                    null);
            }

            if (!string.Equals(typedTitle, lockedTask.Title, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    TaskDeleteError.TitleMismatch,
                    $"The task title does not match \"{lockedTask.Title}\". Nothing was deleted.",
                    null,
                    null,
                    null,
                    null);
            }

            var lockedRuns = await db.Runs
                .FromSqlInterpolated($"SELECT * FROM \"Runs\" WHERE \"TaskId\" = {taskId} FOR UPDATE")
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            var check = await EvaluateEligibilityAsync(
                db,
                lockedTask,
                now,
                lockedRuns,
                cancellationToken);
            if (check.Error != TaskDeleteError.None)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    check.Error,
                    check.Message,
                    null,
                    null,
                    null,
                    null);
            }

            var project = await db.Projects
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.Id == projectId, cancellationToken);
            if (project is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    TaskDeleteError.TaskNotFound,
                    $"No project exists with id {projectId}.",
                    null,
                    null,
                    null,
                    null);
            }

            var runs = lockedRuns
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .Select(run => new RunArtifact(
                    run.Id,
                    run.WorktreePath,
                    run.BranchName,
                    run.WorkerId))
                .ToList();

            if (!TryValidateWorktreePaths(project, runs, out var pathError))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    TaskDeleteError.InvalidWorktreePath,
                    pathError,
                    null,
                    null,
                    null,
                    null);
            }

            var designStudiesRemoved = await RemoveOwnedDesignRowsAsync(
                db,
                taskId,
                cancellationToken);
            var projectAuditsRemoved = await RemoveOwnedAuditRowsAsync(
                db,
                taskId,
                now,
                cancellationToken);

            await CleanStaleTaskReferencesAsync(db, taskId, cancellationToken);

            var approvals = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "Approvals"
                WHERE "RunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            var runEvents = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "RunEvents"
                WHERE "RunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            var reviewCosts = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "RunReviewCosts"
                WHERE "RunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            var reviewAttempts = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "ReviewAttempts"
                WHERE "RunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "KnowledgeCitations"
                WHERE "RunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            var retryAudits = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "RetryGuidanceAudits" WHERE "TaskId" = {taskId}""",
                cancellationToken);
            var chatMessages = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "RemediationChatMessages"
                WHERE "TaskId" = {taskId}
                   OR "ChatId" IN (SELECT "Id" FROM "RemediationChats" WHERE "TaskId" = {taskId})
                """,
                cancellationToken);
            var chats = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "RemediationChats" WHERE "TaskId" = {taskId}""",
                cancellationToken);
            var recoveries = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "TaskRecoveries" WHERE "TaskId" = {taskId}""",
                cancellationToken);
            var reservations = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "BudgetReservations" WHERE "TaskId" = {taskId}""",
                cancellationToken);
            var runRows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "Runs" WHERE "TaskId" = {taskId}""",
                cancellationToken);
            var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "TaskItems" WHERE "Id" = {taskId} AND "ProjectId" = {projectId}""",
                cancellationToken);

            if (taskRows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new DeleteTransaction(
                    TaskDeleteError.Conflict,
                    "The task changed while it was being deleted. Nothing was deleted; reload and try again.",
                    null,
                    null,
                    null,
                    null);
            }

            var removed = new TaskDeleteRemoved(
                Runs: runRows,
                RunEvents: runEvents,
                ReviewAttempts: reviewAttempts,
                ReviewCosts: reviewCosts,
                Approvals: approvals,
                RetryGuidanceAudits: retryAudits,
                TaskRecoveries: recoveries,
                RemediationChats: chats,
                RemediationChatMessages: chatMessages,
                DesignStudies: designStudiesRemoved,
                ProjectAudits: projectAuditsRemoved,
                BudgetReservations: reservations,
                Worktrees: CountRecordedWorktrees(runs),
                Branches: CountRecordedBranches(taskId, runs),
                EvidenceDirectories: CountExistingEvidenceDirectories(project, runs),
                IntakeDirectories: CountExistingArtifactDirectories(IntakeRoot(project), taskId));

            await transaction.CommitAsync(cancellationToken);
            return new DeleteTransaction(
                TaskDeleteError.None,
                null,
                removed,
                project,
                runs,
                lockedTask.ParentTaskId);
        });

        if (outcome.Error != TaskDeleteError.None)
        {
            return TaskDeleteResult.Failure(outcome.Error, outcome.Message!, taskId);
        }

        // The deleted row is already committed. A surviving parent goal is reconciled from its
        // remaining children so the board never shows a Done/Backlog contradiction.
        if (outcome.ParentTaskId is { } parentTaskId && parentTaskId != taskId)
        {
            try
            {
                await _goalStatus.ReconcileGoalAsync(parentTaskId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Parent goal {ParentTaskId} could not be reconciled after deleting task {TaskId}; the supervisor tick retries the same rule.",
                    parentTaskId,
                    taskId);
            }
        }

        var cleanupErrors = await RemoveWorkspaceArtifactsAsync(
            outcome.Project!,
            outcome.Runs!,
            taskId,
            cancellationToken);
        if (cleanupErrors.Count > 0)
        {
            _logger.LogWarning(
                "Task {TaskId} rows were deleted but workspace cleanup is incomplete: {Errors}",
                taskId,
                string.Join("; ", cleanupErrors));

            return TaskDeleteResult.PartialCleanup(
                taskId,
                outcome.Removed!,
                cleanupErrors,
                "The task row and its dependent rows were deleted, but some workspace artifacts could not be removed: "
                    + string.Join("; ", cleanupErrors)
                    + ". Other tasks and the repository checkout were kept.");
        }

        _logger.LogInformation(
            "Task {TaskId} permanently deleted by {Actor}; {Runs} runs, {Events} run events, {Approvals} approvals and {Audits} retry audits removed.",
            taskId,
            TaskDeleteActors.Human,
            outcome.Removed!.Runs,
            outcome.Removed.RunEvents,
            outcome.Removed.Approvals,
            outcome.Removed.RetryGuidanceAudits);

        return TaskDeleteResult.Success(taskId, outcome.Removed!);
    }

    private static async Task<Eligibility> EvaluateEligibilityAsync(
        AtriumDbContext db,
        TaskItem task,
        DateTimeOffset now,
        IReadOnlyList<Run>? lockedRuns,
        CancellationToken cancellationToken)
    {
        if (lockedRuns is not null)
        {
            var active = lockedRuns
                .Where(run => ActiveRunStatuses.Contains(run.Status))
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .FirstOrDefault();
            if (active is not null)
            {
                return new Eligibility(
                    TaskDeleteError.ActiveRun,
                    $"Run {ShortId(active.Id)} is {active.Status} for \"{task.Title}\". Stop the run and wait until it ends before deleting the task.");
            }
        }
        else
        {
            var active = await db.Runs
                .AsNoTracking()
                .Where(run => run.TaskId == task.Id && ActiveRunStatuses.Contains(run.Status))
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.Id)
                .Select(run => new { run.Id, run.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (active is not null)
            {
                return new Eligibility(
                    TaskDeleteError.ActiveRun,
                    $"Run {ShortId(active.Id)} is {active.Status} for \"{task.Title}\". Stop the run and wait until it ends before deleting the task.");
            }
        }

        if (!string.IsNullOrWhiteSpace(task.LeaseOwner) &&
            task.LeaseUntil is { } leaseUntil &&
            leaseUntil > now)
        {
            return new Eligibility(
                TaskDeleteError.LiveLease,
                $"The supervisor holds a live lease on \"{task.Title}\" until {leaseUntil:O}. Stop the loop or wait for the lease to expire before deleting the task.");
        }

        if (task.DecisionClaimToken is not null &&
            task.DecisionClaimUntil is { } claimUntil &&
            claimUntil > now)
        {
            return new Eligibility(
                TaskDeleteError.ActiveDecisionClaim,
                $"A review decision is in progress for \"{task.Title}\" until {claimUntil:O}. Wait for it to finish before deleting the task.");
        }

        if (task.Status == WorkItemStatus.Running)
        {
            return new Eligibility(
                TaskDeleteError.TaskRunning,
                $"Task \"{task.Title}\" is Running. Wait for the run to end before deleting it.");
        }

        if (task.Status == WorkItemStatus.Review)
        {
            return new Eligibility(
                TaskDeleteError.TaskInReview,
                $"Task \"{task.Title}\" is in Review. Finish or resolve the review before deleting it.");
        }

        if (await db.TaskItems.AsNoTracking().AnyAsync(
                child => child.ParentTaskId == task.Id,
                cancellationToken))
        {
            return new Eligibility(
                TaskDeleteError.GoalHasChildren,
                $"Task \"{task.Title}\" is a goal with child tasks. Delete or move its child tasks first.");
        }

        if (!Enum.IsDefined(task.Kind))
        {
            return new Eligibility(
                TaskDeleteError.UnsupportedTaskKind,
                $"Task \"{task.Title}\" has a kind that cannot be deleted safely ({task.Kind}).");
        }

        if (task.Kind == TaskKind.DesignStudy)
        {
            var activePreview = await db.DesignPreviewSessions
                .AsNoTracking()
                .Where(session =>
                    session.Study.TaskId == task.Id &&
                    ActivePreviewStatuses.Contains(session.Status))
                .OrderBy(session => session.StartedAt)
                .ThenBy(session => session.Id)
                .Select(session => new { session.Id, session.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (activePreview is not null)
            {
                return new Eligibility(
                    TaskDeleteError.DesignPreviewActive,
                    $"Design study for \"{task.Title}\" has an active live preview ({activePreview.Status}). Stop the preview before deleting the task.");
            }
        }

        return new Eligibility(TaskDeleteError.None, null);
    }

    private async Task<int> RemoveOwnedDesignRowsAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        // When an implementation task is deleted, its study survives and loses the link. The FK is
        // SetNull as a backstop; the explicit update keeps the row state authoritative before the
        // design rows are touched.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "DesignStudies"
            SET "ImplementationTaskId" = NULL
            WHERE "ImplementationTaskId" = {taskId}
            """,
            cancellationToken);

        var studyId = await db.DesignStudies
            .AsNoTracking()
            .Where(study => study.TaskId == taskId)
            .Select(study => (Guid?)study.Id)
            .SingleOrDefaultAsync(cancellationToken);

        if (studyId is not { } id)
        {
            return 0;
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "SourceDesignStudyId" = NULL
            WHERE "SourceDesignStudyId" = {id}
            """,
            cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "DesignPreviewSessions" WHERE "StudyId" = {id}""",
            cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "DesignDecisions" WHERE "StudyId" = {id}""",
            cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "DesignComments" WHERE "StudyId" = {id}""",
            cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "DesignVariants" WHERE "StudyId" = {id}""",
            cancellationToken);
        return await db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "DesignStudies" WHERE "Id" = {id}""",
            cancellationToken);
    }

    private async Task<int> RemoveOwnedAuditRowsAsync(
        AtriumDbContext db,
        Guid taskId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Removing a remediation task clears the finding's task link and reopens it so it can be
        // remediated again; removing an audit task removes its report and findings.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "AuditFindings"
            SET "RemediationTaskId" = NULL,
                "Status" = {nameof(AuditFindingStatus.Open)},
                "UpdatedAt" = {now}
            WHERE "RemediationTaskId" = {taskId}
            """,
            cancellationToken);

        var auditIds = await db.ProjectAudits
            .AsNoTracking()
            .Where(audit => audit.AuditTaskId == taskId)
            .Select(audit => audit.Id)
            .ToListAsync(cancellationToken);
        if (auditIds.Count == 0)
        {
            return 0;
        }

        foreach (var auditId in auditIds)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "AuditFindings" WHERE "ProjectAuditId" = {auditId}""",
                cancellationToken);
        }

        foreach (var auditId in auditIds)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "ProjectAudits" WHERE "Id" = {auditId}""",
                cancellationToken);
        }

        return auditIds.Count;
    }

    private static async Task CleanStaleTaskReferencesAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems" AS target
            SET "DependsOnTaskIds" = COALESCE((
                SELECT jsonb_agg(element.value ORDER BY element.ordinality)
                FROM jsonb_array_elements_text(target."DependsOnTaskIds") WITH ORDINALITY AS element(value, ordinality)
                WHERE element.value::uuid <> {taskId}
            ), '[]'::jsonb)
            WHERE target."Id" <> {taskId}
              AND EXISTS (
                  SELECT 1
                  FROM jsonb_array_elements_text(target."DependsOnTaskIds") AS existing(value)
                  WHERE existing.value::uuid = {taskId}
              )
            """,
            cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TemporaryBoosts" AS target
            SET "TaskSetTaskIds" = COALESCE((
                SELECT jsonb_agg(element.value ORDER BY element.ordinality)
                FROM jsonb_array_elements_text(target."TaskSetTaskIds") WITH ORDINALITY AS element(value, ordinality)
                WHERE element.value::uuid <> {taskId}
            ), '[]'::jsonb)
            WHERE EXISTS (
                SELECT 1
                FROM jsonb_array_elements_text(target."TaskSetTaskIds") AS existing(value)
                WHERE existing.value::uuid = {taskId}
            )
            """,
            cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskRecoveries"
            SET "TriageTaskId" = NULL
            WHERE "TriageTaskId" = {taskId}
            """,
            cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskRecoveries"
            SET "TriageRunId" = NULL
            WHERE "TriageRunId" IN (SELECT "Id" FROM "Runs" WHERE "TaskId" = {taskId})
            """,
            cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskRecoveries" AS target
            SET "RemediationTaskIds" = COALESCE((
                SELECT jsonb_agg(element.value ORDER BY element.ordinality)
                FROM jsonb_array_elements_text(target."RemediationTaskIds") WITH ORDINALITY AS element(value, ordinality)
                WHERE element.value::uuid <> {taskId}
            ), '[]'::jsonb)
            WHERE EXISTS (
                SELECT 1
                FROM jsonb_array_elements_text(target."RemediationTaskIds") AS existing(value)
                WHERE existing.value::uuid = {taskId}
            )
            """,
            cancellationToken);
    }

    private async Task<List<string>> RemoveWorkspaceArtifactsAsync(
        Project project,
        IReadOnlyList<RunArtifact> runs,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        var seenWorktrees = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            if (string.IsNullOrWhiteSpace(run.WorktreePath))
            {
                continue;
            }

            var path = run.WorktreePath.Trim();
            if (!seenWorktrees.Add(path))
            {
                continue;
            }

            // A local missing path is already clean. A worker-owned path lives on the worker, so
            // the remote remove is the authority and is still sent.
            if (run.WorkerId is null && !Directory.Exists(path))
            {
                continue;
            }

            try
            {
                var branch = runs
                    .FirstOrDefault(candidate =>
                        string.Equals(candidate.WorktreePath?.Trim(), path, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(candidate.BranchName))
                    ?.BranchName ?? string.Empty;
                var handle = new WorktreeHandle(path, branch, string.Empty, run.WorkerId);
                await worktrees.RemoveAsync(handle, force: true, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"worktree '{path}': {ex.Message}");
            }
        }

        // Branches are deleted only after the worktree removal step. Only the task's own local
        // atrium/<taskId> branch names are targets; another task's branch is never touched.
        var canonicalBranch = "atrium/" + taskId.ToString("N");
        var branchWorkers = runs
            .Where(run => !string.IsNullOrWhiteSpace(run.BranchName) && IsTaskBranch(taskId, run.BranchName!))
            .GroupBy(run => run.BranchName!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().WorkerId, StringComparer.Ordinal);
        var branches = new HashSet<string>(branchWorkers.Keys, StringComparer.Ordinal) { canonicalBranch };

        foreach (var branch in branches.OrderBy(name => name, StringComparer.Ordinal))
        {
            var workerId = branchWorkers.GetValueOrDefault(branch);
            try
            {
                await worktrees.DeleteBranchAsync(
                    project,
                    branch,
                    force: true,
                    cancellationToken,
                    workerId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"branch '{branch}': {ex.Message}");
            }
        }

        // The producers write Guid "N" folders (.atrium/evidence/<runId:N> by
        // ReviewEvidenceStore and .atrium/intake/<taskId:N> by TaskIntakeService). Older or
        // hand-created artifacts may use the default "D" (hyphenated) folder name, so both safe
        // variants of this id are cleaned; nothing outside the strict descendant is touched.
        var evidenceRoot = EvidenceRoot(project);
        foreach (var run in runs.OrderBy(run => run.Id))
        {
            foreach (var name in ArtifactDirectoryNames(run.Id))
            {
                if (!TryDeleteArtifactDirectory(evidenceRoot, name, out var error) &&
                    error is not null)
                {
                    errors.Add(error);
                }
            }
        }

        var intakeRoot = IntakeRoot(project);
        foreach (var name in ArtifactDirectoryNames(taskId))
        {
            if (!TryDeleteArtifactDirectory(intakeRoot, name, out var intakeError) &&
                intakeError is not null)
            {
                errors.Add(intakeError);
            }
        }

        return errors;
    }

    private static bool TryValidateWorktreePaths(
        Project project,
        IReadOnlyList<RunArtifact> runs,
        out string? error)
    {
        error = null;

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
                path = Path.GetFullPath(run.WorktreePath!.Trim());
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

            if (!IsSameOrDescendant(path, worktreeRoot) || AreEquivalent(path, worktreeRoot))
            {
                error = $"recorded worktree path '{path}' is outside the project worktree root '{worktreeRoot}'.";
                return false;
            }
        }

        return true;
    }

    private static bool TryDeleteArtifactDirectory(string root, string name, out string? error)
    {
        error = null;
        string fullRoot;
        string path;
        try
        {
            fullRoot = Path.GetFullPath(root);
            path = Path.GetFullPath(Path.Combine(fullRoot, name));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            error = $"artifact path under '{root}' is not valid: {ex.Message}";
            return false;
        }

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

    private static int CountRecordedWorktrees(IReadOnlyList<RunArtifact> runs) =>
        runs
            .Where(run => !string.IsNullOrWhiteSpace(run.WorktreePath))
            .Select(run => run.WorktreePath!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Count();

    private static int CountRecordedBranches(Guid taskId, IReadOnlyList<RunArtifact> runs)
    {
        var branches = runs
            .Where(run => !string.IsNullOrWhiteSpace(run.BranchName) && IsTaskBranch(taskId, run.BranchName!))
            .Select(run => run.BranchName!.Trim())
            .ToHashSet(StringComparer.Ordinal);
        branches.Add("atrium/" + taskId.ToString("N"));
        return branches.Count;
    }

    private static int CountExistingEvidenceDirectories(Project project, IReadOnlyList<RunArtifact> runs)
    {
        var root = EvidenceRoot(project);
        return runs.Sum(run => CountExistingArtifactDirectories(root, run.Id));
    }

    private static int CountExistingArtifactDirectories(string root, Guid id) =>
        ArtifactDirectoryNames(id).Count(name => ExistingDirectory(Path.Combine(root, name)));

    private static IEnumerable<string> ArtifactDirectoryNames(Guid id)
    {
        yield return id.ToString("N");
        yield return id.ToString("D");
    }

    private static bool ExistingDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsTaskBranch(Guid taskId, string branch)
    {
        const string prefix = "atrium/";
        var trimmed = branch.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var key = trimmed[prefix.Length..];
        return Guid.TryParse(key, out var parsed) && parsed == taskId;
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

    private static string ShortId(Guid id) => id.ToString("N")[..8];

    private sealed record Eligibility(TaskDeleteError Error, string? Message);

    private sealed record RunArtifact(
        Guid Id,
        string? WorktreePath,
        string? BranchName,
        Guid? WorkerId);

    private sealed record DeleteTransaction(
        TaskDeleteError Error,
        string? Message,
        TaskDeleteRemoved? Removed,
        Project? Project,
        IReadOnlyList<RunArtifact>? Runs,
        Guid? ParentTaskId);
}
