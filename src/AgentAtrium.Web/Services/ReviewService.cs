using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Reads the persisted review state and applies a human decision through the shared supervisor
/// coordinator. Approve merges the run branch into the project default branch, moves the task to
/// Done and then prunes; reject returns an approved task to Ready (or Blocked at the attempt
/// budget) with feedback. Reviewer-rejected and reviewer-errored runs are retried automatically
/// and never offer a human approval.
/// </summary>
public interface IReviewService
{
    Task<ReviewView?> GetAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<ReviewDecisionResult> DecideAsync(
        Guid runId,
        ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ReviewService(
    IDbContextFactory<AtriumDbContext> factory,
    IReviewDecisionCoordinator decisions,
    IProjectAccess? access = null) : IReviewService
{
    public const string HumanActor = ReviewActors.Human;

    public async Task<ReviewView?> GetAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        var accessCheck = access is null
            ? null
            : await access.CheckRunAsync(runId, ProjectCapability.Read, cancellationToken);
        if (accessCheck is { Allowed: false })
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var context = await LoadContextAsync(db, runId, cancellationToken);
        if (context is null)
        {
            return null;
        }

        var approvals = await LoadApprovalsAsync(db, runId, cancellationToken);
        var view = BuildView(context, approvals);

        // A stale run can never be decided; do not offer the controls for it even though its task
        // may be back in Review for a newer attempt.
        var latestRunId = await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == context.Task.Id)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var canReview = accessCheck?.CanReview ?? true;
        return latestRunId == runId
            ? view with { CanDecide = view.CanDecide && canReview }
            : view with { CanDecide = false, IsLatestRun = false };
    }

    public async Task<ReviewDecisionResult> DecideAsync(
        Guid runId,
        ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default)
    {
        if (access is not null)
        {
            var accessCheck = await access.CheckRunAsync(
                runId,
                ProjectCapability.ReviewDecision,
                cancellationToken);
            if (!accessCheck.Allowed)
            {
                // A non-member sees the same answer as an unknown run. A member without
                // CanReview gets an explicit refusal that the API maps to 403.
                return accessCheck.Error is ProjectAccessError.NotMember or ProjectAccessError.ProjectNotFound
                    ? ReviewDecisionResult.Failure(
                        ReviewDecisionError.RunNotFound,
                        UiText.Review.DecisionNotApplied)
                    : ReviewDecisionResult.Failure(
                        ReviewDecisionError.Forbidden,
                        UiText.Messages.ReviewPermissionRequired);
            }
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var autonomySessionId = await db.Runs
                .AsNoTracking()
                .Where(row => row.Id == runId)
                .Select(row => row.Task.AutonomySessionId)
                .FirstOrDefaultAsync(cancellationToken);

            if (autonomySessionId is { } sessionId)
            {
                return ReviewDecisionResult.Failure(
                    ReviewDecisionError.Conflict,
                    $"This run belongs to autonomy session {sessionId}; decide the feature on /autonomy/sessions/{sessionId}.");
            }
        }

        var outcome = await decisions.DecideAsync(runId, decision, actor, feedback, cancellationToken);
        if (!outcome.Succeeded)
        {
            return ReviewDecisionResult.Failure(
                Map(outcome.Failure),
                outcome.Message ?? UiText.Review.DecisionNotApplied);
        }

        var view = await GetAsync(runId, cancellationToken);
        return view is null
            ? ReviewDecisionResult.Failure(
                ReviewDecisionError.Unexpected,
                UiText.Review.DecisionAppliedNoRead)
            : ReviewDecisionResult.Success(view, outcome.Message);
    }

    private static ReviewDecisionError Map(ReviewDecisionFailure failure) => failure switch
    {
        ReviewDecisionFailure.RunNotFound => ReviewDecisionError.RunNotFound,
        ReviewDecisionFailure.ReviewPending => ReviewDecisionError.ReviewPending,
        ReviewDecisionFailure.InvalidState => ReviewDecisionError.InvalidState,
        ReviewDecisionFailure.Conflict => ReviewDecisionError.Conflict,
        ReviewDecisionFailure.MergeFailed => ReviewDecisionError.MergeFailed,
        ReviewDecisionFailure.PreflightFailed => ReviewDecisionError.PreflightFailed,
        ReviewDecisionFailure.Validation => ReviewDecisionError.Validation,
        ReviewDecisionFailure.SessionEnded => ReviewDecisionError.Conflict,
        _ => ReviewDecisionError.Unexpected
    };

    private static ReviewView BuildView(ReviewContext context, ApprovalSet approvals)
    {
        var reviewer = approvals.Review is null ? null : ReviewEvidence.FromApproval(approvals.Review);
        var decision = approvals.Decision is null ? null : ReviewDecisionEvidence.FromApproval(approvals.Decision);

        return new ReviewView(
            context.Run.Id,
            context.Task.Id,
            context.Task.Title,
            context.Task.Status,
            context.Run.Status,
            context.Task.Project.Name,
            context.Task.Project.DefaultBranch,
            CanDecide: context.Task.Status == WorkItemStatus.Review &&
                       context.Run.Status == RunStatus.Succeeded &&
                       context.Task.AutonomySessionId is null &&
                       reviewer?.Verdict == ReviewVerdict.Approve &&
                       decision is null,
            reviewer,
            decision);
    }

    private static async Task<ReviewContext?> LoadContextAsync(
        AtriumDbContext db,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await db.Runs
            .AsNoTracking()
            .Include(row => row.Task)
            .ThenInclude(task => task.Project)
            .SingleOrDefaultAsync(row => row.Id == runId, cancellationToken);

        return run is null ? null : new ReviewContext(run);
    }

    private static async Task<ApprovalSet> LoadApprovalsAsync(
        AtriumDbContext db,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(row => row.RunId == runId &&
                          (row.Kind == ReviewSchema.ReviewKind ||
                           row.Kind == ReviewSchema.DecisionKind))
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);

        return new ApprovalSet(
            approvals.Where(row => row.Kind == ReviewSchema.ReviewKind).LastOrDefault(),
            approvals.Where(row => row.Kind == ReviewSchema.DecisionKind).LastOrDefault());
    }

    private sealed record ReviewContext(Run Run)
    {
        public TaskItem Task => Run.Task;

        public Project Project => Run.Task.Project;
    }

    private sealed record ApprovalSet(Approval? Review, Approval? Decision);
}
