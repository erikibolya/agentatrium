using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Data;

/// <inheritdoc cref="IGoalStatusReconciler" />
/// <remarks>
/// Every write is a conditional row update guarded by the status the reconciliation read. A tick,
/// a lifecycle transition and a board action can therefore race: the first writer wins and the
/// loser observes that the row already moved and writes nothing. Repeating the pass is a no-op
/// because a goal that already agrees with its children is never updated, so the timestamp of a
/// completed goal is not bumped by later ticks.
/// </remarks>
public sealed class GoalStatusReconciler(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    ILogger<GoalStatusReconciler> logger) : IGoalStatusReconciler
{
    public async Task<GoalStatusChange?> ReconcileParentAsync(
        Guid childTaskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var parentId = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == childTaskId)
            .Select(task => task.ParentTaskId)
            .SingleOrDefaultAsync(cancellationToken);

        return parentId is { } goalId
            ? await ReconcileGoalCoreAsync(db, goalId, time.GetUtcNow(), cancellationToken)
            : null;
    }

    public async Task<GoalStatusChange?> ReconcileGoalAsync(
        Guid goalId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReconcileGoalCoreAsync(db, goalId, time.GetUtcNow(), cancellationToken);
    }

    public async Task<IReadOnlyList<GoalStatusChange>> ReconcileForTaskAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var changes = new List<GoalStatusChange>();

        var parentId = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => task.ParentTaskId)
            .SingleOrDefaultAsync(cancellationToken);

        // The task may be a nested goal: correct its own projection first, then the goal above it.
        if (await ReconcileGoalCoreAsync(db, taskId, now, cancellationToken) is { } own)
        {
            changes.Add(own);
        }

        if (parentId is { } goalId && goalId != taskId &&
            await ReconcileGoalCoreAsync(db, goalId, now, cancellationToken) is { } parent)
        {
            changes.Add(parent);
        }

        return changes;
    }

    public async Task<IReadOnlyList<GoalStatusChange>> ReconcileProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var goalIds = await ContradictingGoalIdsAsync(db, projectId, cancellationToken);

        return await ReconcileGoalsAsync(db, goalIds, cancellationToken);
    }

    public async Task<IReadOnlyList<GoalStatusChange>> ReconcileAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var goalIds = await ContradictingGoalIdsAsync(db, projectId: null, cancellationToken);

        return await ReconcileGoalsAsync(db, goalIds, cancellationToken);
    }

    /// <summary>
    /// The goals that actually contradict their children, so a healthy tick does not read and
    /// update every goal row. The predicate mirrors <see cref="ParentGoalStatusRule.Next"/>: a
    /// Done goal with an open child, or a non-Done/non-Cancelled goal with no open child.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> ContradictingGoalIdsAsync(
        AtriumDbContext db,
        Guid? projectId,
        CancellationToken cancellationToken)
    {
        var children = db.TaskItems
            .AsNoTracking()
            .Where(task => task.ParentTaskId != null);

        if (projectId is { } selectedProjectId)
        {
            children = children.Where(task => task.ProjectId == selectedProjectId);
        }

        var goalIds = children
            .Select(task => task.ParentTaskId!.Value)
            .Distinct();

        return await goalIds
            .Where(goalId => db.TaskItems.Any(goal =>
                goal.Id == goalId &&
                ((goal.Status == WorkItemStatus.Done &&
                  db.TaskItems.Any(child =>
                      child.ParentTaskId == goal.Id &&
                      child.Status != WorkItemStatus.Done &&
                      child.Status != WorkItemStatus.Cancelled))
                 ||
                 (goal.Status != WorkItemStatus.Done &&
                  goal.Status != WorkItemStatus.Cancelled &&
                  !db.TaskItems.Any(child =>
                      child.ParentTaskId == goal.Id &&
                      child.Status != WorkItemStatus.Done &&
                      child.Status != WorkItemStatus.Cancelled)))))
            .ToListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<GoalStatusChange>> ReconcileGoalsAsync(
        AtriumDbContext db,
        IReadOnlyList<Guid> goalIds,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var changes = new List<GoalStatusChange>();

        foreach (var goalId in goalIds)
        {
            if (await ReconcileGoalCoreAsync(db, goalId, now, cancellationToken) is { } change)
            {
                changes.Add(change);
            }
        }

        return changes;
    }

    private async Task<GoalStatusChange?> ReconcileGoalCoreAsync(
        AtriumDbContext db,
        Guid goalId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var goal = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == goalId)
            .Select(task => new { task.Status })
            .SingleOrDefaultAsync(cancellationToken);

        if (goal is null)
        {
            return null;
        }

        var childStatuses = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ParentTaskId == goalId)
            .Select(task => task.Status)
            .ToListAsync(cancellationToken);

        var target = ParentGoalStatusRule.Next(goal.Status, childStatuses);
        if (target is not { } status)
        {
            return null;
        }

        var currentName = goal.Status.ToString();
        var statusName = status.ToString();
        var doneTarget = status == WorkItemStatus.Done;
        DateTimeOffset? completedAt = doneTarget ? now : null;

        // The write is guarded by both the status the rule read and the child state it derived
        // from. A child opened or closed between the read and this update therefore never gets a
        // contradictory parent: the update matches zero rows, the row keeps its current status and
        // the next tick re-evaluates it. Only the parent row is touched.
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = {statusName},
                "CompletedAt" = {completedAt},
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL,
                "ClaimedAgentId" = NULL,
                "StopReason" = NULL,
                "StopDetail" = NULL
            WHERE "Id" = {goalId}
              AND "Status" = {currentName}
              AND (
                ({doneTarget} AND NOT EXISTS (
                    SELECT 1 FROM "TaskItems" AS "open_child"
                    WHERE "open_child"."ParentTaskId" = {goalId}
                      AND "open_child"."Status" <> {nameof(WorkItemStatus.Done)}
                      AND "open_child"."Status" <> {nameof(WorkItemStatus.Cancelled)}))
                OR
                (NOT {doneTarget} AND EXISTS (
                    SELECT 1 FROM "TaskItems" AS "open_child"
                    WHERE "open_child"."ParentTaskId" = {goalId}
                      AND "open_child"."Status" <> {nameof(WorkItemStatus.Done)}
                      AND "open_child"."Status" <> {nameof(WorkItemStatus.Cancelled)}))
              )
            """,
            cancellationToken);

        if (rows != 1)
        {
            // Another writer changed the parent or one of its children between the read and this
            // conditional update. That writer either applied the same rule or a human moved the
            // task; neither is ours to overwrite, and the next tick re-evaluates the row.
            logger.LogDebug(
                "Goal {GoalId} changed before the parent-status reconciliation could write {Target}; leaving the newer status in place.",
                goalId,
                statusName);

            return null;
        }

        var openChildren = childStatuses.Count(ParentGoalStatusRule.IsOpen);
        logger.LogInformation(
            "Goal {GoalId} reconciled {From} -> {To} from {ChildCount} child task(s), {OpenCount} still open.",
            goalId,
            currentName,
            statusName,
            childStatuses.Count,
            openChildren);

        return new GoalStatusChange(goalId, goal.Status, status, completedAt);
    }
}
