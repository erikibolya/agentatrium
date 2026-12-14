using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data.Queue;

/// <summary>
/// The one progressability predicate shared by supervisor keep-alive and platform maintenance. A
/// stopped loop may only be restarted when its next tick has a branch that can actually progress:
/// a Ready task the queue could claim now under the exact claim predicate, or a Review task whose
/// latest run succeeded and that the review policy can advance. Archived projects never qualify.
/// </summary>
/// <remarks>
/// The Ready branch delegates to <see cref="ITaskQueue.HasClaimableWorkAsync"/> so there is no
/// second, weaker queue predicate. The Review branch mirrors the supervisor's
/// <c>FindReviewToAdvanceAsync</c> policy: no verdict yet (crash recovery) or an unreadable payload
/// is actionable because the idempotent gate turns a missing verdict into a reviewer session and an
/// unreadable payload into a typed terminal block; Reject and Error retry; Approve waits for a human
/// unless the project is autonomous.
/// </remarks>
public static class ProjectWorkAvailability
{
    public static async Task<bool> HasProgressableWorkAsync(
        IDbContextFactory<AtriumDbContext> factory,
        ITaskQueue queue,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(queue);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.ArchivedAt, row.ReviewMode })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null || project.ArchivedAt is not null)
        {
            return false;
        }

        if (await queue.HasClaimableWorkAsync(projectId, cancellationToken))
        {
            return true;
        }

        return await HasActionableReviewAsync(
            db,
            projectId,
            project.ReviewMode,
            now,
            cancellationToken);
    }

    private static async Task<bool> HasActionableReviewAsync(
        AtriumDbContext db,
        Guid projectId,
        ReviewMode reviewMode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var rows = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId &&
                task.Status == WorkItemStatus.Review &&
                task.AvailableAt <= now)
            .Select(task => new
            {
                LatestRun = task.Runs
                    .OrderByDescending(run => run.Attempt)
                    .ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => new
                    {
                        run.Status,
                        HasReview = run.Approvals.Any(approval =>
                            approval.Kind == ReviewSchema.ReviewKind),
                        HasDecision = run.Approvals.Any(approval =>
                            approval.Kind == ReviewSchema.DecisionKind),
                        ReviewPayloadJson = run.Approvals
                            .Where(approval => approval.Kind == ReviewSchema.ReviewKind)
                            .OrderByDescending(approval => approval.CreatedAt)
                            .ThenByDescending(approval => approval.Id)
                            .Select(approval => approval.PayloadJson)
                            .FirstOrDefault()
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return rows.Any(row =>
            row.LatestRun is { Status: RunStatus.Succeeded } latest &&
            !latest.HasDecision &&
            IsActionable(
                ReviewJson.Deserialize<ReviewApprovalPayload>(latest.ReviewPayloadJson),
                latest.HasReview,
                reviewMode));
    }

    private static bool IsActionable(
        ReviewApprovalPayload? review,
        bool hasReview,
        ReviewMode reviewMode)
    {
        if (!hasReview || review?.Verdict is null)
        {
            // Crash recovery or a corrupt payload: the idempotent gate either writes the missing
            // verdict or turns the unreadable payload into a typed terminal block for a human.
            return true;
        }

        return review.Verdict switch
        {
            ReviewVerdict.Approve => reviewMode == ReviewMode.Autonomous,
            ReviewVerdict.Reject => true,
            ReviewVerdict.Error => true,
            _ => false
        };
    }
}
