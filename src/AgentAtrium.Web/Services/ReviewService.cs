using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Reads and applies the human review decision. Approve merges the run branch into the project
/// default branch, moves the task to Done and then prunes the worktree/branch. Reject returns the
/// task to Ready (or Blocked at the attempt limit), keeps the worktree for inspection and carries
/// the feedback into the next prompt.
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
    IWorktreeService worktrees,
    IRunEventSink events,
    IOptions<SupervisorOptions> options,
    SupervisorSignal signal,
    SupervisorEvents supervisorEvents,
    TimeProvider time,
    ILogger<ReviewService> logger) : IReviewService
{
    public const string HumanActor = ProjectLoopActors.Human;
    public const string TransitionedEventType = "task.transitioned";
    private const int FeedbackCapBytes = 4 * 1024;
    private const int StopDetailCapBytes = 4 * 1024;

    public async Task<ReviewView?> GetAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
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

        return latestRunId == runId
            ? view
            : view with { CanDecide = false, IsLatestRun = false };
    }

    public async Task<ReviewDecisionResult> DecideAsync(
        Guid runId,
        ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var context = await LoadContextAsync(db, runId, cancellationToken);
        if (context is null)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.RunNotFound,
                $"No run exists with id {runId}.");
        }

        var approvals = await LoadApprovalsAsync(db, runId, cancellationToken);
        var existingDecision = approvals.Decision;

        if (existingDecision is not null)
        {
            var existingPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(existingDecision.PayloadJson);
            if (existingPayload is null)
            {
                return ReviewDecisionResult.Failure(
                    ReviewDecisionError.Conflict,
                    "A human decision is already persisted for this run but its payload could not be read; no action was applied.");
            }

            if (existingPayload.Decision != decision)
            {
                return ReviewDecisionResult.Failure(
                    ReviewDecisionError.Conflict,
                    $"This run was already {existingPayload.Decision.ToString().ToLowerInvariant()} by {existingPayload.Actor}; a second decision was not applied.");
            }

            // Idempotent repeat. The transition and merge are never re-applied. A previous prune
            // failure can still be retried here because the merge has already succeeded.
            var retriedPrune = false;
            if (decision == ReviewDecisionKind.Approve &&
                (!existingPayload.WorktreePruned || !existingPayload.BranchDeleted))
            {
                retriedPrune = true;
                var retry = await PruneAsync(context.Run, context.Task.Project, CancellationToken.None);
                existingPayload = existingPayload with
                {
                    WorktreePruned = retry.WorktreePruned,
                    BranchDeleted = retry.BranchDeleted,
                    PruneError = retry.Error
                };
                await UpdateDecisionPayloadAsync(existingDecision.Id, existingPayload, CancellationToken.None);

                if (retry.Error is not null)
                {
                    await EmitSafeAsync(
                        context.Run.Id,
                        "review.prune_failed",
                        new
                        {
                            decisionApprovalId = existingDecision.Id,
                            error = retry.Error,
                            retried = true
                        },
                        CancellationToken.None);
                }
                else
                {
                    await EmitSafeAsync(
                        context.Run.Id,
                        "review.pruned",
                        new
                        {
                            taskId = context.Task.Id,
                            decisionApprovalId = existingDecision.Id,
                            worktreePath = context.Run.WorktreePath,
                            branch = context.Run.BranchName,
                            branchDeleted = retry.BranchDeleted,
                            retried = true
                        },
                        CancellationToken.None);
                }
            }

            var reread = await GetAsync(runId, cancellationToken);
            var message = !retriedPrune
                ? "The decision was already applied; nothing changed."
                : existingPayload.PruneError is null
                    ? "The decision was already applied; the worktree and branch prune completed on retry."
                    : "The decision was already applied, but the worktree prune still failed: " + existingPayload.PruneError;

            return reread is null
                ? ReviewDecisionResult.Failure(ReviewDecisionError.Unexpected, "The decision was applied but the run could not be re-read.")
                : ReviewDecisionResult.Success(reread, message);
        }

        if (context.Task.Status != WorkItemStatus.Review)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.InvalidState,
                $"Task '{context.Task.Title}' is {context.Task.Status}, not Review; the decision was not applied.");
        }

        // A stale run must never be merged. If a newer attempt already exists for the task, this
        // run is no longer the review artifact even when the task is back in Review.
        var latestRunId = await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == context.Task.Id)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => row.Id)
            .FirstAsync(cancellationToken);

        if (latestRunId != context.Run.Id)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Conflict,
                $"A newer run ({latestRunId}) exists for task '{context.Task.Title}'; only the latest run can be decided.");
        }

        if (context.Run.Status != RunStatus.Succeeded)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.InvalidState,
                $"Run {context.Run.Id} is {context.Run.Status}, not Succeeded; only a succeeded run can be reviewed.");
        }

        // The approval row is the durable review.completed marker. Until the gate writes it (or an
        // error approval), a human must not decide: a rejection would miss the reviewer findings
        // and an approval would miss the reviewer evidence.
        if (approvals.Review is null)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.ReviewPending,
                $"The reviewer verdict for run {context.Run.Id} is not recorded yet; wait for review.completed before deciding.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.CommitSha) ||
            string.IsNullOrWhiteSpace(context.Run.BranchName) ||
            string.IsNullOrWhiteSpace(context.Run.WorktreePath))
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Validation,
                "The run has no commit, branch or worktree; it cannot be merged or retried from review.");
        }

        var reviewerPayload = approvals.Review is null
            ? null
            : ReviewJson.Deserialize<ReviewApprovalPayload>(approvals.Review.PayloadJson);

        return decision == ReviewDecisionKind.Approve
            ? await ApproveAsync(context, reviewerPayload, approvals.Review, actor, cancellationToken)
            : await RejectAsync(context, reviewerPayload, approvals.Review, actor, feedback, cancellationToken);
    }

    private async Task<ReviewDecisionResult> ApproveAsync(
        ReviewContext context,
        ReviewApprovalPayload? reviewerPayload,
        Approval? reviewerApproval,
        string actor,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;
        var project = task.Project;

        WorktreeMergeResult merge;
        try
        {
            merge = await worktrees.MergeIntoDefaultBranchAsync(
                project,
                run.BranchName!,
                run.CommitSha!,
                $"chore: merge reviewed run {run.BranchName}",
                cancellationToken);
        }
        catch (WorktreeException ex)
        {
            await EmitSafeAsync(
                run.Id,
                "review.merge_failed",
                new
                {
                    taskId = task.Id,
                    actor,
                    reason = ex.Reason.ToString(),
                    error = ex.Message,
                    gitStderr = ex.GitStderr,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch
                },
                CancellationToken.None);

            return ReviewDecisionResult.Failure(
                ReviewDecisionError.MergeFailed,
                $"The review was not applied because the merge failed ({ex.Reason}): {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await EmitSafeAsync(
                run.Id,
                "review.merge_failed",
                new
                {
                    taskId = task.Id,
                    actor,
                    reason = "Unexpected",
                    error = ex.Message,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch
                },
                CancellationToken.None);

            return ReviewDecisionResult.Failure(
                ReviewDecisionError.MergeFailed,
                "The review was not applied because the merge failed: " + ex.Message);
        }

        var now = time.GetUtcNow();
        var payload = BuildDecisionPayload(
            context,
            reviewerPayload,
            reviewerApproval,
            ReviewDecisionKind.Approve,
            actor,
            feedback: null,
            merged: true,
            mergeCommitSha: merge.CommitSha,
            defaultBranch: merge.DefaultBranch,
            decidedAt: now);

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Done"},
                        "CompletedAt" = {now},
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<bool>(false, false);
                }

                db.Approvals.Add(new Approval
                {
                    Id = approvalId,
                    RunId = run.Id,
                    Kind = ReviewSchema.DecisionKind,
                    PayloadJson = ReviewJson.Serialize(payload),
                    Status = ApprovalStatus.Approved,
                    CreatedAt = now,
                    DecidedAt = now
                });

                await db.SaveChangesAsync(ct);
                return new TransactionStep<bool>(true, true);
            },
            cancellationToken);

        if (!applied)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Conflict,
                "The task changed while the approval was being applied; the task was not moved to Done.");
        }

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = "Done",
                actor,
                reason = "review.approved",
                detail = $"A human approved run {run.Id} and merged {run.BranchName} into {merge.DefaultBranch}.",
                runId = run.Id,
                decisionApprovalId = approvalId,
                mergeCommitSha = merge.CommitSha,
                mergeKind = merge.Kind.ToString(),
                defaultBranch = merge.DefaultBranch,
                reviewerVerdict = reviewerPayload?.Verdict.ToString()
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            "review.merged",
            new
            {
                taskId = task.Id,
                actor,
                branch = run.BranchName,
                commitSha = run.CommitSha,
                defaultBranch = merge.DefaultBranch,
                mergeCommitSha = merge.CommitSha,
                mergeKind = merge.Kind.ToString(),
                decisionApprovalId = approvalId
            },
            CancellationToken.None);

        // The merge is the truth. A prune failure is recorded and visible, but it does not undo
        // the merge or the task transition; only a successful merge authorizes pruning.
        var prune = await PruneAsync(run, project, CancellationToken.None);
        payload = payload with
        {
            WorktreePruned = prune.WorktreePruned,
            BranchDeleted = prune.BranchDeleted,
            PruneError = prune.Error
        };
        await UpdateDecisionPayloadAsync(approvalId, payload, CancellationToken.None);

        if (prune.Error is not null)
        {
            await EmitSafeAsync(
                run.Id,
                "review.prune_failed",
                new
                {
                    taskId = task.Id,
                    decisionApprovalId = approvalId,
                    worktreePath = run.WorktreePath,
                    branch = run.BranchName,
                    error = prune.Error
                },
                CancellationToken.None);
        }
        else
        {
            await EmitSafeAsync(
                run.Id,
                "review.pruned",
                new
                {
                    taskId = task.Id,
                    decisionApprovalId = approvalId,
                    worktreePath = run.WorktreePath,
                    branch = run.BranchName,
                    branchDeleted = prune.BranchDeleted
                },
                CancellationToken.None);
        }

        var view = await GetAsync(run.Id, cancellationToken);
        return view is null
            ? ReviewDecisionResult.Failure(ReviewDecisionError.Unexpected, "The approval was applied but the run could not be re-read.")
            : ReviewDecisionResult.Success(
                view,
                prune.Error is null
                    ? "The run was approved, merged and pruned."
                    : "The run was approved and merged, but the worktree prune failed: " + prune.Error);
    }

    private async Task<ReviewDecisionResult> RejectAsync(
        ReviewContext context,
        ReviewApprovalPayload? reviewerPayload,
        Approval? reviewerApproval,
        string actor,
        string? feedback,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;

        var humanFeedback = feedback?.Trim() ?? string.Empty;
        var reviewerFeedback = reviewerPayload?.Feedback?.Trim();
        var reviewerSummary = reviewerPayload?.Summary?.Trim();
        var reviewerFallback = !string.IsNullOrWhiteSpace(reviewerFeedback)
            ? reviewerFeedback
            : reviewerSummary;
        var reviewerVerdict = reviewerPayload?.Verdict;

        // A rejection after an approve/error must carry the human's own reason. Falling back to
        // the reviewer's summary would relabel evidence as human feedback and hide why the human
        // overrode the reviewer. A reviewer reject already supplies actionable feedback, so the
        // human may reject with no extra text.
        if (humanFeedback.Length == 0 && reviewerVerdict != ReviewVerdict.Reject)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Validation,
                "A rejection after a reviewer approve or reviewer error needs explicit human feedback.");
        }

        if (humanFeedback.Length == 0 && string.IsNullOrWhiteSpace(reviewerFallback))
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Validation,
                "A rejection needs human feedback or a non-empty reviewer verdict summary.");
        }

        var cappedHumanFeedback = humanFeedback.Length == 0
            ? null
            : Cap(humanFeedback, FeedbackCapBytes);
        var detailFeedback = humanFeedback.Length > 0
            ? humanFeedback
            : reviewerFallback!;
        var feedbackLabel = humanFeedback.Length > 0
            ? "Human feedback: "
            : "Reviewer feedback: ";
        var now = time.GetUtcNow();
        var block = task.Attempts >= task.MaxAttempts;
        var target = block ? WorkItemStatus.Blocked : WorkItemStatus.Ready;
        var availableAt = block
            ? now
            : now + TimeSpan.FromSeconds(options.Value.RetryBackoffSeconds);
        var stopReason = block ? TaskStopReason.MaxAttempts : (TaskStopReason?)null;
        var detail = Cap(
            block
                ? $"Review rejected at attempt {task.Attempts} of {task.MaxAttempts}; the task is blocked and needs a human. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}"
                : $"Review rejected; the task returns to Ready for another attempt. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}",
            StopDetailCapBytes);

        var payload = BuildDecisionPayload(
            context,
            reviewerPayload,
            reviewerApproval,
            ReviewDecisionKind.Reject,
            actor,
            cappedHumanFeedback,
            merged: false,
            mergeCommitSha: null,
            defaultBranch: context.Task.Project.DefaultBranch,
            decidedAt: now);

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {target.ToString()},
                        "AvailableAt" = {availableAt},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {stopReason?.ToString()},
                        "StopDetail" = {detail}
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<bool>(false, false);
                }

                db.Approvals.Add(new Approval
                {
                    Id = approvalId,
                    RunId = run.Id,
                    Kind = ReviewSchema.DecisionKind,
                    PayloadJson = ReviewJson.Serialize(payload),
                    Status = ApprovalStatus.Rejected,
                    CreatedAt = now,
                    DecidedAt = now
                });

                await db.SaveChangesAsync(ct);
                return new TransactionStep<bool>(true, true);
            },
            cancellationToken);

        if (!applied)
        {
            return ReviewDecisionResult.Failure(
                ReviewDecisionError.Conflict,
                "The task changed while the rejection was being applied; the task was not moved.");
        }

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = target.ToString(),
                actor,
                reason = "review.rejected",
                detail,
                feedback = cappedHumanFeedback,
                reviewerFeedback,
                reviewerSummary,
                stopReason = stopReason?.ToString(),
                availableAt = block ? (DateTimeOffset?)null : availableAt,
                runId = run.Id,
                decisionApprovalId = approvalId,
                reviewerVerdict = reviewerPayload?.Verdict.ToString()
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            "review.rejected",
            new
            {
                taskId = task.Id,
                actor,
                target = target.ToString(),
                feedback = cappedHumanFeedback,
                reviewerFeedback,
                reviewerSummary,
                block,
                decisionApprovalId = approvalId,
                worktreePath = run.WorktreePath,
                branch = run.BranchName
            },
            CancellationToken.None);

        // A rejected task keeps its worktree and branch for inspection and for the retry. Wake the
        // supervisor so the retry starts as soon as its backoff allows.
        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogInformation(
            "Review for run {RunId} task {TaskId} was rejected by {Actor}; task is {Status}, worktree kept at {Worktree}.",
            run.Id,
            task.Id,
            actor,
            target,
            run.WorktreePath);

        var view = await GetAsync(run.Id, cancellationToken);
        return view is null
            ? ReviewDecisionResult.Failure(ReviewDecisionError.Unexpected, "The rejection was applied but the run could not be re-read.")
            : ReviewDecisionResult.Success(
                view,
                block
                    ? "The run was rejected and the task is blocked; the worktree was kept."
                    : "The run was rejected; the task returned to Ready with the feedback and the worktree was kept.");
    }

    private static ReviewDecisionPayload BuildDecisionPayload(
        ReviewContext context,
        ReviewApprovalPayload? reviewerPayload,
        Approval? reviewerApproval,
        ReviewDecisionKind decision,
        string actor,
        string? feedback,
        bool merged,
        string? mergeCommitSha,
        string defaultBranch,
        DateTimeOffset decidedAt) =>
        new()
        {
            TaskId = context.Task.Id,
            RunId = context.Run.Id,
            Decision = decision,
            Actor = actor,
            Feedback = feedback,
            ReviewerVerdict = reviewerPayload?.Verdict,
            ReviewerSummary = reviewerPayload?.Summary,
            ReviewerFeedback = reviewerPayload?.Feedback,
            ReviewerFindings = reviewerPayload?.Findings ?? [],
            ReviewerApprovalId = reviewerApproval?.Id,
            CommitSha = context.Run.CommitSha,
            BranchName = context.Run.BranchName,
            WorktreePath = context.Run.WorktreePath,
            DefaultBranch = defaultBranch,
            Merged = merged,
            MergeCommitSha = mergeCommitSha,
            DecidedAt = decidedAt
        };

    private async Task<PruneOutcome> PruneAsync(
        Run run,
        Project project,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.WorktreePath) || string.IsNullOrWhiteSpace(run.BranchName))
        {
            return new PruneOutcome(false, false, "The run has no worktree or branch to prune.");
        }

        var handle = new WorktreeHandle(run.WorktreePath, run.BranchName, project.DefaultBranch);

        try
        {
            await worktrees.RemoveAsync(handle, force: false, cancellationToken);
        }
        catch (WorktreeException ex) when (ex.Reason == WorktreeFailureReason.WorktreeNotFound)
        {
            // Already gone (for example a retry after a crash between remove and the payload
            // update). That is the desired end state, not a failure.
        }
        catch (WorktreeException ex)
        {
            return new PruneOutcome(false, false, $"{ex.Reason}: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PruneOutcome(false, false, ex.Message);
        }

        try
        {
            // The decision already merged and verified the exact commit into the default branch.
            // Use the force delete so a local merge ahead of origin/dev is not refused by -d's
            // upstream check; the branch delete still follows the successful merge.
            var deleted = await worktrees.DeleteBranchAsync(
                project,
                run.BranchName,
                force: true,
                cancellationToken);
            return new PruneOutcome(true, deleted, null);
        }
        catch (WorktreeException ex)
        {
            return new PruneOutcome(true, false, $"{ex.Reason}: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PruneOutcome(true, false, ex.Message);
        }
    }

    private async Task UpdateDecisionPayloadAsync(
        Guid approvalId,
        ReviewDecisionPayload payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var approval = await db.Approvals.SingleOrDefaultAsync(row => row.Id == approvalId, cancellationToken);
            if (approval is null)
            {
                return;
            }

            approval.PayloadJson = ReviewJson.Serialize(payload);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The decision payload for approval {ApprovalId} could not be updated with the prune result.",
                approvalId);
        }
    }

    private async Task<ApprovalSet> LoadApprovalsAsync(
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

    private static ReviewView BuildView(ReviewContext context, ApprovalSet approvals) =>
        new(
            context.Run.Id,
            context.Task.Id,
            context.Task.Title,
            context.Task.Status,
            context.Run.Status,
            context.Task.Project.Name,
            context.Task.Project.DefaultBranch,
            context.Task.Status == WorkItemStatus.Review &&
            context.Run.Status == RunStatus.Succeeded &&
            approvals.Review is not null &&
            approvals.Decision is null,
            approvals.Review is null ? null : ReviewEvidence.FromApproval(approvals.Review),
            approvals.Decision is null ? null : ReviewDecisionEvidence.FromApproval(approvals.Decision));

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

    private async Task EmitSafeAsync(
        Guid runId,
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await events.EmitAsync(runId, type, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The {EventType} event for run {RunId} could not be persisted; the approval row remains the primary evidence.",
                type,
                runId);
        }
    }

    /// <summary>
    /// Runs one guarded step in a user-initiated transaction through the context's execution
    /// strategy, matching the lifecycle. A conditional task update decides whether to commit.
    /// </summary>
    private async Task<T> ExecuteInTransactionAsync<T>(
        Func<AtriumDbContext, CancellationToken, Task<TransactionStep<T>>> step,
        CancellationToken cancellationToken)
    {
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                var result = await step(db, ct);

                if (result.Commit)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                return result.Value;
            },
            cancellationToken);
    }

    internal static string Cap(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
        {
            return value;
        }

        var marker = $"\n…[truncated: {bytes.Length} bytes]";
        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(marker));
        var length = Math.Min(budget, bytes.Length);
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return Encoding.UTF8.GetString(bytes, 0, length) + marker;
    }

    private sealed record ReviewContext(Run Run)
    {
        public TaskItem Task => Run.Task;

        public Project Project => Run.Task.Project;
    }

    private sealed record ApprovalSet(Approval? Review, Approval? Decision);

    private sealed record PruneOutcome(bool WorktreePruned, bool BranchDeleted, string? Error);

    private sealed record TransactionStep<T>(bool Commit, T Value);
}
