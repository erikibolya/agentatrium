using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>Typed failure modes of a review decision.</summary>
public enum ReviewDecisionFailure
{
    None,
    RunNotFound,
    ReviewPending,
    InvalidState,
    Conflict,
    MergeFailed,
    PreflightFailed,
    Validation,

    /// <summary>
    /// The decision would requeue work into an autonomy session that is already terminal. The
    /// stopped session must not create a new run, so the task stays in Review for a human.
    /// </summary>
    SessionEnded,
    Unexpected
}

/// <summary>
/// The result of applying one review decision. <see cref="Applied"/> is true only when a task
/// transition, merge or prune actually ran; an idempotent repeat is a successful no-op.
/// </summary>
public sealed record ReviewDecisionOutcome(
    ReviewDecisionFailure Failure,
    string? Message,
    bool Applied = false)
{
    public bool Succeeded => Failure == ReviewDecisionFailure.None;

    public static ReviewDecisionOutcome Success(string? message = null, bool applied = false) =>
        new(ReviewDecisionFailure.None, message, applied);

    public static ReviewDecisionOutcome Failed(
        ReviewDecisionFailure failure,
        string message,
        bool applied = false) =>
        new(failure, message, applied);
}

/// <summary>
/// Owns the durable review decisions shared by the human review page and the autonomous review
/// policy. Reviewer-approved runs may wait for a human or merge automatically; reviewer rejects
/// and reviewer output errors are returned to the queue (or blocked at the attempt budget). A
/// reviewer configuration or run-evidence failure blocks immediately for a human because a builder
/// retry cannot repair it.
/// </summary>
public interface IReviewDecisionCoordinator
{
    /// <summary>
    /// Applies a human approve or reject. Only a reviewer-approved, latest, succeeded run in
    /// <see cref="WorkItemStatus.Review"/> can be decided. A repeat of the same decision is
    /// idempotent; a different decision is a conflict.
    /// </summary>
    Task<ReviewDecisionOutcome> DecideAsync(
        Guid runId,
        ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the project's review policy after a reviewer pass. Human mode leaves an approved
    /// run in Review; autonomous mode merges it. A rejected or errored review returns the task to
    /// the queue automatically in both modes.
    /// </summary>
    Task<ReviewDecisionOutcome> ApplyGateResultAsync(
        Guid runId,
        Guid taskId,
        ReviewGateResult review,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ReviewDecisionCoordinator(
    IDbContextFactory<AtriumDbContext> factory,
    IWorktreeService worktrees,
    ICommandRunner commands,
    IRunEventSink events,
    IOptions<SupervisorOptions> options,
    SupervisorSignal signal,
    SupervisorEvents supervisorEvents,
    TimeProvider time,
    ILogger<ReviewDecisionCoordinator> logger,
    IGoalStatusReconciler? goalStatus = null,
    ProjectCheckoutMutationGate? checkoutGate = null,
    IKnowledgeAutoCurator? knowledgeAutoCurator = null,
    ITaskSupersessionReconciler? supersededTasks = null) : IReviewDecisionCoordinator
{
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    private readonly ITaskSupersessionReconciler _supersededTasks =
        supersededTasks ?? new TaskSupersessionReconciler(
            factory,
            worktrees,
            events,
            time,
            NullLogger<TaskSupersessionReconciler>.Instance,
            goalStatus ?? new GoalStatusReconciler(
                factory,
                time,
                NullLogger<GoalStatusReconciler>.Instance));

    private const int FeedbackCapBytes = 4 * 1024;
    private const int StopDetailCapBytes = 4 * 1024;
    private const int ErrorCapBytes = 2000;
    private const int IntegrationDetailCapBytes = 2 * 1024;
    private const string UnexpectedMergeFailureErrorCode = "UnexpectedMergeFailure";

    private static readonly JsonSerializerOptions AutoRepairJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ProjectCheckoutMutationGate _checkoutGate =
        checkoutGate ?? ProjectCheckoutMutationGate.Shared;

    public const string TransitionedEventType = "task.transitioned";

    /// <summary>Event emitted when a stalled reviewer loop creates an Orchestrator remediation goal.</summary>
    public const string SplitEventType = "task.split";

    /// <summary>Event emitted when a stalled reviewer loop cannot split and blocks the task.</summary>
    public const string FeedbackStalledEventType = "review.feedback_stalled";

    private const string SplitGoalMarkerHeading = "## Automatic reviewer-feedback split";

    /// <summary>The event emitted when an approved run is returned for bounded remediation.</summary>
    public const string RemediationRequestedEventType = "review.remediation_requested";

    /// <summary>The durable error code carried by a remediation decision.</summary>
    public const string IntegrationRemediationCode = "IntegrationRemediation";

    public async Task<ReviewDecisionOutcome> DecideAsync(
        Guid runId,
        ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default)
    {
        var outcome = await DecideCoreAsync(runId, decision, actor, feedback, cancellationToken);

        // A decision can complete, reopen or block the reviewed child; the goal above it must
        // reflect that immediately, not only on the next supervisor tick.
        if (outcome.Applied)
        {
            await ReconcileRunGoalSafeAsync(runId);
        }

        return outcome;
    }

    private async Task<ReviewDecisionOutcome> DecideCoreAsync(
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.RunNotFound,
                $"No run exists with id {runId}.");
        }

        var approvals = await LoadApprovalsAsync(db, runId, cancellationToken);
        if (approvals.Decision is { } existingDecision)
        {
            return await RepeatDecisionAsync(context, approvals, existingDecision, decision, cancellationToken);
        }

        // A design task never merges. Its approved variant creates a separate implementation
        // task; the design branch itself is retained for that handoff. An audit task is a
        // read-only report and must never be approved or merged as code.
        if (context.Task.Kind is TaskKind.DesignStudy or TaskKind.Audit)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                context.Task.Kind == TaskKind.DesignStudy
                    ? $"Task '{context.Task.Title}' is a design study; a design task never merges. Approve the design instead."
                    : $"Task '{context.Task.Title}' is a read-only audit; an audit never merges or receives a review decision.");
        }

        if (context.Task.Status != WorkItemStatus.Review)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                $"Task '{context.Task.Title}' is {context.Task.Status}, not Review; the decision was not applied.");
        }

        var latestRunId = await LatestRunIdAsync(db, context.Task.Id, cancellationToken);
        if (latestRunId != context.Run.Id)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"A newer run ({latestRunId}) exists for task '{context.Task.Title}'; only the latest run can be decided.");
        }

        if (context.Run.Status != RunStatus.Succeeded)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                $"Run {context.Run.Id} is {context.Run.Status}, not Succeeded; only a succeeded run can be reviewed.");
        }

        if (approvals.Review is null)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.ReviewPending,
                $"The reviewer verdict for run {context.Run.Id} is not recorded yet; wait for review.completed before deciding.");
        }

        var reviewerPayload = ReviewJson.Deserialize<ReviewApprovalPayload>(approvals.Review.PayloadJson);
        if (reviewerPayload is null)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The reviewer approval payload could not be read; no decision was applied.");
        }

        if (reviewerPayload.Verdict != ReviewVerdict.Approve)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                reviewerPayload.Verdict == ReviewVerdict.Reject
                    ? "The reviewer rejected this run; it returns to the queue automatically and does not need a human decision."
                    : "The reviewer failed on this run; it returns to the queue automatically and does not need a human decision.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.CommitSha) ||
            string.IsNullOrWhiteSpace(context.Run.BranchName) ||
            string.IsNullOrWhiteSpace(context.Run.WorktreePath))
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Validation,
                "The run has no commit, branch or worktree; it cannot be merged or retried from review.");
        }

        if (decision is not (ReviewDecisionKind.Approve or ReviewDecisionKind.Reject or ReviewDecisionKind.RequestChanges))
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Validation,
                $"Unknown review decision '{decision}'.");
        }

        return decision == ReviewDecisionKind.Approve
            ? await ApproveCoreAsync(context, reviewerPayload, approvals.Review, actor, automatic: false, cancellationToken)
            : await RejectCoreAsync(
                context,
                reviewerPayload,
                approvals.Review,
                actor,
                feedback,
                decision,
                automatic: false,
                cancellationToken);
    }

    public async Task<ReviewDecisionOutcome> ApplyGateResultAsync(
        Guid runId,
        Guid taskId,
        ReviewGateResult review,
        CancellationToken cancellationToken = default)
    {
        var outcome = await ApplyGateResultCoreAsync(runId, taskId, review, cancellationToken);
        if (outcome.Applied)
        {
            await ReconcileGoalSafeAsync(taskId);
        }

        return outcome;
    }

    private async Task<ReviewDecisionOutcome> ApplyGateResultCoreAsync(
        Guid runId,
        Guid taskId,
        ReviewGateResult review,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);

        if (review.Outcome == ReviewGateOutcome.Skipped)
        {
            return ReviewDecisionOutcome.Success();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var context = await LoadContextAsync(db, runId, cancellationToken);
        if (context is null || context.Task.Id != taskId)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.RunNotFound,
                $"Run {runId} for task {taskId} no longer exists; the review policy was not applied.");
        }

        if (context.Task.Status != WorkItemStatus.Review)
        {
            return ReviewDecisionOutcome.Success("The task already left Review; the review policy was not applied again.");
        }

        // The autonomous policy must never merge a design branch or a read-only audit, even if a
        // legacy run reached Review. The design review is a human decision in the studio; an audit
        // is a report with no code change.
        if (context.Task.Kind is TaskKind.DesignStudy or TaskKind.Audit)
        {
            return ReviewDecisionOutcome.Success(
                context.Task.Kind == TaskKind.DesignStudy
                    ? "A design task never merges; the review policy was not applied."
                    : "A read-only audit never merges; the review policy was not applied.");
        }

        var latestRunId = await LatestRunIdAsync(db, context.Task.Id, cancellationToken);
        if (latestRunId != runId)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"A newer run ({latestRunId}) exists for task '{context.Task.Title}'; the review policy was not applied to a stale run.");
        }

        var approvals = await LoadApprovalsAsync(db, runId, cancellationToken);
        if (approvals.Decision is not null)
        {
            return ReviewDecisionOutcome.Success("A review decision is already persisted for this run.");
        }

        if (review.Outcome == ReviewGateOutcome.Error &&
            ReviewErrorCodes.IsConfiguration(review.ErrorCode))
        {
            return await ApplyReviewerConfigurationFailureAsync(context, review, cancellationToken);
        }

        if (review.Outcome == ReviewGateOutcome.Error &&
            ReviewErrorCodes.IsInfrastructure(review.ErrorCode))
        {
            return await ApplyReviewInfrastructureFailureAsync(context, review, cancellationToken);
        }

        if (approvals.Review is null)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.ReviewPending,
                "The reviewer verdict is not persisted; the review policy was not applied.");
        }

        var reviewerPayload = ReviewJson.Deserialize<ReviewApprovalPayload>(approvals.Review.PayloadJson);
        if (reviewerPayload is null)
        {
            // The approval row is durable evidence, but its payload is not readable. Retrying the
            // same row can never produce a verdict, so this is a terminal review failure rather
            // than a Conflict: block the task for a human and let the review lane move on to the
            // next candidate. A transient malformed *verdict* is a readable Error payload and
            // still follows the normal automatic retry below.
            return await ApplyUnreadableReviewPayloadAsync(
                context,
                approvals.Review,
                review,
                cancellationToken);
        }

        if (reviewerPayload.Verdict == ReviewVerdict.Approve)
        {
            if (context.Project.ReviewMode != ReviewMode.Autonomous)
            {
                return ReviewDecisionOutcome.Success("The reviewer approved the run; it is waiting for a human decision.");
            }

            return await ApproveCoreAsync(
                context,
                reviewerPayload,
                approvals.Review,
                ReviewActors.Supervisor,
                automatic: true,
                cancellationToken);
        }

        return await RejectCoreAsync(
            context,
            reviewerPayload,
            approvals.Review,
            ReviewActors.Supervisor,
            feedback: null,
            ReviewDecisionKind.Reject,
            automatic: true,
            cancellationToken);
    }

    /// <summary>
    /// Handles a reviewer pass that could not start because the reviewer configuration or the run
    /// evidence is invalid. The completed run is kept and the task is blocked in a typed
    /// configuration attention state; it is never returned to the builder queue and no additional
    /// normal agent attempt is spent. The reviewer error code stays in the stop detail.
    /// </summary>
    private async Task<ReviewDecisionOutcome> ApplyReviewerConfigurationFailureAsync(
        ReviewContext context,
        ReviewGateResult review,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var code = review.ErrorCode ?? "ReviewerConfigurationFailed";
        var message = string.IsNullOrWhiteSpace(review.Error)
            ? "The reviewer could not run because its configuration or the run evidence is invalid."
            : review.Error.Trim();
        var detail = Cap(
            "The reviewer could not run because its configuration or the run evidence is invalid; " +
            "the task is blocked until a human fixes it. No builder retry was queued and no normal " +
            $"agent attempt was spent. {code}: {message}",
            StopDetailCapBytes);

        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {TaskStopReason.ReviewerConfigFailed.ToString()},
                        "StopDetail" = {detail}
                    WHERE "Id" = {context.Task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {context.Run.Attempt}
                      AND ("DecisionClaimToken" IS NULL OR "DecisionClaimUntil" <= {now})
                    """,
                    ct);

                return new TransactionStep<bool>(taskRows == 1, taskRows == 1);
            },
            cancellationToken);

        if (!applied)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the reviewer configuration failure was being blocked.");
        }

        await EmitSafeAsync(
            context.Run.Id,
            TransitionedEventType,
            new
            {
                taskId = context.Task.Id,
                from = "Review",
                to = "Blocked",
                actor = ReviewActors.Supervisor,
                reason = "review.reviewer_config_failed",
                automatic = true,
                detail,
                stopReason = TaskStopReason.ReviewerConfigFailed.ToString(),
                errorCode = code,
                error = Cap(message, ErrorCapBytes),
                runId = context.Run.Id
            },
            CancellationToken.None);

        await EmitSafeAsync(
            context.Run.Id,
            "review.configuration_failed",
            new
            {
                taskId = context.Task.Id,
                blocked = true,
                errorCode = code,
                error = Cap(message, ErrorCapBytes)
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogError(
            "Reviewer configuration for run {RunId} task {TaskId} is invalid; the task is blocked: {Code}: {Error}",
            context.Run.Id,
            context.Task.Id,
            code,
            message);

        return ReviewDecisionOutcome.Success(detail, applied: true);
    }

    /// <summary>
    /// Handles a <c>review</c> approval row whose persisted payload cannot be deserialized. The
    /// reviewer evidence is corrupt, not transient: no reviewer retry can read the same row, so the
    /// task is blocked in the reviewer configuration/evidence attention state with the typed code in
    /// the stop detail. The run, worktree and approval row are kept for a human to repair or
    /// replace; no builder attempt is spent and no decision row is invented.
    /// </summary>
    private async Task<ReviewDecisionOutcome> ApplyUnreadableReviewPayloadAsync(
        ReviewContext context,
        Approval reviewApproval,
        ReviewGateResult review,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var code = ReviewErrorCodes.MalformedApprovalPayload;
        var message = string.IsNullOrWhiteSpace(review.Error)
            ? $"The stored review approval {reviewApproval.Id} could not be parsed."
            : review.Error.Trim();
        var detail = Cap(
            "The stored reviewer approval could not be read, so the review policy cannot decide " +
            "this run. The task is blocked until a human repairs or replaces the review evidence; " +
            "no builder retry was queued and no normal agent attempt was spent. " +
            $"{code}: {message}",
            StopDetailCapBytes);

        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {TaskStopReason.ReviewerConfigFailed.ToString()},
                        "StopDetail" = {detail}
                    WHERE "Id" = {context.Task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {context.Run.Attempt}
                      AND ("DecisionClaimToken" IS NULL OR "DecisionClaimUntil" <= {now})
                    """,
                    ct);

                return new TransactionStep<bool>(taskRows == 1, taskRows == 1);
            },
            cancellationToken);

        if (!applied)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the unreadable review approval was being blocked.");
        }

        await EmitSafeAsync(
            context.Run.Id,
            TransitionedEventType,
            new
            {
                taskId = context.Task.Id,
                from = "Review",
                to = "Blocked",
                actor = ReviewActors.Supervisor,
                reason = "review.payload_unreadable",
                automatic = true,
                detail,
                stopReason = TaskStopReason.ReviewerConfigFailed.ToString(),
                errorCode = code,
                error = Cap(message, ErrorCapBytes),
                approvalId = reviewApproval.Id,
                runId = context.Run.Id
            },
            CancellationToken.None);

        await EmitSafeAsync(
            context.Run.Id,
            "review.payload_unreadable",
            new
            {
                taskId = context.Task.Id,
                blocked = true,
                approvalId = reviewApproval.Id,
                errorCode = code,
                error = Cap(message, ErrorCapBytes)
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogError(
            "The stored review approval {ApprovalId} for run {RunId} task {TaskId} is unreadable; the task is blocked: {Code}: {Error}",
            reviewApproval.Id,
            context.Run.Id,
            context.Task.Id,
            code,
            message);

        return ReviewDecisionOutcome.Success(detail, applied: true);
    }

    /// <summary>
    /// Handles a reviewer session that could not run because the worker/OpenCode lane timed out or
    /// was unavailable. The completed run is never returned to the queue: the task stays in Review
    /// with a backoff and the reviewer is retried on the separate infrastructure budget. Only after
    /// <c>Supervisor:MaxInfrastructureFailures</c> is the task blocked, with a clear reason.
    /// </summary>
    private async Task<ReviewDecisionOutcome> ApplyReviewInfrastructureFailureAsync(
        ReviewContext context,
        ReviewGateResult review,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var failures = context.Task.InfrastructureAttempts + 1;
        var maximum = Math.Max(1, options.Value.MaxInfrastructureFailures);
        var reason = review.ErrorCode ?? ReviewErrorCodes.InfrastructureFailed;
        var message = string.IsNullOrWhiteSpace(review.Error)
            ? "The reviewer did not run."
            : review.Error.Trim();

        if (failures >= maximum)
        {
            var detail = Cap(
                $"The task is blocked after {failures} of {maximum} reviewer infrastructure failures; the completed run was kept but the reviewer could not run. {reason}: {message}",
                StopDetailCapBytes);

            var applied = await ExecuteInTransactionAsync(
                async (db, ct) =>
                {
                    var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE "TaskItems"
                        SET "Status" = {"Blocked"},
                            "AvailableAt" = {now},
                            "LeaseOwner" = NULL,
                            "LeaseUntil" = NULL,
                            "StartedAt" = NULL,
                            "CompletedAt" = NULL,
                            "StopReason" = {TaskStopReason.InfrastructureFailed.ToString()},
                            "StopDetail" = {detail},
                            "InfrastructureAttempts" = {failures}
                        WHERE "Id" = {context.Task.Id}
                          AND "Status" = {"Review"}
                          AND "Attempts" = {context.Run.Attempt}
                          AND ("DecisionClaimToken" IS NULL OR "DecisionClaimUntil" <= {now})
                        """,
                        ct);

                    return new TransactionStep<bool>(taskRows == 1, taskRows == 1);
                },
                cancellationToken);

            if (!applied)
            {
                return ReviewDecisionOutcome.Failed(
                    ReviewDecisionFailure.Conflict,
                    "The task changed while the reviewer infrastructure failure was being blocked.");
            }

            await EmitSafeAsync(
                context.Run.Id,
                TransitionedEventType,
                new
                {
                    taskId = context.Task.Id,
                    from = "Review",
                    to = "Blocked",
                    actor = ReviewActors.Supervisor,
                    reason = "review.infrastructure_failed",
                    automatic = true,
                    detail,
                    stopReason = TaskStopReason.InfrastructureFailed.ToString(),
                    infrastructureFailures = failures,
                    maxInfrastructureFailures = maximum,
                    infrastructure = true,
                    errorCode = reason,
                    error = Cap(message, ErrorCapBytes),
                    runId = context.Run.Id
                },
                CancellationToken.None);

            await EmitSafeAsync(
                context.Run.Id,
                "review.infrastructure_failure",
                new
                {
                    taskId = context.Task.Id,
                    blocked = true,
                    infrastructureFailures = failures,
                    maxInfrastructureFailures = maximum,
                    errorCode = reason,
                    error = Cap(message, ErrorCapBytes)
                },
                CancellationToken.None);

            signal.Signal();
            supervisorEvents.NotifyChanged();

            logger.LogError(
                "Reviewer infrastructure failed {Failures} of {MaxFailures} times for run {RunId}; the task is blocked: {Error}",
                failures,
                maximum,
                context.Run.Id,
                message);

            return ReviewDecisionOutcome.Success(detail, applied: true);
        }

        var availableAt = now + TimeSpan.FromSeconds(options.Value.RetryBackoffSeconds);
        var retryDetail = Cap(
            $"The reviewer hit infrastructure failure {failures} of {maximum} ({reason}); the completed run stays in Review and the reviewer will retry after {availableAt:O}. {message}",
            StopDetailCapBytes);

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "TaskItems"
                SET "InfrastructureAttempts" = {failures},
                    "AvailableAt" = {availableAt}
                WHERE "Id" = {context.Task.Id}
                  AND "Status" = {"Review"}
                  AND "Attempts" = {context.Run.Attempt}
                  AND ("DecisionClaimToken" IS NULL OR "DecisionClaimUntil" <= {now})
                """,
                cancellationToken);

            if (rows != 1)
            {
                return ReviewDecisionOutcome.Failed(
                    ReviewDecisionFailure.Conflict,
                    "The task changed while the reviewer infrastructure failure was being recorded.");
            }
        }

        await EmitSafeAsync(
            context.Run.Id,
            "review.infrastructure_failure",
            new
            {
                taskId = context.Task.Id,
                blocked = false,
                infrastructureFailures = failures,
                maxInfrastructureFailures = maximum,
                errorCode = reason,
                error = Cap(message, ErrorCapBytes),
                availableAt
            },
            CancellationToken.None);

        logger.LogWarning(
            "Reviewer infrastructure failed {Failures} of {MaxFailures} times for run {RunId}; the completed run stays in Review and the reviewer retries after {AvailableAt}: {Error}",
            failures,
            maximum,
            context.Run.Id,
            availableAt,
            message);

        return ReviewDecisionOutcome.Success(retryDetail, applied: true);
    }

    /// <summary>
    /// Claims the task before any merge, then applies the approval under that claim. A reject,
    /// request-changes or another approve sees an active claim and returns Conflict instead of
    /// changing the task, so a merge can never land without its decision row.
    /// </summary>
    private async Task<ReviewDecisionOutcome> ApproveCoreAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        bool automatic,
        CancellationToken cancellationToken)
    {
        var task = context.Task;

        if (task.Status != WorkItemStatus.Review)
        {
            return ReviewDecisionOutcome.Success(
                $"Task '{task.Title}' is {task.Status}, not Review; the approval was not applied.");
        }

        // Only the process that owns the durable supervisor lease may merge the shared checkout.
        // A passive instance still serves the web UI, so a human request can reach it; refusing
        // here is safer than racing the active supervisor's merge.
        if (!_checkoutGate.CanMutate)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                $"This app instance is not the active supervisor; run {context.Run.Id} was not approved or merged. Retry on the active instance.");
        }

        if (context.Run.Status != RunStatus.Succeeded)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.InvalidState,
                $"Run {context.Run.Id} is {context.Run.Status}, not Succeeded; only a succeeded run can be approved.");
        }

        var claimToken = Guid.CreateVersion7();
        if (!await TryClaimDecisionAsync(context, claimToken, cancellationToken))
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"Another review decision is being applied to task '{task.Title}'; the approval was not applied. Retry when it finishes.");
        }

        try
        {
            var outcome = await ApproveClaimedAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                automatic,
                claimToken,
                cancellationToken);

            if (!outcome.Applied)
            {
                await ReleaseDecisionClaimAsync(task.Id, claimToken, CancellationToken.None);
            }

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Never clear an ambiguous claim mid-merge; it expires and becomes reclaimable.
            throw;
        }
        catch
        {
            await ReleaseDecisionClaimAsync(task.Id, claimToken, CancellationToken.None);
            throw;
        }
    }

    private async Task<ReviewDecisionOutcome> ApproveClaimedAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        bool automatic,
        Guid decisionClaimToken,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;
        var project = context.Project;

        // An automatic retry must not replay the same merge against the same stale default
        // branch. The signature names the exact default-branch head and reviewed commit; a
        // repaired default branch produces a new key and is allowed to try again. Checkout
        // preflight failures are deliberately excluded: cleaning a dirty checkout or checking
        // out the default branch repairs the target without moving its head, so counting those
        // events would permanently refuse the recovered checkout.
        //
        // A verified integration recorded by an earlier, crashed decision has already changed the
        // merge subject. Only failures after that record count, so the recorded integration tip is
        // tried once; a failure of that retry is recorded after the integration and still trips the
        // guard on the next pass.
        var recordedIntegration = await LoadRecordedIntegrationAsync(run, cancellationToken);
        var headRead = await ReadDefaultBranchHeadAsync(project, run, cancellationToken);
        if (headRead.Failure is not null)
        {
            // A worker-backed checkout is not local, so an unreadable head means the guard cannot
            // prove this is not the same stale merge. Fail closed instead of merging without the
            // cap. This is recorded as a checkout-readiness (preflight) failure, which is
            // deliberately not counted as a merge attempt: a worker outage must not permanently
            // refuse the retry after the checkout is repaired.
            if (automatic)
            {
                return await BlockAfterAutoMergeFailureAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    headRead.Failure,
                    recovery: null,
                    cancellationToken: cancellationToken,
                    decisionClaimToken: decisionClaimToken,
                    errorCode: "DefaultBranchHeadUnavailable",
                    stopReason: TaskStopReason.ReviewCheckoutNotReady,
                    reasonCode: "ReviewCheckoutNotReady");
            }

            await EmitSafeAsync(
                run.Id,
                "review.preflight_failed",
                new
                {
                    taskId = task.Id,
                    actor,
                    automatic,
                    reason = "DefaultBranchHeadUnavailable",
                    error = headRead.Failure,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch,
                    defaultBranchHead = (string?)null,
                    attemptKey = (string?)null
                },
                CancellationToken.None);

            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.PreflightFailed,
                "The default branch head could not be read from the checkout that owns the project: " +
                headRead.Failure +
                " The worktree and branch were kept; repair the worker checkout and approve again.");
        }

        var defaultHead = headRead.Head;
        var attemptKey = BuildMergeAttemptKey(project, run, defaultHead);
        var maxRepeatedFailures = options.Value.MaxRepeatedMergeFailures;
        if (automatic && defaultHead is not null && maxRepeatedFailures > 0)
        {
            var priorFailures = await CountMergeAttemptFailuresAsync(
                task.Id,
                attemptKey,
                recordedIntegration?.RecordedAt,
                cancellationToken);
            if (priorFailures >= maxRepeatedFailures)
            {
                var repeatDetail = Cap(
                    $"Automatic review already failed {priorFailures} time(s) for run {run.Id} at default branch " +
                    $"'{project.DefaultBranch}' head {ShortSha(defaultHead)}. The same stale base is not retried; " +
                    "repair the default branch (sync it with its remote, or resolve the open auto-sync branch), " +
                    "then retry the task. The branch and worktree were kept.",
                    StopDetailCapBytes);

                return await BlockAfterAutoMergeFailureAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    repeatDetail,
                    recovery: null,
                    cancellationToken: cancellationToken,
                    decisionClaimToken: decisionClaimToken,
                    errorCode: "RepeatedMergeFailure",
                    stopReason: TaskStopReason.ReviewMergeFailed,
                    reasonCode: "RepeatedMergeFailure",
                    attemptKey: attemptKey,
                    defaultHead: defaultHead);
            }
        }

        MergeResolution resolution;
        try
        {
            // A crash or CAS loss after an automatic integration leaves the run branch on the
            // verified integration commit. The recorded integration tip is passed separately; the
            // worktree service proves it still contains the reviewed commit before merging it, and
            // rejects any other moved tip. When the branch is back on the reviewed commit the
            // normal exact-tip path is used.
            resolution = new MergeResolution(
                await MergeOnceAsync(
                    project,
                    run,
                    run.CommitSha!,
                    cancellationToken,
                    recordedIntegration?.CommitSha),
                IntegrationAttempts: 0,
                IntegrationRecovered: false,
                IntegrationCommitSha: null,
                IntegrationDetail: null);
        }
        catch (WorktreeException ex) when (ex.Reason == WorktreeFailureReason.MergeConflict)
        {
            await EmitSafeAsync(
                run.Id,
                "review.merge_failed",
                new
                {
                    taskId = task.Id,
                    actor,
                    automatic,
                    reason = ex.Reason.ToString(),
                    error = ex.Message,
                    gitStderr = ex.GitStderr,
                    gitStdout = ex.GitStdout,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch,
                    attemptKey
                },
                CancellationToken.None);

            var recovery = await TryRecoverConflictAsync(
                context,
                ex.Message,
                actor,
                automatic,
                attemptKey,
                cancellationToken);
            if (recovery.Recovered)
            {
                resolution = new MergeResolution(
                    recovery.Merge!,
                    recovery.Attempts,
                    IntegrationRecovered: true,
                    IntegrationCommitSha: recovery.IntegrationCommitSha,
                    IntegrationDetail: recovery.Detail);
            }
            else
            {
                var recoveryDetail = recovery.Detail ?? "the automatic integration did not produce a verifiable branch";
                if (automatic)
                {
                    return await BlockAfterAutoMergeFailureAsync(
                        context,
                        reviewerPayload,
                        reviewerApproval,
                        recoveryDetail,
                        recovery,
                        cancellationToken: cancellationToken,
                        decisionClaimToken: decisionClaimToken,
                        attemptKey: attemptKey,
                        defaultHead: defaultHead);
                }

                return ReviewDecisionOutcome.Failed(
                    ReviewDecisionFailure.MergeFailed,
                    $"The review was not applied because the merge conflicted ({ex.Reason}): {ex.Message} " +
                    $"Automatic integration was tried {recovery.Attempts} time(s) and did not resolve it: {recoveryDetail}");
            }
        }
        catch (WorktreeException ex) when (IsCheckoutPreflightFailure(ex.Reason))
        {
            var preflightReason = ex.Reason.ToString();

            if (automatic)
            {
                // BlockAfterAutoMergeFailureAsync records the single decision event and the typed
                // task stop. Emitting the preflight event here as well would double-count the
                // attempt and make the repeated-failure guard trip one decision too early.
                return await BlockAfterAutoMergeFailureAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    ex.Message,
                    recovery: null,
                    cancellationToken: cancellationToken,
                    decisionClaimToken: decisionClaimToken,
                    errorCode: preflightReason,
                    stopReason: TaskStopReason.ReviewCheckoutNotReady,
                    reasonCode: "ReviewCheckoutNotReady",
                    attemptKey: attemptKey,
                    defaultHead: defaultHead);
            }

            await EmitSafeAsync(
                run.Id,
                "review.preflight_failed",
                new
                {
                    taskId = task.Id,
                    actor,
                    automatic,
                    reason = preflightReason,
                    error = ex.Message,
                    gitStderr = ex.GitStderr,
                    gitStdout = ex.GitStdout,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch,
                    defaultBranchHead = defaultHead,
                    attemptKey
                },
                CancellationToken.None);

            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.PreflightFailed,
                $"The project checkout is not ready to merge ({preflightReason}): {ex.Message} " +
                "The worktree and branch were kept; repair the checkout and approve again.");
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
                    automatic,
                    reason = ex.Reason.ToString(),
                    error = ex.Message,
                    gitStderr = ex.GitStderr,
                    gitStdout = ex.GitStdout,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch,
                    attemptKey
                },
                CancellationToken.None);

            if (automatic)
            {
                // Only a merge/verify exhaustion is repairable by the builder. A protected branch,
                // missing/stale branch or another non-conflict git refusal needs a human, so it
                // carries its typed reason instead of the generic AutoMergeFailed code.
                return await BlockAfterAutoMergeFailureAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    ex.Message,
                    recovery: null,
                    cancellationToken: cancellationToken,
                    decisionClaimToken: decisionClaimToken,
                    errorCode: ex.Reason.ToString(),
                    attemptKey: attemptKey,
                    defaultHead: defaultHead);
            }

            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.MergeFailed,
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
                    automatic,
                    reason = "Unexpected",
                    error = ex.Message,
                    branch = run.BranchName,
                    commitSha = run.CommitSha,
                    defaultBranch = project.DefaultBranch,
                    attemptKey
                },
                CancellationToken.None);

            if (automatic)
            {
                return await BlockAfterAutoMergeFailureAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    ex.Message,
                    recovery: null,
                    cancellationToken: cancellationToken,
                    decisionClaimToken: decisionClaimToken,
                    errorCode: UnexpectedMergeFailureErrorCode,
                    attemptKey: attemptKey,
                    defaultHead: defaultHead);
            }

            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.MergeFailed,
                "The review was not applied because the merge failed: " + ex.Message);
        }

        var merge = resolution.Merge;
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
            decidedAt: now) with
        {
            IntegrationAttempts = resolution.IntegrationAttempts,
            IntegrationRecovered = resolution.IntegrationRecovered,
            IntegrationCommitSha = resolution.IntegrationCommitSha,
            IntegrationDetail = Cap(resolution.IntegrationDetail, IntegrationDetailCapBytes)
        };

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
                      AND "Attempts" = {run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {run.Id}
                            AND "Runs"."TaskId" = {task.Id}
                            AND "Runs"."Attempt" = {run.Attempt})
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the approval was being applied; the task was not moved to Done.");
        }

        var reason = automatic ? "review.auto_approved" : "review.approved";
        var detail = automatic
            ? $"The supervisor approved and merged run {run.Id} into {merge.DefaultBranch}."
            : $"A human approved run {run.Id} and merged {run.BranchName} into {merge.DefaultBranch}.";

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = "Done",
                actor,
                reason,
                automatic,
                detail,
                runId = run.Id,
                decisionApprovalId = approvalId,
                mergeCommitSha = merge.CommitSha,
                mergeKind = merge.Kind.ToString(),
                defaultBranch = merge.DefaultBranch,
                reviewerVerdict = reviewerPayload.Verdict.ToString()
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            "review.merged",
            new
            {
                taskId = task.Id,
                actor,
                automatic,
                branch = run.BranchName,
                commitSha = run.CommitSha,
                defaultBranch = merge.DefaultBranch,
                mergeCommitSha = merge.CommitSha,
                mergeKind = merge.Kind.ToString(),
                decisionApprovalId = approvalId
            },
            CancellationToken.None);

        // The reviewed work is on the default branch now. A blocked duplicate or superseded task
        // whose branch/commit is already an ancestor of that branch must not wait for a human, so
        // reconcile it immediately after the successful merge. Unmerged work is never closed.
        await ReconcileSupersededTasksQuietlyAsync(project, run, merge);

        // The decision row is already committed, but the shared checkout is not done mutating
        // until the worktree and branch are pruned. Keep the durable decision claim through the
        // prune so the deploy drain counts this whole window as live work; a restart between the
        // decision row and the prune would otherwise leave the checkout mid-cleanup. A crash here
        // leaves the claim to expire, exactly like an interrupted merge.
        PruneOutcome prune;
        try
        {
            prune = await PruneAsync(run, project, CancellationToken.None);
        }
        finally
        {
            await ReleaseDecisionClaimAsync(task.Id, decisionClaimToken, CancellationToken.None);
        }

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

        var message = automatic
            ? prune.Error is null
                ? "The reviewer-approved run was merged and pruned automatically."
                : "The reviewer-approved run was merged automatically, but the worktree prune failed: " + prune.Error
            : prune.Error is null
                ? "The run was approved, merged and pruned."
                : "The run was approved and merged, but the worktree prune failed: " + prune.Error;

        await CurateCompletedTaskQuietlyAsync(task, project, run);

        return ReviewDecisionOutcome.Success(message, applied: true);
    }

    /// <summary>
    /// Closes blocked tasks whose branch or commit became an ancestor of the default branch by
    /// this merge. The merge, decision and prune are already durable; a reconciliation failure is
    /// logged and never rolls back the reviewed decision.
    /// </summary>
    private async Task ReconcileSupersededTasksQuietlyAsync(
        Project project,
        Run run,
        WorktreeMergeResult merge)
    {
        try
        {
            var changes = await _supersededTasks.ReconcileAfterMergeAsync(
                project.Id,
                run.Id,
                merge.CommitSha,
                merge.DefaultBranch,
                CancellationToken.None);

            if (changes.Count > 0)
            {
                logger.LogInformation(
                    "Superseded-task reconciliation closed {TaskCount} blocked task(s) after merging run {RunId} into {DefaultBranch}.",
                    changes.Count,
                    run.Id,
                    merge.DefaultBranch);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Superseded-task reconciliation after merging run {RunId} into {DefaultBranch} failed; the merge and decision are unchanged.",
                run.Id,
                merge.DefaultBranch);
        }
    }

    /// <summary>
    /// Runs the trusted Orchestrator auto-curator after a task reaches Done. The decision is
    /// already committed; a curation failure is logged and never changes the decision, the merge,
    /// the prune or the task status.
    /// </summary>
    private async Task CurateCompletedTaskQuietlyAsync(TaskItem task, Project project, Run run)
    {
        if (knowledgeAutoCurator is null)
        {
            return;
        }

        try
        {
            await knowledgeAutoCurator.CurateAsync(
                new KnowledgeAutoCurationRequest
                {
                    ProjectId = project.Id,
                    TaskId = task.Id,
                    RunId = run.Id,
                    RoleId = task.RoleId,
                    TaskTitle = task.Title,
                    AcceptanceCriteria = task.AcceptanceCriteria,
                    RunSummary = run.Summary,
                    Trigger = KnowledgeAutoCurationTrigger.TaskCompleted
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Orchestrator auto-curation for completed task {TaskId} run {RunId} failed; the review decision is unchanged.",
                task.Id,
                run.Id);
        }
    }

    /// <summary>
    /// Runs one merge into the project default branch under the process-wide checkout gate, so a
    /// review decision, an explicit sync and any other writer never mutate the shared main checkout
    /// at the same time.
    /// </summary>
    private async Task<WorktreeMergeResult> MergeOnceAsync(
        Project project,
        Run run,
        string expectedCommitSha,
        CancellationToken cancellationToken,
        string? recordedIntegrationCommitSha = null)
    {
        using var lease = await _checkoutGate.AcquireAsync(cancellationToken);
        return await worktrees.MergeIntoDefaultBranchAsync(
            project,
            run.BranchName!,
            expectedCommitSha,
            $"chore: merge reviewed run {run.BranchName}",
            cancellationToken,
            run.WorkerId,
            recordedIntegrationCommitSha);
    }

    /// <summary>
    /// Takes the durable per-task review-decision claim with one conditional UPDATE. The task must
    /// still be the Review row for the exact run attempt, and any existing claim must be ours or
    /// expired. A claim is committed before the caller merges, so a concurrent reject sees it. The
    /// conditional update blocks only briefly on the row lock; a competing decision either sees
    /// the committed claim or re-evaluates the condition after the rollback.
    /// </summary>
    private async Task<bool> TryClaimDecisionAsync(
        ReviewContext context,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var until = now + DecisionClaimDuration();

        return await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "DecisionClaimToken" = {claimToken},
                        "DecisionClaimUntil" = {until}
                    WHERE "Id" = {context.Task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {context.Run.Attempt}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {context.Run.Id}
                            AND "Runs"."TaskId" = {context.Task.Id}
                            AND "Runs"."Attempt" = {context.Run.Attempt})
                      AND ("DecisionClaimToken" IS NULL
                           OR "DecisionClaimUntil" IS NULL
                           OR "DecisionClaimUntil" <= {now}
                           OR "DecisionClaimToken" = {claimToken})
                    """,
                    ct);

                return new TransactionStep<bool>(rows == 1, rows == 1);
            },
            cancellationToken);
    }

    /// <summary>
    /// Clears only this decision's claim. A claim that expired and was legitimately reclaimed by a
    /// newer decision is never cleared by the stale owner. The clear is best effort: if it fails,
    /// the expiry still unblocks the task.
    /// </summary>
    private async Task ReleaseDecisionClaimAsync(
        Guid taskId,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "TaskItems"
                SET "DecisionClaimToken" = NULL,
                    "DecisionClaimUntil" = NULL
                WHERE "Id" = {taskId}
                  AND "DecisionClaimToken" = {claimToken}
                """,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The review-decision claim {ClaimToken} for task {TaskId} could not be cleared; it expires on its own.",
                claimToken,
                taskId);
        }
    }

    /// <summary>
    /// A claim must outlive the longest autonomous merge and its post-merge prune (every
    /// integration attempt plus its verify command) with headroom, or an expired claim would let a
    /// reject into a running merge and the deploy drain stop counting the prune as live work.
    /// </summary>
    private TimeSpan DecisionClaimDuration()
    {
        var verifySeconds = Math.Max(60, options.Value.VerifyTimeoutSeconds);
        var integrationSeconds = Math.Max(0, options.Value.IntegrationAttempts) * (verifySeconds + 60);
        return TimeSpan.FromSeconds(Math.Max(600, integrationSeconds + 600));
    }

    /// <summary>
    /// Recovers a conflicting reviewed merge by merging the project default branch into the run
    /// branch, resolving content conflicts in favour of the reviewed work first (then the default
    /// branch), running the project verify command and retrying the merge into the default branch.
    /// Every attempt is evidence; the task attempt budget is never touched.
    /// </summary>
    private async Task<IntegrationRecovery> TryRecoverConflictAsync(
        ReviewContext context,
        string originalError,
        string actor,
        bool automatic,
        string attemptKey,
        CancellationToken cancellationToken)
    {
        var project = context.Project;
        var run = context.Run;
        var budget = Math.Max(0, options.Value.IntegrationAttempts);

        if (budget == 0)
        {
            return IntegrationRecovery.Unresolved(
                attempts: 0,
                "Automatic integration is disabled (Supervisor:IntegrationAttempts = 0). " + originalError);
        }

        if (string.IsNullOrWhiteSpace(project.VerifyCommand))
        {
            return IntegrationRecovery.Unresolved(
                attempts: 0,
                "Project.VerifyCommand is not configured, so an integrated branch cannot be verified. " + originalError);
        }

        if (string.IsNullOrWhiteSpace(run.WorktreePath) ||
            string.IsNullOrWhiteSpace(run.BranchName) ||
            string.IsNullOrWhiteSpace(run.CommitSha))
        {
            return IntegrationRecovery.Unresolved(
                attempts: 0,
                "The run has no worktree, branch or commit to integrate. " + originalError);
        }

        var handle = new WorktreeHandle(
            run.WorktreePath,
            run.BranchName,
            project.DefaultBranch,
            run.WorkerId);
        var verifyCommand = project.VerifyCommand.Trim();
        var verifyTimeout = TimeSpan.FromSeconds(options.Value.VerifyTimeoutSeconds);
        var reviewedTip = run.CommitSha.Trim();
        var failures = new List<string>();
        var attempts = 0;
        var verifyFailed = false;

        for (var attempt = 1; attempt <= budget; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempts = attempt;
            verifyFailed = false;

            // The first attempt protects the reviewed work; later attempts give the default branch
            // precedence when the reviewed side does not verify cleanly.
            var strategy = attempt == 1
                ? WorktreeIntegrationStrategy.Ours
                : WorktreeIntegrationStrategy.Theirs;

            WorktreeIntegrationResult integration;
            try
            {
                integration = await worktrees.IntegrateDefaultBranchAsync(
                    project,
                    handle,
                    reviewedTip,
                    strategy,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is WorktreeException or IOException)
            {
                failures.Add($"attempt {attempt} ({strategy}): {ex.Message}");
                await EmitIntegrationAttemptAsync(
                    context,
                    attempt,
                    strategy,
                    outcome: "Exception",
                    verify: null,
                    detail: ex.Message,
                    attemptKey,
                    cancellationToken: CancellationToken.None);
                var resetError = await TryResetAsync(handle, reviewedTip);
                if (resetError is not null)
                {
                    failures.Add($"attempt {attempt} ({strategy}): the run branch could not be reset: {resetError}");
                    break;
                }

                continue;
            }

            if (!integration.Succeeded)
            {
                failures.Add($"attempt {attempt} ({strategy}): {integration.Outcome}: {integration.Detail}");
                await EmitIntegrationAttemptAsync(
                    context,
                    attempt,
                    strategy,
                    integration.Outcome.ToString(),
                    verify: null,
                    detail: integration.Detail,
                    attemptKey,
                    cancellationToken: CancellationToken.None);

                // A missing worktree or a moved branch will not heal by retrying the same step.
                if (integration.Outcome is WorktreeIntegrationOutcome.StaleCommit or
                    WorktreeIntegrationOutcome.DirtyWorktree)
                {
                    break;
                }

                // A failed or unresolved integration can leave a partial merge; restore the
                // reviewed tip so the next strategy starts from a known commit.
                var resetError = await TryResetAsync(handle, reviewedTip);
                if (resetError is not null)
                {
                    failures.Add($"attempt {attempt} ({strategy}): the run branch could not be reset: {resetError}");
                    break;
                }

                continue;
            }

            var integrationSha = integration.CommitSha ?? reviewedTip;
            CommandResult verify;
            try
            {
                verify = await commands.RunAsync(
                    verifyCommand,
                    handle.Path,
                    verifyTimeout,
                    environment: null,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is CommandExecutionException or IOException)
            {
                failures.Add($"attempt {attempt} ({strategy}): the verify command could not run: {ex.Message}");
                await EmitIntegrationAttemptAsync(
                    context,
                    attempt,
                    strategy,
                    integration.Outcome.ToString(),
                    verify: null,
                    detail: "The verify command could not run: " + ex.Message,
                    attemptKey,
                    cancellationToken: CancellationToken.None);

                var resetError = await TryResetAsync(handle, reviewedTip);
                if (resetError is not null)
                {
                    failures.Add($"attempt {attempt} ({strategy}): the run branch could not be reset: {resetError}");
                    break;
                }

                continue;
            }

            if (!verify.Succeeded)
            {
                verifyFailed = true;
                var verifyDetail = verify.TimedOut
                    ? $"the verify command timed out after {verifyTimeout.TotalSeconds:0} seconds"
                    : $"the verify command exited with code {verify.ExitCode}";
                var stderr = Cap(verify.Stderr, 1024);
                var stdout = Cap(verify.Stdout, 1024);
                var output = string.Join(
                    "\n",
                    new[] { stdout, stderr }.Where(part => !string.IsNullOrWhiteSpace(part)));
                failures.Add($"attempt {attempt} ({strategy}): {verifyDetail}{(output.Length == 0 ? string.Empty : ": " + output)}");
                await EmitIntegrationAttemptAsync(
                    context,
                    attempt,
                    strategy,
                    integration.Outcome.ToString(),
                    verify,
                    detail: verifyDetail + (output.Length == 0 ? string.Empty : ": " + output),
                    attemptKey,
                    cancellationToken: CancellationToken.None);

                var resetError = await TryResetAsync(handle, reviewedTip);
                if (resetError is not null)
                {
                    failures.Add($"attempt {attempt} ({strategy}): the run branch could not be reset: {resetError}");
                    break;
                }

                continue;
            }

            await EmitIntegrationAttemptAsync(
                context,
                attempt,
                strategy,
                integration.Outcome.ToString(),
                verify,
                detail: null,
                attemptKey,
                CancellationToken.None,
                integrationCommitSha: integrationSha);

            try
            {
                var merge = await MergeOnceAsync(project, run, integrationSha, cancellationToken);
                await EmitSafeAsync(
                    run.Id,
                    "review.integration_succeeded",
                    new
                    {
                        taskId = context.Task.Id,
                        actor,
                        automatic,
                        attempts,
                        strategy = strategy.ToString(),
                        reviewedCommitSha = reviewedTip,
                        integrationCommitSha = integrationSha,
                        mergeCommitSha = merge.CommitSha,
                        defaultBranch = merge.DefaultBranch,
                        mergeKind = merge.Kind.ToString(),
                        attemptKey
                    },
                    CancellationToken.None);

                return IntegrationRecovery.Success(
                    merge,
                    attempts,
                    integrationSha,
                    failures.Count == 0 ? null : string.Join(" | ", failures));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is WorktreeException or IOException)
            {
                failures.Add($"attempt {attempt} ({strategy}): the merge retry failed: {ex.Message}");

                // Never reset a branch that moved underneath us; the reviewed tip is no longer
                // the tip and resetting would discard whatever moved it.
                if (ex is WorktreeException typed &&
                    typed.Reason is WorktreeFailureReason.StaleCommit or WorktreeFailureReason.BranchNotFound)
                {
                    break;
                }

                var resetError = await TryResetAsync(handle, reviewedTip);
                if (resetError is not null)
                {
                    failures.Add($"attempt {attempt} ({strategy}): the run branch could not be reset: {resetError}");
                    break;
                }
            }
        }

        var detail = Cap(string.Join(" | ", failures), IntegrationDetailCapBytes);
        await EmitSafeAsync(
            context.Run.Id,
            "review.integration_exhausted",
            new
            {
                taskId = context.Task.Id,
                actor,
                automatic,
                budget,
                attempts,
                branch = run.BranchName,
                reviewedCommitSha = reviewedTip,
                defaultBranch = project.DefaultBranch,
                detail,
                attemptKey
            },
            CancellationToken.None);

        return IntegrationRecovery.Unresolved(attempts, detail, verifyFailed);
    }

    private async Task EmitIntegrationAttemptAsync(
        ReviewContext context,
        int attempt,
        WorktreeIntegrationStrategy strategy,
        string outcome,
        CommandResult? verify,
        string? detail,
        string attemptKey,
        CancellationToken cancellationToken,
        string? integrationCommitSha = null)
    {
        await EmitSafeAsync(
            context.Run.Id,
            "review.integration_attempt",
            new
            {
                taskId = context.Task.Id,
                attempt,
                budget = options.Value.IntegrationAttempts,
                strategy = strategy.ToString(),
                outcome,
                verifyCommand = context.Project.VerifyCommand,
                verifyExitCode = verify?.ExitCode,
                verifyTimedOut = verify?.TimedOut,
                verifyDurationMs = verify is null ? (int?)null : (int)Math.Min(int.MaxValue, verify.Duration.TotalMilliseconds),
                verifyStdout = verify is null ? null : Cap(verify.Stdout, 1024),
                verifyStderr = verify is null ? null : Cap(verify.Stderr, 1024),
                detail = Cap(detail, IntegrationDetailCapBytes),
                branch = context.Run.BranchName,
                reviewedCommitSha = context.Run.CommitSha,
                // Only a verified integration attempt records the tip. A failed verify is reset and
                // must never be merged later from a stale attempt event.
                integrationCommitSha,
                defaultBranch = context.Project.DefaultBranch,
                attemptKey
            },
            cancellationToken);
    }

    private async Task<string?> TryResetAsync(WorktreeHandle handle, string commitSha)
    {
        try
        {
            await worktrees.ResetToCommitAsync(handle, commitSha, CancellationToken.None);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    private static bool IsCheckoutPreflightFailure(WorktreeFailureReason reason) =>
        reason is WorktreeFailureReason.WrongBranch
            or WorktreeFailureReason.DirtyRepository
            or WorktreeFailureReason.BehindRemote
            or WorktreeFailureReason.DivergedFromRemote;

    private static string BuildMergeAttemptKey(Project project, Run run, string? defaultHead) =>
        $"{project.DefaultBranch}@{defaultHead ?? "unknown"}#{run.CommitSha}";

    private static string ShortSha(string sha) =>
        sha.Length <= 12 ? sha : sha[..12];

    /// <summary>
    /// Reads the default-branch head from the checkout that owns the project. The worktree service
    /// routes a worker-backed project to its worker, so the guard keys on the same head the merge
    /// will target instead of a server-local clone. A worker read failure is returned as a typed
    /// detail so the caller can fail closed; a server-local read failure keeps the historical
    /// behaviour (no head, guard skipped) because the merge preflight reports the real problem.
    /// </summary>
    private async Task<DefaultBranchHeadRead> ReadDefaultBranchHeadAsync(
        Project project,
        Run run,
        CancellationToken cancellationToken)
    {
        var workerBacked = (run.WorkerId ?? project.DefaultWorkerId) is not null;
        if (string.IsNullOrWhiteSpace(project.RepoPath) ||
            string.IsNullOrWhiteSpace(project.DefaultBranch))
        {
            return workerBacked
                ? new DefaultBranchHeadRead(
                    null,
                    "The project has no repository path or default branch to read from its worker.")
                : new DefaultBranchHeadRead(null, null);
        }

        try
        {
            var head = await worktrees.ResolveBranchHeadAsync(
                project,
                project.DefaultBranch.Trim(),
                cancellationToken,
                run.WorkerId);

            if (!string.IsNullOrWhiteSpace(head))
            {
                return new DefaultBranchHeadRead(head.Trim(), null);
            }

            return workerBacked
                ? new DefaultBranchHeadRead(
                    null,
                    $"The worker checkout has no local '{project.DefaultBranch.Trim()}' branch to use as the merge target.")
                : new DefaultBranchHeadRead(null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (workerBacked)
            {
                logger.LogWarning(
                    ex,
                    "The default-branch head for worker-backed project {ProjectId} could not be read; the review decision fails closed.",
                    project.Id);
                var reason = ex is WorktreeException worktreeFailure
                    ? $"{worktreeFailure.Reason}: {ex.Message}"
                    : ex.Message;
                return new DefaultBranchHeadRead(null, reason);
            }

            logger.LogDebug(
                ex,
                "The default-branch head for project {ProjectId} could not be read; the repeated-merge guard is skipped for this attempt.",
                project.Id);
            return new DefaultBranchHeadRead(null, null);
        }
    }

    /// <summary>
    /// Counts earlier automatic merge, integration or verify failures for the exact same attempt
    /// key. A repaired default branch changes the key and the retry is allowed. When <paramref name="after"/>
    /// is set, only failures recorded after that instant count: a verified integration changes the
    /// merge subject, so failures it already replaced must not block the recovery retry. Checkout
    /// preflight failures are not counted: a dirty or wrong-branch checkout can be repaired without
    /// moving the default-branch head, and the preflight failure already blocks the task instead of
    /// requeueing it.
    /// </summary>
    private async Task<int> CountMergeAttemptFailuresAsync(
        Guid taskId,
        string attemptKey,
        DateTimeOffset? after,
        CancellationToken cancellationToken)
    {
        string[] failureTypes =
        [
            "review.merge_failed",
            "review.auto_merge_failed",
            "review.integration_exhausted"
        ];

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.RunEvents
            .AsNoTracking()
            .Where(row => row.Run.TaskId == taskId && failureTypes.Contains(row.Type));
        if (after is { } cutoff)
        {
            query = query.Where(row => row.CreatedAt > cutoff);
        }

        var payloads = await query
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(100)
            .Select(row => row.PayloadJson)
            .ToListAsync(cancellationToken);

        return payloads.Count(payload => PayloadHasAttemptKey(payload, attemptKey));
    }

    internal static bool PayloadHasAttemptKey(string payloadJson, string attemptKey)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("attemptKey", out var value) &&
                   value.ValueKind == JsonValueKind.String &&
                   string.Equals(value.GetString(), attemptKey, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the most recent verified integration tip recorded for this exact run and reviewed
    /// commit. A crash or CAS loss after an integration leaves the run branch on that tip; the
    /// durable event is the evidence that the extra commit came from the automatic integration and
    /// not from an unrelated branch move. The record time also scopes the repeated-failure guard to
    /// failures after the integration, which is the point where the merge subject changed.
    /// </summary>
    private async Task<RecordedIntegration?> LoadRecordedIntegrationAsync(
        Run run,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.CommitSha))
        {
            return null;
        }

        var reviewedTip = run.CommitSha.Trim();
        string[] integrationTypes = ["review.integration_succeeded", "review.integration_attempt"];

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var payloads = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == run.Id && integrationTypes.Contains(row.Type))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(100)
            .Select(row => new { row.Type, row.PayloadJson, row.CreatedAt })
            .ToListAsync(cancellationToken);

        foreach (var payload in payloads)
        {
            var tip = ReadVerifiedIntegrationTip(payload.Type, payload.PayloadJson, reviewedTip);
            if (tip is not null)
            {
                return new RecordedIntegration(tip, payload.CreatedAt);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads <c>integrationCommitSha</c> only from an event that names this exact reviewed commit.
    /// A <c>review.integration_attempt</c> event counts only when the attempt outcome shows the
    /// integration landed and the verify exit code is zero; the notification is written before the
    /// merge retry.
    /// </summary>
    internal static string? ReadVerifiedIntegrationTip(
        string eventType,
        string payloadJson,
        string reviewedCommitSha)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("integrationCommitSha", out var integration) ||
                integration.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(integration.GetString()) ||
                !root.TryGetProperty("reviewedCommitSha", out var reviewed) ||
                reviewed.ValueKind != JsonValueKind.String ||
                !string.Equals(
                    reviewed.GetString(),
                    reviewedCommitSha.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (string.Equals(eventType, "review.integration_attempt", StringComparison.Ordinal))
            {
                var outcome = root.TryGetProperty("outcome", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                if (!string.Equals(outcome, "Merged", StringComparison.Ordinal) &&
                    !string.Equals(outcome, "AlreadyIntegrated", StringComparison.Ordinal))
                {
                    return null;
                }

                if (!root.TryGetProperty("verifyExitCode", out var verifyExitCode) ||
                    verifyExitCode.ValueKind != JsonValueKind.Number ||
                    !verifyExitCode.TryGetInt32(out var exitCode) ||
                    exitCode != 0)
                {
                    return null;
                }
            }

            return integration.GetString()!.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<int> CountRemediationsAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.RunEvents
            .AsNoTracking()
            .CountAsync(
                row => row.Type == RemediationRequestedEventType && row.Run.TaskId == taskId,
                cancellationToken);
    }

    /// <summary>
    /// Returns an approved run that could not be integrated to the queue once more, carrying the
    /// reviewer findings and the integration evidence. The next run rebases on the current default
    /// branch and must pass the same verify command; a repeated failure blocks for a human.
    /// </summary>
    private async Task<ReviewDecisionOutcome> ReturnForRemediationAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string error,
        IntegrationRecovery? recovery,
        string errorCode,
        string? attemptKey,
        int remediationNumber,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var attempts = recovery?.Attempts ?? 0;
        var evidence = Cap(
            (string.IsNullOrWhiteSpace(error)
                ? "The automatic integration did not produce a verifiable branch."
                : error) +
            (string.IsNullOrWhiteSpace(recovery?.Detail) ? string.Empty : "\n" + recovery!.Detail),
            StopDetailCapBytes);
        var remediation = Cap(
            "The reviewer approved this run, but the automatic integration into the project default " +
            "branch failed; the branch and worktree were kept. Rebase or merge the current default " +
            "branch into the task branch, resolve the conflicts, and make the project verify command " +
            "pass on the merged tree. Integration evidence:\n" + evidence,
            FeedbackCapBytes);
        var detail = Cap(
            $"Reviewer approved run {context.Run.Id}, but automatic integration failed " +
            (attempts > 0 ? $"after {attempts} integration attempt(s); " : string.Empty) +
            $"the task returned to Ready for bounded remediation attempt {remediationNumber} of " +
            $"{options.Value.MaxIntegrationRemediations}. The branch and worktree were kept. " +
            errorCode + ": " + evidence,
            StopDetailCapBytes);
        var availableAt = now + TimeSpan.FromSeconds(Math.Max(0, options.Value.RetryBackoffSeconds));
        var payload = BuildDecisionPayload(
            context,
            reviewerPayload,
            reviewerApproval,
            ReviewDecisionKind.Reject,
            ReviewActors.Supervisor,
            feedback: null,
            merged: false,
            mergeCommitSha: null,
            defaultBranch: context.Project.DefaultBranch,
            decidedAt: now) with
        {
            ErrorCode = IntegrationRemediationCode,
            Error = evidence,
            RemediationDetail = remediation,
            IntegrationAttempts = attempts,
            IntegrationRecovered = false,
            IntegrationCommitSha = recovery?.IntegrationCommitSha,
            IntegrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes)
        };

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Ready"},
                        "AvailableAt" = {availableAt},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = {detail}
                    WHERE "Id" = {context.Task.Id}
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
                    RunId = context.Run.Id,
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the integration remediation was being requested.");
        }

        await EmitSafeAsync(
            context.Run.Id,
            TransitionedEventType,
            new
            {
                taskId = context.Task.Id,
                from = "Review",
                to = "Ready",
                actor = ReviewActors.Supervisor,
                reason = "review.integration_remediation",
                automatic = true,
                detail,
                remediationNumber,
                errorCode = IntegrationRemediationCode,
                runId = context.Run.Id,
                decisionApprovalId = approvalId,
                integrationAttempts = attempts,
                integrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes),
                attemptKey
            },
            CancellationToken.None);

        await EmitSafeAsync(
            context.Run.Id,
            RemediationRequestedEventType,
            new
            {
                taskId = context.Task.Id,
                errorCode = IntegrationRemediationCode,
                reason = errorCode,
                error = evidence,
                remediationNumber,
                branch = context.Run.BranchName,
                commitSha = context.Run.CommitSha,
                defaultBranch = context.Project.DefaultBranch,
                decisionApprovalId = approvalId,
                integrationAttempts = attempts,
                integrationCommitSha = recovery?.IntegrationCommitSha,
                integrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes),
                attemptKey
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogWarning(
            "Autonomous integration for run {RunId} task {TaskId} failed; returning the task to " +
            "Ready for remediation {Remediation}/{Limit}: {Error}",
            context.Run.Id,
            context.Task.Id,
            remediationNumber,
            options.Value.MaxIntegrationRemediations,
            error);

        return ReviewDecisionOutcome.Success(detail, applied: true);
    }

    private async Task<ReviewDecisionOutcome> BlockAfterAutoMergeFailureAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string error,
        IntegrationRecovery? recovery,
        CancellationToken cancellationToken,
        Guid decisionClaimToken,
        string errorCode = "AutoMergeFailed",
        TaskStopReason stopReason = TaskStopReason.ReviewMergeFailed,
        string reasonCode = "ReviewMergeFailed",
        string? attemptKey = null,
        string? defaultHead = null)
    {
        var remediationLimit = options.Value.MaxIntegrationRemediations;
        var priorRemediations = stopReason == TaskStopReason.ReviewMergeFailed
            ? await CountRemediationsAsync(context.Task.Id, cancellationToken)
            : 0;

        // An integration conflict the resolver refuses returns the approved run to the programmer
        // through the bounded remediation path. A verify failure after a successful integration is
        // the newer auto-repair path's case, and once a remediation was requested a repeated
        // failure blocks instead of requeueing through auto-repair.
        if (stopReason == TaskStopReason.ReviewMergeFailed &&
            reasonCode != "RepeatedMergeFailure" &&
            remediationLimit > 0 &&
            priorRemediations < remediationLimit &&
            AutoRepairPolicy.IsRepairableErrorCode(errorCode) &&
            recovery is not { VerifyFailed: true } &&
            !TaskAttemptBudget.IsAgentBudgetExhausted(context.Task))
        {
            return await ReturnForRemediationAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                error,
                recovery,
                errorCode,
                attemptKey,
                priorRemediations + 1,
                cancellationToken);
        }

        var now = time.GetUtcNow();
        var attempts = recovery?.Attempts ?? 0;
        string? repairNote = null;

        if (priorRemediations == 0 && AutoRepairPolicy.IsRepairableErrorCode(errorCode))
        {
            var repair = await TryAutoRepairAsync(
                context,
                errorCode,
                defaultHead,
                error,
                attemptKey,
                decisionClaimToken,
                cancellationToken);
            if (repair.Outcome is not null)
            {
                return repair.Outcome;
            }

            repairNote = repair.BlockDetail;
        }

        var detail = Cap(
            $"Autonomous review could not merge run {context.Run.Id} " +
            (attempts > 0 ? $"after {attempts} automatic integration attempt(s); " : string.Empty) +
            $"the task is blocked for a human. The branch and worktree were kept. {errorCode}: {error}" +
            (string.IsNullOrWhiteSpace(repairNote) ? string.Empty : " " + repairNote),
            StopDetailCapBytes);
        var payload = BuildDecisionPayload(
            context,
            reviewerPayload,
            reviewerApproval,
            ReviewDecisionKind.Reject,
            ReviewActors.Supervisor,
            feedback: null,
            merged: false,
            mergeCommitSha: null,
            defaultBranch: context.Project.DefaultBranch,
            decidedAt: now) with
        {
            ErrorCode = errorCode,
            Error = Cap(error, StopDetailCapBytes),
            IntegrationAttempts = attempts,
            IntegrationRecovered = false,
            IntegrationCommitSha = recovery?.IntegrationCommitSha,
            IntegrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes)
        };

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {stopReason.ToString()},
                        "StopDetail" = {detail},
                        "DecisionClaimToken" = NULL,
                        "DecisionClaimUntil" = NULL
                    WHERE "Id" = {context.Task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {context.Run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {context.Run.Id}
                            AND "Runs"."TaskId" = {context.Task.Id}
                            AND "Runs"."Attempt" = {context.Run.Attempt})
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<bool>(false, false);
                }

                db.Approvals.Add(new Approval
                {
                    Id = approvalId,
                    RunId = context.Run.Id,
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the autonomous merge failure was being blocked.");
        }

        await EmitSafeAsync(
            context.Run.Id,
            TransitionedEventType,
            new
            {
                taskId = context.Task.Id,
                from = "Review",
                to = "Blocked",
                actor = ReviewActors.Supervisor,
                reason = reasonCode == "ReviewCheckoutNotReady"
                    ? "review.checkout_not_ready"
                    : "review.auto_merge_failed",
                automatic = true,
                detail,
                stopReason = stopReason.ToString(),
                reasonCode,
                runId = context.Run.Id,
                decisionApprovalId = approvalId,
                integrationAttempts = attempts,
                integrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes),
                attemptKey
            },
            CancellationToken.None);

        await EmitSafeAsync(
            context.Run.Id,
            reasonCode == "ReviewCheckoutNotReady"
                ? "review.preflight_failed"
                : "review.auto_merge_failed",
            new
            {
                taskId = context.Task.Id,
                errorCode,
                reasonCode,
                reason = errorCode,
                error = Cap(error, StopDetailCapBytes),
                branch = context.Run.BranchName,
                commitSha = context.Run.CommitSha,
                defaultBranch = context.Project.DefaultBranch,
                decisionApprovalId = approvalId,
                integrationAttempts = attempts,
                integrationCommitSha = recovery?.IntegrationCommitSha,
                integrationDetail = Cap(recovery?.Detail, IntegrationDetailCapBytes),
                attemptKey
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogError(
            "Autonomous merge for run {RunId} task {TaskId} failed; the task is blocked: {Error}",
            context.Run.Id,
            context.Task.Id,
            error);

        return ReviewDecisionOutcome.Failed(
            stopReason == TaskStopReason.ReviewCheckoutNotReady
                ? ReviewDecisionFailure.PreflightFailed
                : ReviewDecisionFailure.MergeFailed,
            detail,
            applied: true);
    }

    /// <summary>
    /// Applies the deterministic auto-repair policy to an automatic merge/verify failure. When a
    /// repair is allowed the task is CAS-returned from <see cref="WorkItemStatus.Review"/> to
    /// <see cref="WorkItemStatus.Ready"/> with fresh agent budget and bounded builder guidance, and
    /// the <c>review.auto_repair</c> evidence row is inserted in the same transaction. The branch,
    /// worktree and reviewed commit are kept, so the next builder run repairs the conflict in the
    /// normal deterministic checkout. When a limit is reached the caller blocks as before and the
    /// returned note explains why automatic repair stopped.
    /// </summary>
    private async Task<AutoRepairExecution> TryAutoRepairAsync(
        ReviewContext context,
        string errorCode,
        string? defaultHead,
        string error,
        string? attemptKey,
        Guid decisionClaimToken,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;

        // A stopped autonomy session must not create a new run. The reject path refuses this
        // requeue for the same reason; auto-repair must not be a back door around it.
        if (context.AutonomySession is { } session &&
            !AutonomySessionStateMachine.AcceptsNewWork(session.Status))
        {
            return AutoRepairExecution.Blocked(
                $"Automatic repair was not applied because autonomy session {session.Id} is {session.Status}; the stopped session must not create a new run.");
        }

        var now = time.GetUtcNow();
        var evidence = await LoadAutoRepairEvidenceAsync(run.Id, cancellationToken);
        var signature = AutoRepairPolicy.ComputeSignature(
            errorCode,
            context.Project.DefaultBranch,
            defaultHead,
            error,
            evidence,
            new string?[] { run.WorktreePath, context.Project.RepoPath });
        var counts = await CountAutoRepairAttemptsAsync(task.Id, signature.Key, cancellationToken);
        var decision = AutoRepairPolicy.Decide(
            counts.SameKey,
            counts.Global,
            options.Value.AutoRepairSameFailureLimit,
            options.Value.AutoRepairMaxAttempts);

        if (!decision.Repair)
        {
            return AutoRepairExecution.Blocked(decision.Reason);
        }

        var guidance = AutoRepairPolicy.BuildGuidance(signature, decision);
        var description = AppendAutoRepairGuidance(task.Description, guidance);
        var payloadJson = JsonSerializer.Serialize(
            new
            {
                taskId = task.Id,
                runId = run.Id,
                repairKey = signature.Key,
                sameKeyAttempt = decision.SameKeyAttempt,
                sameKeyLimit = decision.SameKeyLimit,
                globalAttempt = decision.GlobalAttempt,
                globalLimit = decision.GlobalLimit,
                errorCode,
                errorSummary = signature.Summary,
                branch = run.BranchName,
                defaultBranch = signature.DefaultBranch,
                defaultHead = signature.DefaultBranchHead,
                conflictFiles = signature.ConflictFiles,
                verifyExitCode = signature.VerifyExitCode,
                strategy = signature.Strategy,
                attemptKey = signature.AttemptKey ?? attemptKey
            },
            AutoRepairJsonOptions);

        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Ready"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "AgentAttempts" = 0,
                        "InfrastructureAttempts" = 0,
                        "MaxAttempts" = {TaskAttemptBudget.NormalizeMaxAttempts(task.MaxAttempts)},
                        "Description" = {description},
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "DecisionClaimToken" = NULL,
                        "DecisionClaimUntil" = NULL,
                        "ClaimedAgentId" = NULL
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {run.Id}
                            AND "Runs"."TaskId" = {task.Id}
                            AND "Runs"."Attempt" = {run.Attempt})
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<bool>(false, false);
                }

                db.RunEvents.Add(new RunEvent
                {
                    Id = Guid.CreateVersion7(),
                    RunId = run.Id,
                    Type = AutoRepairPolicy.EventType,
                    PayloadJson = payloadJson,
                    CreatedAt = now
                });

                await db.SaveChangesAsync(ct);
                return new TransactionStep<bool>(true, true);
            },
            cancellationToken);

        if (!applied)
        {
            return new AutoRepairExecution(
                ReviewDecisionOutcome.Failed(
                    ReviewDecisionFailure.Conflict,
                    "The task changed while the automatic repair was being queued; the task was not moved."),
                BlockDetail: null);
        }

        var detail = Cap(
            $"Automatic review repair {decision.SameKeyAttempt} of {decision.SameKeyLimit} queued after " +
            $"{errorCode}; the task returns to Ready with merge guidance. The branch and worktree were kept. " +
            $"{signature.Summary}",
            StopDetailCapBytes);

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = "Ready",
                actor = ReviewActors.Supervisor,
                reason = AutoRepairPolicy.EventType,
                automatic = true,
                detail,
                runId = run.Id,
                repairKey = signature.Key,
                sameKeyAttempt = decision.SameKeyAttempt,
                sameKeyLimit = decision.SameKeyLimit,
                globalAttempt = decision.GlobalAttempt,
                globalLimit = decision.GlobalLimit,
                errorCode,
                conflictFiles = signature.ConflictFiles,
                verifyExitCode = signature.VerifyExitCode,
                branch = run.BranchName,
                defaultBranch = signature.DefaultBranch,
                defaultHead = signature.DefaultBranchHead,
                availableAt = now
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogWarning(
            "Automatic merge failure for run {RunId} task {TaskId} was requeued for repair {Attempt} of {Limit} (global {Global} of {GlobalLimit}): {ErrorCode} {Summary}",
            run.Id,
            task.Id,
            decision.SameKeyAttempt,
            decision.SameKeyLimit,
            decision.GlobalAttempt,
            decision.GlobalLimit,
            errorCode,
            signature.Summary);

        return new AutoRepairExecution(
            ReviewDecisionOutcome.Success(detail, applied: true),
            BlockDetail: null);
    }

    /// <summary>
    /// The latest durable merge/verify evidence for one run. Only the reviewed failure signatures
    /// are read: merge conflict git output, integration verify output and the automatic-merge
    /// failure summary. The query is bounded to the newest rows.
    /// </summary>
    private async Task<IReadOnlyList<AutoRepairEvidenceEvent>> LoadAutoRepairEvidenceAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        string[] types =
        [
            "review.merge_failed",
            "review.integration_attempt",
            "review.auto_merge_failed"
        ];

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId && types.Contains(row.Type))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(32)
            .Select(row => new { row.Type, row.PayloadJson, row.CreatedAt })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row => new AutoRepairEvidenceEvent(row.Type, row.PayloadJson, row.CreatedAt))
            .ToList();
    }

    /// <summary>
    /// Counts the prior <c>review.auto_repair</c> events for this task. The global backstop is an
    /// exact task-wide count; the same-signature count parses the newest 64 payloads, which is far
    /// beyond any configured per-signature limit.
    /// </summary>
    private async Task<(int SameKey, int Global)> CountAutoRepairAttemptsAsync(
        Guid taskId,
        string repairKey,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.RunEvents
            .AsNoTracking()
            .Where(row => row.Run.TaskId == taskId && row.Type == AutoRepairPolicy.EventType);

        var global = await query.CountAsync(cancellationToken);
        var payloads = await query
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(AutoRepairPolicy.EventLookbackLimit)
            .Select(row => row.PayloadJson)
            .ToListAsync(cancellationToken);

        return (
            payloads.Count(payload => AutoRepairPolicy.PayloadHasRepairKey(payload, repairKey)),
            global);
    }

    /// <summary>
    /// Appends one current guidance section to the task description. A previous auto-repair section
    /// is replaced instead of accumulating, so repeated repairs cannot grow the description without
    /// bound. The guidance itself is capped by <see cref="AutoRepairPolicy.GuidanceMaxChars"/>.
    /// </summary>
    private static string AppendAutoRepairGuidance(string? description, string guidance)
    {
        var existing = description?.TrimEnd() ?? string.Empty;
        var markerIndex = existing.LastIndexOf(AutoRepairPolicy.GuidanceMarker, StringComparison.Ordinal);
        if (markerIndex >= 0)
        {
            existing = existing[..markerIndex].TrimEnd();
        }

        return existing.Length == 0 ? guidance : existing + "\n\n" + guidance;
    }

    /// <summary>
    /// Claims the task before returning it to the queue, so a reject or request-changes that
    /// arrives while an approve merge is in flight returns Conflict instead of moving the task
    /// out from under the merge.
    /// </summary>
    private async Task<ReviewDecisionOutcome> RejectCoreAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        string? feedback,
        ReviewDecisionKind decision,
        bool automatic,
        CancellationToken cancellationToken)
    {
        var task = context.Task;

        // Reject and request changes return the task to Ready unless the attempt budget is spent.
        // A terminal autonomy session must never receive that Ready row: the supervisor would
        // claim it outside the session envelope and start a new run. The feature stays in Review
        // for the autonomy decision page, where approve/reject do not create runs.
        if (!TaskAttemptBudget.IsAgentBudgetExhausted(task.AgentAttempts, task.MaxAttempts) &&
            context.AutonomySession is { } autonomySession &&
            !AutonomySessionStateMachine.AcceptsNewWork(autonomySession.Status))
        {
            logger.LogWarning(
                "Review decision {Decision} for run {RunId} task {TaskId} was refused: autonomy session {SessionId} is already {Status}.",
                decision,
                context.Run.Id,
                task.Id,
                autonomySession.Id,
                autonomySession.Status);
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.SessionEnded,
                $"Autonomy session {autonomySession.Id} is {autonomySession.Status}; the feature was not returned to the queue because the stopped session must not create new runs. The task stays in Review for a human decision.");
        }

        var claimToken = Guid.CreateVersion7();
        if (!await TryClaimDecisionAsync(context, claimToken, cancellationToken))
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"Another review decision is being applied to task '{task.Title}'; the request was not applied. Retry when it finishes.");
        }

        try
        {
            var outcome = await RejectClaimedAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                feedback,
                decision,
                automatic,
                claimToken,
                cancellationToken);

            if (!outcome.Applied)
            {
                await ReleaseDecisionClaimAsync(task.Id, claimToken, CancellationToken.None);
            }

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await ReleaseDecisionClaimAsync(task.Id, claimToken, CancellationToken.None);
            throw;
        }
    }

    private async Task<ReviewDecisionOutcome> RejectClaimedAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        string? feedback,
        ReviewDecisionKind decision,
        bool automatic,
        Guid decisionClaimToken,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;

        var requestChanges = decision == ReviewDecisionKind.RequestChanges;
        var humanFeedback = feedback?.Trim() ?? string.Empty;
        if (!automatic && humanFeedback.Length == 0)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Validation,
                requestChanges
                    ? "Request changes needs explicit human feedback."
                    : "A rejection needs explicit human feedback.");
        }

        var reviewerFeedback = reviewerPayload.Feedback?.Trim();
        var reviewerSummary = reviewerPayload.Summary?.Trim();
        var reviewerVerdict = reviewerPayload.Verdict;
        var reviewerFallback = reviewerVerdict == ReviewVerdict.Error
            ? FirstNonEmpty(
                reviewerPayload.Error,
                reviewerSummary,
                reviewerFeedback,
                DescribeReviewerFindings(reviewerPayload.Findings))
            : FirstNonEmpty(
                reviewerFeedback,
                reviewerSummary,
                DescribeReviewerFindings(reviewerPayload.Findings));

        if (automatic && string.IsNullOrWhiteSpace(reviewerFallback))
        {
            reviewerFallback = reviewerVerdict == ReviewVerdict.Error
                ? "The reviewer failed without a message."
                : "The reviewer rejected the run without feedback.";
        }

        var cappedHumanFeedback = humanFeedback.Length == 0
            ? null
            : Cap(humanFeedback, FeedbackCapBytes);
        var detailFeedback = automatic ? reviewerFallback! : humanFeedback;
        var feedbackLabel = automatic
            ? reviewerVerdict == ReviewVerdict.Error ? "Reviewer error: " : "Reviewer feedback: "
            : "Human feedback: ";
        var now = time.GetUtcNow();

        // Reviewer feedback is compared across attempts by a deterministic signature. A new
        // signature is progress and follows the existing backoff; the same signature beyond the
        // configured limit is a stall, and the task is split instead of blindly requeued. Multiple
        // independent blocker findings are also split immediately: one builder attempt cannot
        // safely answer several unrelated requirements.
        ReviewFeedbackDecision? feedbackDecision = null;
        if (automatic)
        {
            var signature = ReviewFeedbackSignature.Compute(reviewerPayload);
            var history = await LoadReviewFeedbackHistoryAsync(task.Id, run.Id, cancellationToken);
            feedbackDecision = ReviewFeedbackPolicy.Decide(
                signature,
                history.ConsecutiveSameSignature(signature) + 1,
                history.DistinctSignatureCount(signature),
                CountIndependentBlockers(reviewerPayload.Findings),
                TaskAttemptBudget.IsAgentBudgetExhausted(task.AgentAttempts, task.MaxAttempts),
                new ReviewFeedbackLimits(
                    options.Value.ReviewFeedbackSameSignatureLimit,
                    options.Value.ReviewFeedbackMaxDistinctAttempts,
                    options.Value.ReviewFeedbackMultipleBlockerLimit));

            if (feedbackDecision.Split)
            {
                return await SplitOrBlockStalledAsync(
                    context,
                    reviewerPayload,
                    reviewerApproval,
                    actor,
                    decision,
                    decisionClaimToken,
                    feedbackDecision,
                    detailFeedback,
                    feedbackLabel,
                    cancellationToken);
            }
        }

        // The review budget is the normal agent budget, never the monotonic claim counter: an
        // infrastructure retry gives AgentAttempts back but still advances Attempts, so comparing
        // Attempts here would block a task that still has agent attempts left.
        var block = feedbackDecision?.Block ??
            TaskAttemptBudget.IsAgentBudgetExhausted(task.AgentAttempts, task.MaxAttempts);
        var target = block ? WorkItemStatus.Blocked : WorkItemStatus.Ready;
        var availableAt = block
            ? now
            : now + TimeSpan.FromSeconds(options.Value.RetryBackoffSeconds);
        var stopReason = block ? TaskStopReason.MaxAttempts : (TaskStopReason?)null;
        var reason = automatic
            ? "review.auto_retry"
            : requestChanges ? "review.changes_requested" : "review.rejected";
        var humanAction = requestChanges ? "Review changes requested" : "Review rejected";
        var detail = Cap(
            block
                ? automatic
                    ? $"Review did not pass at attempt {task.AgentAttempts} of {task.MaxAttempts}; the task is blocked and needs a human. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}"
                    : $"{humanAction} at attempt {task.AgentAttempts} of {task.MaxAttempts}; the task is blocked and needs a human. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}"
                : automatic
                    ? $"The reviewer did not approve; the task returns to Ready for another attempt. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}"
                    : $"{humanAction}; the task returns to Ready for another attempt. {feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}",
            StopDetailCapBytes);

        var payload = BuildDecisionPayload(
            context,
            reviewerPayload,
            reviewerApproval,
            decision,
            actor,
            cappedHumanFeedback,
            merged: false,
            mergeCommitSha: null,
            defaultBranch: context.Project.DefaultBranch,
            decidedAt: now);
        if (feedbackDecision is not null)
        {
            payload = WithFeedbackEvidence(payload, feedbackDecision, splitGoalTaskId: null);
        }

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
                        "StopDetail" = {detail},
                        "DecisionClaimToken" = NULL,
                        "DecisionClaimUntil" = NULL
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {run.Id}
                            AND "Runs"."TaskId" = {task.Id}
                            AND "Runs"."Attempt" = {run.Attempt})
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"The task changed while the {(requestChanges ? "request for changes" : "rejection")} was being applied; the task was not moved.");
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
                reason,
                automatic,
                detail,
                feedback = cappedHumanFeedback,
                reviewerFeedback,
                reviewerSummary,
                reviewerErrorCode = reviewerPayload.ErrorCode,
                reviewerError = reviewerPayload.Error,
                reviewFeedbackSignature = feedbackDecision?.Signature,
                reviewFeedbackRepeat = feedbackDecision?.SameSignatureRepeat,
                reviewFeedbackDistinct = feedbackDecision?.DistinctSignatures,
                stopReason = stopReason?.ToString(),
                availableAt = block ? (DateTimeOffset?)null : availableAt,
                runId = run.Id,
                decisionApprovalId = approvalId,
                reviewerVerdict = reviewerVerdict.ToString()
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            automatic
                ? "review.auto_retry"
                : requestChanges ? "review.changes_requested" : "review.rejected",
            new
            {
                taskId = task.Id,
                actor,
                automatic,
                target = target.ToString(),
                feedback = cappedHumanFeedback,
                reviewerFeedback,
                reviewerSummary,
                reviewerErrorCode = reviewerPayload.ErrorCode,
                reviewerError = reviewerPayload.Error,
                reviewFeedbackSignature = feedbackDecision?.Signature,
                reviewFeedbackRepeat = feedbackDecision?.SameSignatureRepeat,
                reviewFeedbackDistinct = feedbackDecision?.DistinctSignatures,
                block,
                decisionApprovalId = approvalId,
                worktreePath = run.WorktreePath,
                branch = run.BranchName
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogInformation(
            "Review for run {RunId} task {TaskId} was {Action} by {Actor}; task is {Status}, worktree kept at {Worktree}.",
            run.Id,
            task.Id,
            automatic
                ? "returned to the queue automatically"
                : requestChanges ? "sent back for changes" : "rejected",
            actor,
            target,
            run.WorktreePath);

        return ReviewDecisionOutcome.Success(
            block
                ? requestChanges
                    ? "Changes were requested and the task is blocked at its attempt budget; the worktree was kept."
                    : "The run was rejected and the task is blocked; the worktree was kept."
                : automatic
                    ? "The run did not pass review; the task returned to Ready automatically and the worktree was kept."
                    : requestChanges
                        ? "Changes were requested; the task returned to Ready with the feedback and the worktree was kept."
                        : "The run was rejected; the task returned to Ready with the feedback and the worktree was kept.",
            applied: true);
    }

    /// <summary>
    /// Loads the prior automatic reviewer reject decisions for a task, newest first. Only
    /// supervisor reject decisions participate: a human decision breaks the automatic feedback
    /// chain, because the next attempt is no longer an unsupervised reviewer retry. Older payloads
    /// without a stored signature are re-hashed from their reviewer snapshot, so the guard works
    /// across a deployment.
    /// </summary>
    private async Task<ReviewFeedbackHistory> LoadReviewFeedbackHistoryAsync(
        Guid taskId,
        Guid currentRunId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var payloads = await db.Approvals
            .AsNoTracking()
            .Where(row => row.Kind == ReviewSchema.DecisionKind &&
                          row.Status == ApprovalStatus.Rejected &&
                          row.Run.TaskId == taskId &&
                          row.RunId != currentRunId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(50)
            .Select(row => row.PayloadJson)
            .ToListAsync(cancellationToken);

        var signatures = new List<string>(payloads.Count);
        foreach (var payloadJson in payloads)
        {
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(payloadJson);
            if (payload is null ||
                payload.Decision != ReviewDecisionKind.Reject ||
                !string.Equals(payload.Actor, ReviewActors.Supervisor, StringComparison.Ordinal))
            {
                // A human decision (or a decision row from before the automatic policy) is a
                // boundary: the previous attempt is not part of this automatic feedback chain.
                break;
            }

            var signature = payload.ReviewFeedbackSignature ?? ReviewFeedbackSignature.Compute(payload);
            if (string.IsNullOrWhiteSpace(signature))
            {
                break;
            }

            signatures.Add(signature);
        }

        return new ReviewFeedbackHistory(signatures);
    }

    /// <summary>
    /// A deterministic approximation of "independent blockers": blocker findings on distinct
    /// files. Findings without a file fall back to their message, so two separate unlocated
    /// blockers are still two. Major/minor/nit findings do not trigger the immediate split.
    /// </summary>
    private static int CountIndependentBlockers(IReadOnlyList<ReviewFinding>? findings)
    {
        if (findings is null || findings.Count == 0)
        {
            return 0;
        }

        return findings
            .Where(finding => finding.Severity == ReviewFindingSeverity.Blocker)
            .Select(finding => string.IsNullOrWhiteSpace(finding.File)
                ? (finding.Message ?? string.Empty).Trim()
                : finding.File.Trim())
            .Where(location => location.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    /// <summary>Copies the pure policy counters into the durable decision payload.</summary>
    private static ReviewDecisionPayload WithFeedbackEvidence(
        ReviewDecisionPayload payload,
        ReviewFeedbackDecision decision,
        Guid? splitGoalTaskId) =>
        payload with
        {
            ReviewFeedbackSignature = decision.Signature,
            ReviewFeedbackRepeat = decision.SameSignatureRepeat,
            ReviewFeedbackDistinct = decision.DistinctSignatures,
            SplitReason = decision.Action == ReviewFeedbackAction.Split ? decision.Reason : null,
            SplitGoalTaskId = splitGoalTaskId
        };

    /// <summary>
    /// The stalled-feedback fork. A task that can be split safely gets one Ready Orchestrator
    /// remediation goal; every unsafe case (disabled splitting, depth exhausted, autonomy session,
    /// missing Orchestrator) blocks with <see cref="TaskStopReason.ReviewFeedbackStalled"/> instead
    /// of creating an unbounded chain.
    /// </summary>
    private async Task<ReviewDecisionOutcome> SplitOrBlockStalledAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        ReviewDecisionKind decision,
        Guid decisionClaimToken,
        ReviewFeedbackDecision feedbackDecision,
        string? detailFeedback,
        string feedbackLabel,
        CancellationToken cancellationToken)
    {
        var task = context.Task;
        var maxDepth = options.Value.ReviewFeedbackMaxSplitDepth;
        var currentDepth = ReviewSplitMarker.TryParse(task.Description, out var marker)
            ? marker.Depth
            : 0;

        if (maxDepth <= 0)
        {
            return await BlockStalledAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                decision,
                decisionClaimToken,
                feedbackDecision,
                detailFeedback,
                feedbackLabel,
                "automatic splitting is disabled (Supervisor:ReviewFeedbackMaxSplitDepth is 0)",
                cancellationToken);
        }

        if (currentDepth >= maxDepth)
        {
            return await BlockStalledAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                decision,
                decisionClaimToken,
                feedbackDecision,
                detailFeedback,
                feedbackLabel,
                $"the split depth limit {maxDepth} is reached (this task is at depth {currentDepth})",
                cancellationToken);
        }

        if (context.AutonomySession is not null)
        {
            return await BlockStalledAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                decision,
                decisionClaimToken,
                feedbackDecision,
                detailFeedback,
                feedbackLabel,
                "the task belongs to an autonomy session, and a new goal outside its envelope must not run",
                cancellationToken);
        }

        var orchestratorRoleId = await LoadOrchestratorRoleIdAsync(task.ProjectId, cancellationToken);
        if (orchestratorRoleId is null)
        {
            return await BlockStalledAsync(
                context,
                reviewerPayload,
                reviewerApproval,
                actor,
                decision,
                decisionClaimToken,
                feedbackDecision,
                detailFeedback,
                feedbackLabel,
                "the project has no eligible Orchestrator agent to plan the split",
                cancellationToken);
        }

        return await SplitAfterReviewAsync(
            context,
            reviewerPayload,
            reviewerApproval,
            actor,
            decision,
            decisionClaimToken,
            feedbackDecision,
            detailFeedback,
            feedbackLabel,
            orchestratorRoleId.Value,
            currentDepth + 1,
            cancellationToken);
    }

    /// <summary>
    /// Blocks a stalled reviewer loop without creating work. The original branch, worktree and
    /// approval stay; the decision payload keeps the signature/repeat evidence and the typed
    /// reason, so the Resolve dialog can explain why the supervisor stopped.
    /// </summary>
    private async Task<ReviewDecisionOutcome> BlockStalledAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        ReviewDecisionKind decision,
        Guid decisionClaimToken,
        ReviewFeedbackDecision feedbackDecision,
        string? detailFeedback,
        string feedbackLabel,
        string reason,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;
        var now = time.GetUtcNow();
        var signature = ReviewFeedbackSignature.Shorten(feedbackDecision.Signature);
        var detail = Cap(
            $"The reviewer feedback stopped changing; the task is blocked instead of retried blindly. " +
            $"The split was not applied because {reason}. Signature {signature} repeated " +
            $"{feedbackDecision.SameSignatureRepeat} time(s) across {feedbackDecision.DistinctSignatures} distinct signature(s). " +
            $"The branch {run.BranchName ?? "—"} and worktree {run.WorktreePath ?? "—"} were kept. " +
            $"{feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}",
            StopDetailCapBytes);

        var payload = WithFeedbackEvidence(
            BuildDecisionPayload(
                context,
                reviewerPayload,
                reviewerApproval,
                decision,
                actor,
                feedback: null,
                merged: false,
                mergeCommitSha: null,
                defaultBranch: context.Project.DefaultBranch,
                decidedAt: now),
            feedbackDecision,
            splitGoalTaskId: null) with
        {
            ErrorCode = "ReviewFeedbackStalled",
            Error = Cap(reason, ErrorCapBytes)
        };

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {TaskStopReason.ReviewFeedbackStalled.ToString()},
                        "StopDetail" = {detail},
                        "DecisionClaimToken" = NULL,
                        "DecisionClaimUntil" = NULL
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {run.Id}
                            AND "Runs"."TaskId" = {task.Id}
                            AND "Runs"."Attempt" = {run.Attempt})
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
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the stalled reviewer feedback was being blocked.");
        }

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = "Blocked",
                actor,
                reason = "review.feedback_stalled",
                automatic = true,
                detail,
                stopReason = TaskStopReason.ReviewFeedbackStalled.ToString(),
                reasonCode = feedbackDecision.Reason,
                reviewFeedbackSignature = feedbackDecision.Signature,
                reviewFeedbackRepeat = feedbackDecision.SameSignatureRepeat,
                reviewFeedbackDistinct = feedbackDecision.DistinctSignatures,
                independentBlockers = feedbackDecision.IndependentBlockers,
                runId = run.Id,
                decisionApprovalId = approvalId,
                reviewerVerdict = reviewerPayload.Verdict.ToString()
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            FeedbackStalledEventType,
            new
            {
                taskId = task.Id,
                blocked = true,
                reason = feedbackDecision.Reason,
                errorCode = "ReviewFeedbackStalled",
                error = Cap(reason, ErrorCapBytes),
                reviewFeedbackSignature = feedbackDecision.Signature,
                reviewFeedbackRepeat = feedbackDecision.SameSignatureRepeat,
                reviewFeedbackDistinct = feedbackDecision.DistinctSignatures,
                independentBlockers = feedbackDecision.IndependentBlockers,
                branch = run.BranchName,
                worktreePath = run.WorktreePath,
                decisionApprovalId = approvalId
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogWarning(
            "Review feedback for run {RunId} task {TaskId} stalled ({Reason}, signature {Signature}, repeat {Repeat}); the task is blocked: {Detail}",
            run.Id,
            task.Id,
            feedbackDecision.Reason,
            feedbackDecision.Signature,
            feedbackDecision.SameSignatureRepeat,
            reason);

        return ReviewDecisionOutcome.Success(detail, applied: true);
    }

    /// <summary>
    /// Creates one Ready Orchestrator remediation goal and marks the original task
    /// <see cref="WorkItemStatus.Blocked"/> with <see cref="TaskStopReason.ReviewFeedbackSplit"/>.
    /// The goal and the decision are inserted in the same CAS transaction as the original stop, so
    /// a stale claim cannot create a second goal. The existing delegation lifecycle turns the
    /// goal's plan into Ready child tasks; this method never invents child tasks itself.
    /// </summary>
    private async Task<ReviewDecisionOutcome> SplitAfterReviewAsync(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        Approval reviewerApproval,
        string actor,
        ReviewDecisionKind decision,
        Guid decisionClaimToken,
        ReviewFeedbackDecision feedbackDecision,
        string? detailFeedback,
        string feedbackLabel,
        Guid orchestratorRoleId,
        int splitDepth,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var task = context.Task;
        var now = time.GetUtcNow();
        var goalId = Guid.CreateVersion7();
        var goalTitle = TruncateChars("Split: " + task.Title, 300);
        var goalDescription = BuildSplitGoalDescription(
            context,
            reviewerPayload,
            feedbackDecision,
            splitDepth);
        var goalAcceptance = BuildSplitGoalAcceptance(context);
        var signature = ReviewFeedbackSignature.Shorten(feedbackDecision.Signature);
        var detail = Cap(
            $"The reviewer feedback stopped changing; the task was split into smaller work instead of retried blindly. " +
            $"Signature {signature} repeated {feedbackDecision.SameSignatureRepeat} time(s) across " +
            $"{feedbackDecision.DistinctSignatures} distinct signature(s). Orchestrator goal {goalId:N} " +
            $"('{goalTitle}') was created Ready; its delegation lifecycle creates the child tasks. " +
            $"The original branch {run.BranchName ?? "—"} and worktree {run.WorktreePath ?? "—"} were kept. " +
            $"{feedbackLabel}{Cap(detailFeedback, FeedbackCapBytes)}",
            StopDetailCapBytes);

        var payload = WithFeedbackEvidence(
            BuildDecisionPayload(
                context,
                reviewerPayload,
                reviewerApproval,
                decision,
                actor,
                feedback: null,
                merged: false,
                mergeCommitSha: null,
                defaultBranch: context.Project.DefaultBranch,
                decidedAt: now),
            feedbackDecision,
            goalId);

        var goal = new TaskItem
        {
            Id = goalId,
            ProjectId = task.ProjectId,
            RoleId = orchestratorRoleId,
            Title = goalTitle,
            Description = goalDescription,
            AcceptanceCriteria = goalAcceptance,
            Status = WorkItemStatus.Ready,
            Priority = task.Priority,
            // The split exists to finish the reviewed work, not to recreate it. The goal and its
            // delegated children start at the reviewed branch/commit, exactly like a design
            // handoff; without these fields every child starts at the project default branch.
            BaseBranch = run.BranchName,
            BaseCommit = run.CommitSha,
            Attempts = 0,
            AgentAttempts = 0,
            InfrastructureAttempts = 0,
            MaxAttempts = TaskAttemptBudget.NormalizeMaxAttempts(task.MaxAttempts),
            OwnerAccountId = task.OwnerAccountId,
            CreatedAt = now,
            AvailableAt = now
        };

        var approvalId = Guid.CreateVersion7();
        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {TaskStopReason.ReviewFeedbackSplit.ToString()},
                        "StopDetail" = {detail},
                        "DecisionClaimToken" = NULL,
                        "DecisionClaimUntil" = NULL
                    WHERE "Id" = {task.Id}
                      AND "Status" = {"Review"}
                      AND "Attempts" = {run.Attempt}
                      AND "DecisionClaimToken" = {decisionClaimToken}
                      AND EXISTS (
                          SELECT 1 FROM "Runs"
                          WHERE "Runs"."Id" = {run.Id}
                            AND "Runs"."TaskId" = {task.Id}
                            AND "Runs"."Attempt" = {run.Attempt})
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<bool>(false, false);
                }

                db.TaskItems.Add(goal);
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
                db.RunEvents.Add(events.CreateEvent(
                    run.Id,
                    SplitEventType,
                    new
                    {
                        stage = "goal_created",
                        sourceTaskId = task.Id,
                        goalTaskId = goal.Id,
                        goalTitle = goal.Title,
                        reason = feedbackDecision.Reason,
                        splitDepth,
                        maxSplitDepth = options.Value.ReviewFeedbackMaxSplitDepth,
                        reviewFeedbackSignature = feedbackDecision.Signature,
                        reviewFeedbackRepeat = feedbackDecision.SameSignatureRepeat,
                        reviewFeedbackDistinct = feedbackDecision.DistinctSignatures,
                        independentBlockers = feedbackDecision.IndependentBlockers,
                        reviewerVerdict = reviewerPayload.Verdict.ToString(),
                        reviewerFeedback = reviewerPayload.Feedback,
                        reviewerSummary = reviewerPayload.Summary,
                        reviewerFindings = reviewerPayload.Findings,
                        branch = run.BranchName,
                        worktreePath = run.WorktreePath,
                        commitSha = run.CommitSha,
                        childTaskIds = Array.Empty<Guid>(),
                        decisionApprovalId = approvalId
                    }));

                await db.SaveChangesAsync(ct);
                return new TransactionStep<bool>(true, true);
            },
            cancellationToken);

        if (!applied)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "The task changed while the reviewer feedback split was being applied.");
        }

        await EmitSafeAsync(
            run.Id,
            TransitionedEventType,
            new
            {
                taskId = task.Id,
                from = "Review",
                to = "Blocked",
                actor,
                reason = "review.split",
                automatic = true,
                detail,
                stopReason = TaskStopReason.ReviewFeedbackSplit.ToString(),
                reasonCode = feedbackDecision.Reason,
                reviewFeedbackSignature = feedbackDecision.Signature,
                reviewFeedbackRepeat = feedbackDecision.SameSignatureRepeat,
                reviewFeedbackDistinct = feedbackDecision.DistinctSignatures,
                independentBlockers = feedbackDecision.IndependentBlockers,
                splitGoalTaskId = goal.Id,
                splitGoalTitle = goal.Title,
                splitDepth,
                runId = run.Id,
                decisionApprovalId = approvalId,
                reviewerVerdict = reviewerPayload.Verdict.ToString()
            },
            CancellationToken.None);

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogWarning(
            "Review feedback for run {RunId} task {TaskId} stalled ({Reason}, signature {Signature}, repeat {Repeat}); goal {GoalId} was created at split depth {Depth}.",
            run.Id,
            task.Id,
            feedbackDecision.Reason,
            feedbackDecision.Signature,
            feedbackDecision.SameSignatureRepeat,
            goal.Id,
            splitDepth);

        return ReviewDecisionOutcome.Success(detail, applied: true);
    }

    /// <summary>
    /// Picks the project's first claimable Orchestrator agent's role. The eligibility rules mirror
    /// the queue claim and intake: an expired temporary agent or a stopped boost cannot claim, so
    /// creating a goal for it would leave the split silently stranded.
    /// </summary>
    private async Task<Guid?> LoadOrchestratorRoleIdAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId &&
                agent.Role.Name == "Orchestrator" &&
                (agent.TemporaryUntil == null || agent.TemporaryUntil > now) &&
                (agent.TemporaryBoostId == null ||
                 (agent.TemporaryBoost != null &&
                  agent.TemporaryBoost.Status == TemporaryBoostStatus.Active &&
                  (agent.TemporaryBoost.ExpiresAt == null || agent.TemporaryBoost.ExpiresAt > now) &&
                  (agent.TemporaryBoost.Mode == TemporaryBoostMode.Duration ||
                   agent.TemporaryBoost.Mode == TemporaryBoostMode.Auto))))
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => (Guid?)agent.RoleId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The remediation goal description. It carries the original task, acceptance criteria, the
    /// latest reviewed work location, every reviewer finding and the stall signature, so the
    /// Orchestrator can plan the split without guessing and the child tasks keep the evidence.
    /// </summary>
    private static string BuildSplitGoalDescription(
        ReviewContext context,
        ReviewApprovalPayload reviewerPayload,
        ReviewFeedbackDecision feedbackDecision,
        int splitDepth)
    {
        var task = context.Task;
        var run = context.Run;
        var builder = new StringBuilder(4096);
        builder.AppendLine(ReviewSplitMarker.Build(task.Id, splitDepth, feedbackDecision.Signature));
        builder.AppendLine();
        builder.AppendLine(SplitGoalMarkerHeading);
        builder.AppendLine();
        builder.AppendLine("This goal was created automatically because a reviewer reject/error kept returning the same feedback. The original task is blocked with `ReviewFeedbackSplit`; the work below is evidence for the split, not a new request.");
        builder.AppendLine();
        builder.AppendLine("## Original task");
        builder.AppendLine();
        builder.AppendLine("- Task id: " + task.Id.ToString("N"));
        builder.AppendLine("- Title: " + task.Title);
        builder.AppendLine("- Priority: " + task.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine("- Agent attempts used: " + task.AgentAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of " + task.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine();
        builder.AppendLine("### Description");
        builder.AppendLine();
        builder.AppendLine(Cap(task.Description, 6000));
        builder.AppendLine();
        builder.AppendLine("### Acceptance criteria");
        builder.AppendLine();
        builder.AppendLine(Cap(task.AcceptanceCriteria, 4000));
        builder.AppendLine();
        builder.AppendLine("## Latest reviewed work");
        builder.AppendLine();
        builder.AppendLine("- Run id: " + run.Id.ToString("N"));
        builder.AppendLine("- Run attempt: " + run.Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine("- Commit: " + (run.CommitSha ?? "—"));
        builder.AppendLine("- Branch: " + (run.BranchName ?? "—"));
        builder.AppendLine("- Worktree: " + (run.WorktreePath ?? "—"));
        builder.AppendLine("- Diff stat: " + Cap(run.DiffStat, 2000));
        builder.AppendLine();
        builder.AppendLine("## Reviewer evidence (the feedback that stopped changing)");
        builder.AppendLine();
        builder.AppendLine("- Verdict: " + reviewerPayload.Verdict);
        builder.AppendLine("- Summary: " + Cap(reviewerPayload.Summary, 4000));
        builder.AppendLine("- Feedback: " + Cap(reviewerPayload.Feedback, 4000));
        if (!string.IsNullOrWhiteSpace(reviewerPayload.ErrorCode) ||
            !string.IsNullOrWhiteSpace(reviewerPayload.Error))
        {
            builder.AppendLine("- Typed error: " + Cap(
                (reviewerPayload.ErrorCode ?? string.Empty) +
                (string.IsNullOrWhiteSpace(reviewerPayload.Error) ? string.Empty : " — " + reviewerPayload.Error),
                4000));
        }

        builder.AppendLine("- Feedback signature: " + (feedbackDecision.Signature ?? "—"));
        builder.AppendLine("- Consecutive repeats: " + feedbackDecision.SameSignatureRepeat.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine("- Distinct signatures: " + feedbackDecision.DistinctSignatures.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine("- Split reason: " + feedbackDecision.Reason);
        builder.AppendLine();
        builder.AppendLine("### Findings");
        builder.AppendLine();
        if (reviewerPayload.Findings.Count == 0)
        {
            builder.AppendLine("- No structured findings were recorded; use the summary and feedback above.");
        }
        else
        {
            foreach (var finding in reviewerPayload.Findings)
            {
                builder.AppendLine(
                    $"- [{finding.Severity}] {finding.Location} — {Cap(finding.Message, 1000)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(task.RetryGuidance))
        {
            builder.AppendLine();
            builder.AppendLine("### Human guidance retained on the original task");
            builder.AppendLine();
            builder.AppendLine(Cap(task.RetryGuidance, 2000));
        }

        builder.AppendLine();
        builder.AppendLine("## Planning instruction");
        builder.AppendLine();
        builder.AppendLine("Plan this goal into child tasks that each address one independent reviewer blocker or one clearly separable part of the original acceptance criteria. Reuse the retained branch/worktree above as reference; do not recreate work that is already done. The child tasks together must satisfy the original acceptance criteria. Never merge, push, tag, cancel or edit the original task.");
        return Cap(builder.ToString(), 16000);
    }

    /// <summary>The remediation goal's acceptance criteria carry the original contract forward.</summary>
    private static string BuildSplitGoalAcceptance(ReviewContext context) =>
        Cap(
            "The Orchestrator's child tasks together satisfy the original acceptance criteria and resolve or explicitly answer every reviewer finding.\n\n" +
            "Original acceptance criteria:\n" +
            context.Task.AcceptanceCriteria,
            6000);

    private static string TruncateChars(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..(maxChars - 1)] + "…";

    /// <summary>Prior automatic reviewer signatures, newest first.</summary>
    private sealed record ReviewFeedbackHistory(IReadOnlyList<string> Signatures)
    {
        public int ConsecutiveSameSignature(string? signature)
        {
            if (string.IsNullOrWhiteSpace(signature))
            {
                return 0;
            }

            var count = 0;
            foreach (var prior in Signatures)
            {
                if (!string.Equals(prior, signature, StringComparison.Ordinal))
                {
                    break;
                }

                count++;
            }

            return count;
        }

        public int DistinctSignatureCount(string? signature)
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(signature))
            {
                distinct.Add(signature);
            }

            foreach (var prior in Signatures)
            {
                distinct.Add(prior);
            }

            return Math.Max(1, distinct.Count);
        }
    }

    private async Task ReconcileRunGoalSafeAsync(Guid runId)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
            var taskId = await db.Runs
                .AsNoTracking()
                .Where(run => run.Id == runId)
                .Select(run => (Guid?)run.TaskId)
                .SingleOrDefaultAsync(CancellationToken.None);

            if (taskId is { } id)
            {
                await ReconcileGoalSafeAsync(id);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after the review decision for run {RunId} failed; the supervisor tick retries the same rule.",
                runId);
        }
    }

    private async Task ReconcileGoalSafeAsync(Guid taskId)
    {
        try
        {
            await _goalStatus.ReconcileForTaskAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after review decision on task {TaskId} failed; the supervisor tick retries the same rule.",
                taskId);
        }
    }

    private async Task<ReviewDecisionOutcome> RepeatDecisionAsync(
        ReviewContext context,
        ApprovalSet approvals,
        Approval existingDecision,
        ReviewDecisionKind requested,
        CancellationToken cancellationToken)
    {
        var existingPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(existingDecision.PayloadJson);
        if (existingPayload is null)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                "A decision is already persisted for this run but its payload could not be read; no action was applied.");
        }

        if (existingPayload.Decision != requested)
        {
            return ReviewDecisionOutcome.Failed(
                ReviewDecisionFailure.Conflict,
                $"This run was already {existingPayload.Decision.ToString().ToLowerInvariant()} by {existingPayload.Actor}; a second decision was not applied.");
        }

        var retriedPrune = false;
        if (requested == ReviewDecisionKind.Approve &&
            (!existingPayload.WorktreePruned || !existingPayload.BranchDeleted))
        {
            retriedPrune = true;
            var retry = await PruneAsync(context.Run, context.Project, CancellationToken.None);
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

        var message = !retriedPrune
            ? "The decision was already applied; nothing changed."
            : existingPayload.PruneError is null
                ? "The decision was already applied; the worktree and branch prune completed on retry."
                : "The decision was already applied, but the worktree prune still failed: " + existingPayload.PruneError;

        return ReviewDecisionOutcome.Success(message);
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
            AccountId = ReviewActors.ParseAccountId(actor),
            Feedback = feedback,
            ReviewerVerdict = reviewerPayload?.Verdict,
            ReviewerSummary = reviewerPayload?.Summary,
            ReviewerFeedback = reviewerPayload?.Feedback,
            ReviewerFindings = reviewerPayload?.Findings ?? [],
            ReviewerErrorCode = reviewerPayload?.ErrorCode,
            ReviewerError = reviewerPayload?.Error,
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

        var handle = new WorktreeHandle(
            run.WorktreePath,
            run.BranchName,
            project.DefaultBranch,
            run.WorkerId);

        try
        {
            await worktrees.RemoveAsync(handle, force: false, cancellationToken);
        }
        catch (WorktreeException ex) when (ex.Reason == WorktreeFailureReason.WorktreeNotFound)
        {
            // Already gone, which is the desired end state.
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
            var deleted = await worktrees.DeleteBranchAsync(
                project,
                run.BranchName,
                force: true,
                cancellationToken: cancellationToken,
                workerId: run.WorkerId);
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

    private static async Task<ReviewContext?> LoadContextAsync(
        AtriumDbContext db,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await db.Runs
            .AsNoTracking()
            .Include(row => row.Task)
            .ThenInclude(task => task.Project)
            .Include(row => row.Task)
            .ThenInclude(task => task.AutonomySession)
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

    private static Task<Guid> LatestRunIdAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == taskId)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => row.Id)
            .FirstAsync(cancellationToken);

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

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    /// <summary>
    /// A compact fallback guidance line when a rejecting reviewer returned structured findings but
    /// no free-text feedback or summary. The full findings still travel in the decision payload and
    /// the next builder prompt; this keeps the task's persisted retry detail from collapsing to a
    /// generic "without feedback" message and dropping the actionable evidence.
    /// </summary>
    private static string? DescribeReviewerFindings(IReadOnlyList<ReviewFinding>? findings)
    {
        if (findings is null || findings.Count == 0)
        {
            return null;
        }

        var lines = findings
            .Where(finding => !string.IsNullOrWhiteSpace(finding.Message) ||
                              !string.IsNullOrWhiteSpace(finding.Location))
            .Take(5)
            .Select(finding =>
            {
                var location = string.IsNullOrWhiteSpace(finding.Location)
                    ? "(no location)"
                    : finding.Location.Trim();
                var message = finding.Message?.Trim() ?? string.Empty;
                return message.Length == 0
                    ? $"[{finding.Severity}] {location}"
                    : $"[{finding.Severity}] {location} — {message}";
            })
            .ToList();
        if (lines.Count == 0)
        {
            return null;
        }

        if (findings.Count > 5)
        {
            lines.Add($"…and {findings.Count - 5} more finding(s)");
        }

        return string.Join("; ", lines);
    }

    private sealed record ReviewContext(Run Run)
    {
        public TaskItem Task => Run.Task;

        public Project Project => Run.Task.Project;

        public AutonomySession? AutonomySession => Run.Task.AutonomySession;
    }

    private sealed record ApprovalSet(Approval? Review, Approval? Decision);

    /// <summary>A verified integration tip and when its event was recorded.</summary>
    private sealed record RecordedIntegration(string CommitSha, DateTimeOffset RecordedAt);

    /// <summary>
    /// The default-branch head for this attempt, or why a worker-owned head could not be read.
    /// A failure is only set for a worker-backed project; a server-local miss keeps the legacy
    /// skip-guard behaviour.
    /// </summary>
    private sealed record DefaultBranchHeadRead(string? Head, string? Failure);

    private sealed record MergeResolution(
        WorktreeMergeResult Merge,
        int IntegrationAttempts,
        bool IntegrationRecovered,
        string? IntegrationCommitSha,
        string? IntegrationDetail);

    private sealed record IntegrationRecovery(
        bool Recovered,
        WorktreeMergeResult? Merge,
        int Attempts,
        string? IntegrationCommitSha,
        string? Detail,
        bool VerifyFailed = false)
    {
        public static IntegrationRecovery Success(
            WorktreeMergeResult merge,
            int attempts,
            string integrationCommitSha,
            string? detail) =>
            new(true, merge, attempts, integrationCommitSha, detail);

        public static IntegrationRecovery Unresolved(
            int attempts,
            string detail,
            bool verifyFailed = false) =>
            new(false, null, attempts, null, detail, verifyFailed);
    }

    private sealed record PruneOutcome(bool WorktreePruned, bool BranchDeleted, string? Error);

    /// <summary>
    /// Either an applied repair/rejection outcome or the reason the caller must block. A null
    /// outcome with a block detail means the limits were reached and the normal block path runs.
    /// </summary>
    private sealed record AutoRepairExecution(
        ReviewDecisionOutcome? Outcome,
        string? BlockDetail)
    {
        public static AutoRepairExecution Blocked(string reason) => new(null, reason);
    }

    private sealed record TransactionStep<T>(bool Commit, T Value);
}
