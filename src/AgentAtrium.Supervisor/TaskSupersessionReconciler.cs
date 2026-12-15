using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Supervisor;

/// <summary>One blocked task that was closed because its merged work is already on the default branch.</summary>
public sealed record SupersededTaskChange(
    Guid TaskId,
    WorkItemStatus From,
    WorkItemStatus To,
    string Evidence,
    string? CommitSha,
    string? BranchName);

/// <summary>
/// Closes blocked tasks whose retained branch or latest reviewed commit is already an ancestor of
/// the project default branch. It runs after every successful review merge so a duplicate or
/// superseded task does not wait for a human to resolve a block whose work has already landed.
/// </summary>
public interface ITaskSupersessionReconciler
{
    /// <summary>
    /// Reconciles every blocked task in <paramref name="projectId"/> against the merged default
    /// branch. A task is closed only when its branch tip (or, when the branch is gone, its latest
    /// run commit) is proven to be an ancestor and its recorded worktree is clean. Unmerged work is
    /// never closed.
    /// </summary>
    Task<IReadOnlyList<SupersededTaskChange>> ReconcileAfterMergeAsync(
        Guid projectId,
        Guid mergedRunId,
        string mergeCommitSha,
        string defaultBranch,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="ITaskSupersessionReconciler" />
public sealed class TaskSupersessionReconciler(
    IDbContextFactory<AtriumDbContext> factory,
    IWorktreeService worktrees,
    IRunEventSink events,
    TimeProvider time,
    ILogger<TaskSupersessionReconciler> logger,
    IGoalStatusReconciler? goalStatus = null) : ITaskSupersessionReconciler
{
    public const string EventType = "task.superseded";
    private const int DetailCapBytes = 4 * 1024;

    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    public async Task<IReadOnlyList<SupersededTaskChange>> ReconcileAfterMergeAsync(
        Guid projectId,
        Guid mergedRunId,
        string mergeCommitSha,
        string defaultBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBranch);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return [];
        }

        var mergedTaskId = await db.Runs
            .AsNoTracking()
            .Where(row => row.Id == mergedRunId)
            .Select(row => (Guid?)row.TaskId)
            .SingleOrDefaultAsync(cancellationToken);

        var candidates = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId &&
                           task.Status == WorkItemStatus.Blocked &&
                           (mergedTaskId == null || task.Id != mergedTaskId.Value))
            .Select(task => new CandidateTask(task.Id))
            .ToListAsync(cancellationToken);

        var changes = new List<SupersededTaskChange>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var run = await LoadLatestRunAsync(db, candidate.TaskId, cancellationToken);
            if (run is null)
            {
                continue;
            }

            if (await HasUncommittedWorkAsync(project, run, cancellationToken))
            {
                continue;
            }

            var evidence = await FindMergeEvidenceAsync(project, run, cancellationToken);
            if (evidence is null)
            {
                continue;
            }

            var change = await CloseAsync(
                candidate.TaskId,
                run,
                evidence,
                mergedRunId,
                mergeCommitSha,
                defaultBranch,
                cancellationToken);

            if (change is not null)
            {
                changes.Add(change);
                await ReconcileGoalQuietlyAsync(candidate.TaskId);
            }
        }

        return changes;
    }

    private static async Task<CandidateRun?> LoadLatestRunAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == taskId)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new CandidateRun(
                row.Id,
                row.Status,
                row.CommitSha,
                row.BranchName,
                row.WorktreePath,
                row.WorkerId))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// A retained worktree with uncommitted files can contain work that never reached the branch.
    /// Such a task must stay blocked; the reconciliation never discards unmerged evidence.
    /// </summary>
    private async Task<bool> HasUncommittedWorkAsync(
        Project project,
        CandidateRun run,
        CancellationToken cancellationToken)
    {
        _ = project;

        if (string.IsNullOrWhiteSpace(run.WorktreePath))
        {
            return false;
        }

        try
        {
            var handle = new WorktreeHandle(
                run.WorktreePath,
                run.BranchName ?? string.Empty,
                string.Empty,
                run.WorkerId);

            return await worktrees.IsDirtyAsync(handle, cancellationToken);
        }
        catch (WorktreeException ex) when (
            ex.Reason is WorktreeFailureReason.WorktreeNotFound or
            WorktreeFailureReason.InvalidRepository)
        {
            // A pruned or already-missing checkout has no uncommitted work to protect.
            return false;
        }
        catch (WorktreeException ex)
        {
            logger.LogDebug(
                ex,
                "Superseded-task reconciliation could not inspect run {RunId}'s worktree {WorktreePath}; the task stays blocked.",
                run.Id,
                run.WorktreePath);
            return true;
        }
    }

    /// <summary>
    /// The latest branch tip is the evidence when the branch still exists: it must be an ancestor
    /// of the default branch, even if an older run commit already is. When the branch was pruned,
    /// the latest run commit is used instead.
    /// </summary>
    private async Task<MergeEvidence?> FindMergeEvidenceAsync(
        Project project,
        CandidateRun run,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(run.BranchName))
        {
            try
            {
                var tip = await worktrees.ResolveBranchHeadAsync(
                    project,
                    run.BranchName,
                    cancellationToken,
                    run.WorkerId);

                if (tip is not null)
                {
                    if (!await worktrees.IsCommitAncestorOfDefaultBranchAsync(
                            project,
                            tip,
                            cancellationToken,
                            run.WorkerId))
                    {
                        return null;
                    }

                    // The branch tip is merged, but the run's own commit can still be unmerged if
                    // the branch was reset around it. Never close a task while that commit has not
                    // landed on the default branch.
                    if (!string.IsNullOrWhiteSpace(run.CommitSha) &&
                        !string.Equals(run.CommitSha, tip, StringComparison.OrdinalIgnoreCase) &&
                        !await worktrees.IsCommitAncestorOfDefaultBranchAsync(
                            project,
                            run.CommitSha,
                            cancellationToken,
                            run.WorkerId))
                    {
                        return null;
                    }

                    return new MergeEvidence(tip, run.BranchName);
                }
            }
            catch (WorktreeException ex)
            {
                logger.LogDebug(
                    ex,
                    "Superseded-task reconciliation could not read branch {Branch} for run {RunId}; the task stays blocked.",
                    run.BranchName,
                    run.Id);
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(run.CommitSha))
        {
            return null;
        }

        try
        {
            return await worktrees.IsCommitAncestorOfDefaultBranchAsync(
                project,
                run.CommitSha,
                cancellationToken,
                run.WorkerId)
                ? new MergeEvidence(run.CommitSha, run.BranchName)
                : null;
        }
        catch (WorktreeException ex)
        {
            logger.LogDebug(
                ex,
                "Superseded-task reconciliation could not prove run {RunId}'s commit {CommitSha} is merged; the task stays blocked.",
                run.Id,
                run.CommitSha);
            return null;
        }
    }

    private async Task<SupersededTaskChange?> CloseAsync(
        Guid taskId,
        CandidateRun run,
        MergeEvidence evidence,
        Guid mergedRunId,
        string mergeCommitSha,
        string defaultBranch,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var target = run.Status == RunStatus.Succeeded
            ? WorkItemStatus.Done
            : WorkItemStatus.Cancelled;
        var targetName = target.ToString();
        var stopReason = target == WorkItemStatus.Cancelled
            ? TaskStopReason.Superseded.ToString()
            : null;
        var detail = Cap(
            $"Superseded by merged run {mergedRunId} into '{defaultBranch}' at {ShortSha(mergeCommitSha)}. " +
            $"The task's {evidence.Describe()} is already on the default branch; the branch and worktree were kept.",
            DetailCapBytes);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = {targetName},
                "CompletedAt" = {now},
                "StopReason" = {stopReason},
                "StopDetail" = {detail},
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL,
                "ClaimedAgentId" = NULL,
                "DecisionClaimToken" = NULL,
                "DecisionClaimUntil" = NULL
            WHERE "Id" = {taskId}
              AND "Status" = {nameof(WorkItemStatus.Blocked)}
            """,
            cancellationToken);

        if (rows != 1)
        {
            logger.LogDebug(
                "Task {TaskId} changed before the superseded reconciliation could close it; leaving the newer status in place.",
                taskId);
            return null;
        }

        await EmitQuietlyAsync(
            run.Id,
            new
            {
                taskId,
                from = nameof(WorkItemStatus.Blocked),
                to = targetName,
                actor = "supervisor",
                reason = "Superseded",
                mergedRunId,
                mergeCommitSha,
                defaultBranch,
                evidence = new
                {
                    commitSha = evidence.CommitSha,
                    branch = evidence.BranchName
                },
                stopReason
            });

        logger.LogInformation(
            "Task {TaskId} closed as superseded ({Target}): {Evidence} is already on {DefaultBranch} at {MergeCommit}.",
            taskId,
            targetName,
            evidence.Describe(),
            defaultBranch,
            ShortSha(mergeCommitSha));

        return new SupersededTaskChange(
            taskId,
            WorkItemStatus.Blocked,
            target,
            evidence.Describe(),
            evidence.CommitSha,
            evidence.BranchName);
    }

    private async Task EmitQuietlyAsync(Guid runId, object payload)
    {
        try
        {
            await events.EmitAsync(runId, EventType, payload, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The {EventType} event for run {RunId} could not be persisted; the task status is the primary evidence.",
                EventType,
                runId);
        }
    }

    private async Task ReconcileGoalQuietlyAsync(Guid taskId)
    {
        try
        {
            await _goalStatus.ReconcileForTaskAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after closing task {TaskId} as superseded failed; the supervisor tick retries the same rule.",
                taskId);
        }
    }

    private static string ShortSha(string sha) =>
        string.IsNullOrWhiteSpace(sha) || sha.Length <= 12 ? sha : sha[..12];

    private static string Cap(string value, int maxBytes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (System.Text.Encoding.UTF8.GetByteCount(builder.ToString()) + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            builder.Append(rune);
        }

        return builder.ToString();
    }

    private sealed record CandidateTask(Guid TaskId);

    private sealed record CandidateRun(
        Guid Id,
        RunStatus Status,
        string? CommitSha,
        string? BranchName,
        string? WorktreePath,
        Guid? WorkerId);

    private sealed record MergeEvidence(string CommitSha, string? BranchName)
    {
        public string Describe() =>
            string.IsNullOrWhiteSpace(BranchName)
                ? $"commit {ShortSha(CommitSha)}"
                : $"branch '{BranchName}' at {ShortSha(CommitSha)}";
    }
}
