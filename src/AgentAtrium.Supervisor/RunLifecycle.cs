using System.Text;
using AgentAtrium.Core.Delegation;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Applies one <see cref="RunOutcome"/> to the task and agent lifecycle after the executor has
/// persisted the run.
/// </summary>
/// <remarks>
/// <para>
/// The executor owns the run row, the successful <see cref="WorkItemStatus.Running"/> ->
/// <see cref="WorkItemStatus.Review"/> transaction and the live <see cref="AgentState.Working"/>
/// start state. This class owns everything after that on a normal completion: leaving the task in
/// Review for the M3 reviewer gate (the default), the explicit legacy auto-complete policy, failure
/// retry/block, the terminal agent state and cost, and the transition evidence. A run that ends
/// leaves its agent <see cref="AgentState.Idle"/> whether the task completed, retried or blocked:
/// the blocked task, not the agent, carries the stop reason. Lease recovery writes the same Idle
/// state when a crash left the run terminal but the lifecycle never ran. This class never changes
/// the executor, the queue schema or the run row.
/// </para>
/// <para>
/// Every durable decision is guarded first: a successful task completes only while it is still
/// <see cref="WorkItemStatus.Review"/>, and a failed task is requeued or blocked only while the
/// queue still owns the exact lease (<see cref="ITaskQueue.RequeueAsync"/> /
/// <see cref="ITaskQueue.BlockAsync"/>). The agent is updated only after that guard matched, so
/// applying the same outcome twice never double-adds cost or moves an agent that recovery already
/// handled.
/// </para>
/// <para>
/// The transition evidence is one best-effort <c>RunEvent</c> (<c>task.transitioned</c>, or
/// <c>review.pending</c> while <see cref="SupervisorOptions.AutoCompleteReview"/> is disabled).
/// The task row plus the run event are the evidence; the reviewer verdict and the human decision
/// are stored on <c>Approval</c> rows by the review gate and the review service.
/// <c>AutoCompleteReview</c> defaults to false in M3 and is an explicit legacy/emergency policy.
/// </para>
/// <para>
/// All database access uses <see cref="IDbContextFactory{TContext}"/> and short-lived contexts.
/// The lifecycle is transient and holds no mutable state between calls.
/// </para>
/// </remarks>
public sealed class RunLifecycle(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    IRunEventSink events,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<RunLifecycle> logger,
    IGoalStatusReconciler? goalStatus = null,
    BudgetReservationStore? budgets = null) : IRunLifecycle
{
    /// <summary>
    /// The one parent-goal projection. A test that constructs the lifecycle directly still gets
    /// the real rule; production injects the registered singleton.
    /// </summary>
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    /// <summary>Event emitted for every applied task transition.</summary>
    public const string TransitionedEventType = "task.transitioned";

    /// <summary>Event emitted when a successful run stays in Review because the temporary M2 auto-complete is disabled.</summary>
    public const string ReviewPendingEventType = "review.pending";

    /// <summary>The actor recorded in transition evidence.</summary>
    public const string SupervisorActor = "supervisor";

    /// <summary>Task stop details are capped like run feedback (4 KB).</summary>
    internal const int StopDetailCapBytes = 4 * 1024;

    private readonly BudgetReservationStore _budgets =
        budgets ?? new BudgetReservationStore(factory, options, time);

    /// <summary>
    /// Applies <paramref name="outcome"/> to <paramref name="claim"/>'s task and the run's agent.
    /// The returned result describes what was written; the method never throws for a stale claim
    /// or a task that another writer already moved.
    /// </summary>
    public async Task<RunLifecycleResult> ApplyAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(claim);

        var result = await ApplyCoreAsync(outcome, claim, cancellationToken);

        // A child that just reached Done, Ready or Blocked can change what its parent goal may
        // display. The reconciliation runs after the guarded transition and is a no-op when the
        // parent already agrees (or the task has no parent). A failure here never undoes the task
        // transition; the supervisor tick repeats the same idempotent rule.
        if (result.Action != RunLifecycleAction.NoOp)
        {
            await ReconcileGoalSafeAsync(claim.TaskId);
        }

        return result;
    }

    private async Task<RunLifecycleResult> ApplyCoreAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        // A terminal run's task transition and the S23 reservation release are not optional. A
        // graceful shutdown cancels the caller token at the moment this method is entered, so a
        // cancelled token must never skip the requeue/block that keeps the task from staying
        // Running until lease recovery. Run-less failures are terminal decisions too. Only a
        // non-terminal live outcome (Starting/Running/WaitingForApproval) is a no-op and keeps the
        // caller token.
        var writeToken =
            outcome.Status is null
                or RunStatus.Succeeded
                or RunStatus.Failed
                or RunStatus.TimedOut
                or RunStatus.Cancelled
                ? CancellationToken.None
                : cancellationToken;

        // The executor persists the terminal status and cost before it returns. Releasing the
        // builder reservation here - before any task transition - means a concurrent gate can
        // never double count the estimate and the terminal cost. A run-less budget block has no
        // cost, so its reservation is released too.
        if (outcome.Status is null
            or RunStatus.Succeeded
            or RunStatus.Failed
            or RunStatus.TimedOut
            or RunStatus.Cancelled)
        {
            await ReleaseBudgetReservationAsync(claim, writeToken);
        }

        if (outcome.Succeeded)
        {
            if (outcome.AuditCompleted)
            {
                return await CompleteAuditAsync(outcome, claim, writeToken);
            }

            return outcome.CompletesTask
                ? await CompleteDelegationAsync(outcome, claim, writeToken)
                : await ApplySuccessAsync(outcome, claim, writeToken);
        }

        if (outcome.Status is RunStatus.Failed or RunStatus.TimedOut or RunStatus.Cancelled)
        {
            return await ApplyFailureAsync(outcome, claim, writeToken);
        }

        if (outcome.Status is not null)
        {
            // Starting, Running and WaitingForApproval are not terminal decisions. A caller that
            // applies a live outcome has a bug; do not invent a task change for it.
            logger.LogWarning(
                "Run outcome for task {TaskId} attempt {Attempt} has non-terminal status {Status}; nothing was applied.",
                claim.TaskId,
                claim.Attempt,
                outcome.Status);

            return NoOp(
                $"Run status {outcome.Status} is not terminal; the task was not changed.",
                outcome.RunId);
        }

        return outcome.FailureReason switch
        {
            RunFailureReason.ActiveRunExists => await ApplyActiveRunExistsAsync(outcome, claim, writeToken),
            RunFailureReason.AgentMissing or
                RunFailureReason.ProjectMissing or
                RunFailureReason.PromptFailed => await ApplyFailureAsync(outcome, claim, writeToken),
            RunFailureReason.LeaseLost or RunFailureReason.LeaseExpired =>
                // A run-less lease failure is still a normal failure decision. The queue guard
                // decides whether this claim may still move the task; recovery usually won.
                await ApplyFailureAsync(outcome, claim, writeToken),
            RunFailureReason.Infrastructure =>
                // A shutdown before the run row existed has no terminal row to fail; the task is
                // still ours and is requeued on the infrastructure budget. A normal run-less
                // infrastructure outcome is treated the same way for the same reason.
                await ApplyInfrastructureFailureAsync(outcome, claim, writeToken),
            RunFailureReason.VerifyFailed =>
                // The executor returns VerifyFailed without a run when Project.VerifyCommand is
                // missing. Retrying is bounded by the attempt budget; a human fixes the setting.
                await ApplyFailureAsync(outcome, claim, writeToken),
            RunFailureReason.BudgetExhausted =>
                // A budget stop may arrive without a run (the supervisor blocks before starting
                // one) or from a run the executor failed mid-flight. Both block the task.
                await ApplyFailureAsync(outcome, claim, writeToken),
            _ => NoOpWithLog(
                claim,
                outcome,
                $"A run-less outcome with reason {outcome.FailureReason} has no task decision; the lease recovery owns the task.")
        };
    }

    /// <summary>
    /// Plans a task transition through the shared <see cref="TaskStateMachine"/>. An illegal pair
    /// throws before anything is written, so the lifecycle can never invent a transition.
    /// </summary>
    public static WorkItemStatus PlanTransition(WorkItemStatus from, WorkItemStatus to) =>
        TaskStateMachine.Transition(from, to);

    private async Task<RunLifecycleResult> ApplySuccessAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        return options.Value.AutoCompleteReview
            ? await CompleteReviewAsync(outcome, claim, cancellationToken)
            : await LeaveReviewPendingAsync(outcome, claim, cancellationToken);
    }

    /// <summary>
    /// Legacy/emergency policy: a verified run is the review. The conditional Review -> Done
    /// update and the agent cost update commit in one transaction, so a second application sees a
    /// non-Review task and writes nothing. The update is also guarded by the claim attempt and by
    /// the absence of a newer run: a delayed application for attempt N cannot complete a task that
    /// a newer attempt N+1 left in Review, and its run's cost and evidence are not applied. The
    /// transaction runs through the provider execution strategy because production enables Npgsql
    /// retries; a plain user transaction would throw. The default M3 path is
    /// <see cref="LeaveReviewPendingAsync"/> plus the reviewer gate.
    /// </summary>
    private async Task<RunLifecycleResult> CompleteReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Review;
        var to = PlanTransition(from, WorkItemStatus.Done);
        var fromName = from.ToString();
        var toName = to.ToString();
        var detail = $"Run {outcome.RunId} succeeded; the task moved Review -> Done under the temporary M2 auto-complete policy.";

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {toName},
                        "CompletedAt" = {now},
                        "ClaimedAgentId" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {fromName}
                      AND "Attempts" = {claim.Attempt}
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "Runs"
                          WHERE "Runs"."TaskId" = "TaskItems"."Id"
                            AND "Runs"."Attempt" > {claim.Attempt}
                      )
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<ReviewCompletion>(
                        false,
                        new ReviewCompletion(false, null, 0));
                }

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<ReviewCompletion>(
                    true,
                    new ReviewCompletion(true, run, agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);

            logger.LogInformation(
                "Task {TaskId} was {Status} instead of Review at claim attempt {Attempt} when run {RunId} succeeded; the success was already applied, reviewed, or belongs to a stale attempt. This application did not add agent cost.",
                claim.TaskId,
                current?.ToString() ?? "missing",
                claim.Attempt,
                outcome.RunId);

            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"} and does not match Review at claim attempt {claim.Attempt}; the success was already applied, reviewed, or belongs to a stale attempt (this application added no cost).",
                outcome.RunId);
        }

        var run = completion.Run;
        var agentRows = completion.AgentRows;

        if (run is null)
        {
            logger.LogWarning(
                "Run {RunId} for task {TaskId} no longer exists; the task moved Review -> Done but no agent cost was recorded.",
                outcome.RunId,
                claim.TaskId);
        }
        else if (agentRows != 1)
        {
            logger.LogWarning(
                "Agent {AgentId} for run {RunId} no longer exists; the task moved Review -> Done but no agent state or cost was recorded.",
                run.AgentInstanceId,
                outcome.RunId);
        }

        var costAdded = agentRows == 1 && run is not null ? run.CostUsd : 0m;

        logger.LogInformation(
            "Run {RunId} for task {TaskId} completed the review; task is Done and agent cost added: {CostUsd}.",
            outcome.RunId,
            claim.TaskId,
            costAdded);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "Succeeded",
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                completedAt = now,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                commitSha = outcome.CommitSha
            },
            CancellationToken.None);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Completed,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = agentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// Completes a succeeded read-only audit: the task moves Running -> Done under the exact claim,
    /// the run cost is added to its agent and the transition is recorded. There is deliberately no
    /// Review, no reviewer, no review.pending marker and no merge. A missing report row was already
    /// rejected by the executor, so this method never invents an audit result.
    /// </summary>
    private async Task<RunLifecycleResult> CompleteAuditAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        // Audit completion is a dedicated read-only step, not a normal code-review transition.
        // TaskStateMachine.CompleteAudit rejects every source except Running and returns Done.
        var to = TaskStateMachine.CompleteAudit(from);
        var fromName = from.ToString();
        var toName = to.ToString();
        var detail = $"Read-only audit run {outcome.RunId} succeeded; the audit task moved {fromName} -> {toName} without a reviewer, merge or project change.";

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {toName},
                        "CompletedAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {fromName}
                      AND "Kind" = {TaskKind.Audit.ToString()}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {now}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<ReviewCompletion>(
                        false,
                        new ReviewCompletion(false, null, 0));
                }

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<ReviewCompletion>(
                    true,
                    new ReviewCompletion(true, run, agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);
            logger.LogInformation(
                "Task {TaskId} was {Status} instead of the claimed Running audit when run {RunId} succeeded; the audit completion was already applied or the claim was lost.",
                claim.TaskId,
                current?.ToString() ?? "missing",
                outcome.RunId);

            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"}, not the claimed Running audit; the completion was already applied or the claim was lost.",
                outcome.RunId);
        }

        var run = completion.Run;
        var costAdded = run is not null && completion.AgentRows == 1 ? run.CostUsd : 0m;

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "AuditCompleted",
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                completedAt = now,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                audit = true
            },
            CancellationToken.None);

        logger.LogInformation(
            "Read-only audit run {RunId} completed task {TaskId}; agent cost added: {CostUsd}. No reviewer or merge ran.",
            outcome.RunId,
            claim.TaskId,
            costAdded);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.AuditCompleted,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = completion.AgentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// Opens a delegated orchestrator goal: the goal moves Running -> Backlog (the derived parent
    /// status while its new children are open), the validated child tasks are inserted and the
    /// orchestrator's run cost is added to its agent. All three writes commit in one lease-guarded
    /// transaction, so a stale claim cannot create children. The last child Done/Cancelled is what
    /// reconciles the goal to Done with CompletedAt.
    /// </summary>
    private async Task<RunLifecycleResult> CompleteDelegationAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        // Delegated children are created Ready, so the goal is still open. This is the derived
        // parent projection, not a manual transition, so it bypasses the TaskStateMachine.
        var to = ParentGoalStatusRule.Derive([WorkItemStatus.Ready]) ?? WorkItemStatus.Backlog;
        var fromName = from.ToString();
        var toName = to.ToString();
        DateTimeOffset? completedAt = to == WorkItemStatus.Done ? now : null;
        var specs = outcome.DelegatedTasks ?? [];
        if (outcome.DelegationDisposition != DelegationDisposition.Work)
        {
            return await CompleteNonWorkDelegationAsync(
                outcome,
                claim,
                outcome.DelegationDisposition,
                cancellationToken);
        }

        // A terminal autonomy session is a closed envelope. A plan that would reassign the goal
        // or create children must not run, because the next claim would start a new run outside
        // the session. Refuse before any write and block the goal for a human instead.
        if (claim.Task.AutonomySessionId is { } terminalSessionId && specs.Count > 0)
        {
            var sessionStatus = await ReadAutonomySessionStatusAsync(
                terminalSessionId,
                cancellationToken);
            if (sessionStatus is { } status &&
                !AutonomySessionStateMachine.AcceptsNewWork(status))
            {
                return await BlockEndedAutonomySessionAsync(
                    outcome,
                    claim,
                    terminalSessionId,
                    status,
                    specs.Count,
                    cancellationToken);
            }
        }

        // An autonomy proposal is exactly one small improvement. A multi-task plan is not a
        // proposal we can review safely, so reject it before any child is created. This guard is
        // in the lifecycle, not the prompt, so a model cannot bypass it.
        if (claim.Task.AutonomySessionId is { } autonomySessionId && specs.Count != 1)
        {
            return await RejectAutonomyMultiTaskAsync(
                outcome,
                claim,
                autonomySessionId,
                specs.Count,
                cancellationToken);
        }

        if (specs.Count == 1)
        {
            return await ReassignGoalAsync(outcome, claim, specs[0], cancellationToken);
        }

        var detail = $"Orchestrator run {outcome.RunId} delegated {specs.Count} task(s); the goal moved {fromName} -> {toName}.";

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {toName},
                        "CompletedAt" = {completedAt},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {fromName}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {now}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<DelegationCompletion>(
                        false,
                        new DelegationCompletion(false, null, [], 0));
                }

                var children = specs
                    .Select(spec => new TaskItem
                    {
                        ProjectId = claim.ProjectId,
                        ParentTaskId = claim.TaskId,
                        RoleId = spec.RoleId,
                        Title = spec.Title,
                        Description = spec.Description,
                        AcceptanceCriteria = spec.AcceptanceCriteria,
                        // Delegated work inherits the goal's reviewed base, so a split child
                        // continues from the retained branch/commit instead of the default branch.
                        BaseBranch = claim.Task.BaseBranch,
                        BaseCommit = claim.Task.BaseCommit,
                        Status = WorkItemStatus.Ready,
                        Priority = spec.Priority,
                        Attempts = 0,
                        MaxAttempts = spec.MaxAttempts,
                        CreatedAt = now,
                        AvailableAt = now
                    })
                    .ToArray();

                db.TaskItems.AddRange(children);
                await db.SaveChangesAsync(ct);

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<DelegationCompletion>(
                    true,
                    new DelegationCompletion(
                        true,
                        run,
                        children.Select(child => child.Id).ToArray(),
                        agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);
            logger.LogInformation(
                "Task {TaskId} was {Status} instead of Running when orchestrator run {RunId} delegated; no child task was created.",
                claim.TaskId,
                current?.ToString() ?? "missing",
                outcome.RunId);

            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"}, not Running; the delegation was already applied or the claim was lost.",
                outcome.RunId);
        }

        var run = completion.Run;
        var costAdded = run is not null && completion.AgentRows == 1 ? run.CostUsd : 0m;

        await EmitSafeAsync(
            outcome.RunId,
            "task.delegated",
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "Delegated",
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                summary = outcome.Summary,
                delegatedTaskIds = completion.ChildTaskIds,
                delegatedCount = completion.ChildTaskIds.Length
            },
            CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "Delegated",
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                completedAt = completedAt,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                delegatedTaskIds = completion.ChildTaskIds
            },
            CancellationToken.None);

        // A split remediation goal carries the source task and stall signature in its description.
        // The children did not exist when the original task.split event was written, so this second
        // event links them: same source/goal ids, now with the delegated child ids. The normal
        // task.delegated event remains the per-goal evidence.
        if (ReviewSplitMarker.TryParse(claim.Task.Description, out var splitMarker))
        {
            await EmitSafeAsync(
                outcome.RunId,
                "task.split",
                new
                {
                    stage = "children_created",
                    sourceTaskId = splitMarker.SourceTaskId,
                    goalTaskId = claim.TaskId,
                    childTaskIds = completion.ChildTaskIds,
                    childCount = completion.ChildTaskIds.Length,
                    splitDepth = splitMarker.Depth,
                    reviewFeedbackSignature = splitMarker.Signature,
                    reason = "review.split.children",
                    actor = SupervisorActor,
                    detail,
                    runId = outcome.RunId,
                    agentId = run?.AgentInstanceId,
                    costUsd = costAdded
                },
                CancellationToken.None);
        }

        logger.LogInformation(
            "Orchestrator run {RunId} for goal {TaskId} completed with {Count} delegated task(s); agent cost added: {CostUsd}.",
            outcome.RunId,
            claim.TaskId,
            completion.ChildTaskIds.Length,
            costAdded);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Delegated,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = completion.AgentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// Closes a goal that the orchestrator decided needs no work. The goal is still lease-guarded:
    /// a stale claim cannot close a task that a human or another run already moved.
    /// </summary>
    private async Task<RunLifecycleResult> CompleteNonWorkDelegationAsync(
        RunOutcome outcome,
        TaskClaim claim,
        DelegationDisposition disposition,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        var fromName = from.ToString();
        var (to, stopReason, reason, label) = disposition switch
        {
            DelegationDisposition.AlreadyDone => (
                WorkItemStatus.Done,
                (TaskStopReason?)null,
                "AlreadyDone",
                "already done"),
            DelegationDisposition.Duplicate => (
                WorkItemStatus.Cancelled,
                TaskStopReason.Cancelled,
                "Duplicate",
                "a duplicate"),
            _ => (
                WorkItemStatus.Blocked,
                TaskStopReason.HumanBlocked,
                "OrchestrationBlocked",
                "blocked")
        };

        var toName = to.ToString();
        var evidence = outcome.DelegationEvidence ?? string.Empty;
        var summary = outcome.Summary ?? string.Empty;
        var detail = $"Orchestrator run {outcome.RunId} closed the goal as {label}; the goal moved {fromName} -> {toName}.";
        if (evidence.Length > 0)
        {
            detail += " Evidence: " + evidence;
        }

        if (detail.Length > 4000)
        {
            detail = detail[..4000];
        }

        var stopReasonName = stopReason?.ToString();
        DateTimeOffset? completedAt = to == WorkItemStatus.Blocked ? null : now;

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {toName},
                        "CompletedAt" = {completedAt},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StopReason" = {stopReasonName},
                        "StopDetail" = {detail}
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {fromName}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {now}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<DelegationCompletion>(
                        false,
                        new DelegationCompletion(false, null, [], 0));
                }

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<DelegationCompletion>(
                    true,
                    new DelegationCompletion(true, run, [], agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);
            logger.LogInformation(
                "Task {TaskId} was {Status} instead of Running when orchestrator run {RunId} closed it as {Disposition}; no further write was made.",
                claim.TaskId,
                current?.ToString() ?? "missing",
                outcome.RunId,
                disposition);

            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"}, not Running; the orchestration decision was already applied or the claim was lost.",
                outcome.RunId);
        }

        var run = completion.Run;
        var costAdded = run is not null && completion.AgentRows == 1 ? run.CostUsd : 0m;

        await EmitSafeAsync(
            outcome.RunId,
            "task.delegated",
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason,
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                summary,
                disposition = disposition.ToString(),
                evidence,
                delegatedTaskIds = Array.Empty<Guid>(),
                delegatedCount = 0
            },
            CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason,
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                completedAt = completedAt,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                disposition = disposition.ToString(),
                evidence,
                delegatedTaskIds = Array.Empty<Guid>()
            },
            CancellationToken.None);

        logger.LogInformation(
            "Orchestrator run {RunId} closed goal {TaskId} as {Disposition}; agent cost added: {CostUsd}.",
            outcome.RunId,
            claim.TaskId,
            disposition,
            costAdded);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Delegated,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = completion.AgentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// Blocks a plan that would create or requeue work under an autonomy session that has already
    /// ended. The task becomes <see cref="WorkItemStatus.Blocked"/> with a typed
    /// <see cref="TaskStopReason.AutonomySessionEnded"/> instead of Ready, so the supervisor
    /// cannot claim it outside the session. The session row is never changed: its terminal status
    /// and audit fields remain the durable record of why the work is refused. The run cost is still
    /// recorded because the orchestrator run did happen.
    /// </summary>
    private async Task<RunLifecycleResult> BlockEndedAutonomySessionAsync(
        RunOutcome outcome,
        TaskClaim claim,
        Guid autonomySessionId,
        AutonomySessionStatus sessionStatus,
        int plannedTaskCount,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        var to = PlanTransition(from, WorkItemStatus.Blocked);
        var stopReason = TaskStopReason.AutonomySessionEnded;
        var detail = CapText(
            $"Orchestrator run {outcome.RunId} planned {plannedTaskCount} task(s) for autonomy session {autonomySessionId:N}, but the session is already {sessionStatus}. A stopped session must not create new runs, so the goal is blocked for a human and no task was reassigned or created.",
            StopDetailCapBytes);

        var applied = await queue.BlockAsync(claim, stopReason, detail, cancellationToken);
        if (!applied)
        {
            return await GuardRejected(outcome, claim, "block");
        }

        var run = await LoadRunAsync(outcome.RunId, cancellationToken);
        var agent = await UpdateAgentForFailureAsync(run, AgentState.Idle, now, CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = from.ToString(),
                to = to.ToString(),
                actor = SupervisorActor,
                reason = "AutonomySessionEnded",
                stopReason = stopReason.ToString(),
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                autonomySessionId,
                autonomySessionStatus = sessionStatus.ToString(),
                autonomyProposalId = claim.Task.AutonomyProposalId,
                requestedTaskCount = plannedTaskCount,
                agentId = run?.AgentInstanceId,
                costUsd = agent.CostAddedUsd
            },
            CancellationToken.None);

        logger.LogWarning(
            "Orchestrator run {RunId} for autonomy goal {TaskId} planned {TaskCount} task(s) but session {SessionId} is already {Status}; the goal is blocked and no new work was created.",
            outcome.RunId,
            claim.TaskId,
            plannedTaskCount,
            autonomySessionId,
            sessionStatus);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Blocked,
            FromStatus = from,
            ToStatus = to,
            StopReason = stopReason,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = agent.Updated,
            CostAddedUsd = agent.CostAddedUsd
        };
    }

    /// <summary>Reads the durable status of one autonomy session without tracking it.</summary>
    private async Task<AutonomySessionStatus?> ReadAutonomySessionStatusAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.AutonomySessions
            .AsNoTracking()
            .Where(row => row.Id == sessionId)
            .Select(row => (AutonomySessionStatus?)row.Status)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Rejects a multi-task plan for an autonomy goal. The goal blocks, the proposal is rejected
    /// and the session fails with a typed reason; no child task is created. The orchestrator's run
    /// cost is still recorded because the run did happen.
    /// </summary>
    private async Task<RunLifecycleResult> RejectAutonomyMultiTaskAsync(
        RunOutcome outcome,
        TaskClaim claim,
        Guid autonomySessionId,
        int taskCount,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        var to = PlanTransition(from, WorkItemStatus.Blocked);
        var fromName = from.ToString();
        var toName = to.ToString();
        var stopReason = TaskStopReason.AutonomyMultiTaskRejected;
        var detail = taskCount == 0
            ? $"Orchestrator run {outcome.RunId} returned no task for autonomy session {autonomySessionId:N}; the proposal was rejected."
            : $"Orchestrator run {outcome.RunId} returned {taskCount} tasks for autonomy session {autonomySessionId:N}; an autonomy proposal must be exactly one task. The proposal was rejected and no child task was created.";

        if (detail.Length > StopDetailCapBytes)
        {
            detail = detail[..StopDetailCapBytes];
        }

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {toName},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StopReason" = {stopReason.ToString()},
                        "StopDetail" = {detail}
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {fromName}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {now}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<DelegationCompletion>(
                        false,
                        new DelegationCompletion(false, null, [], 0));
                }

                if (claim.Task.AutonomyProposalId is { } proposalId)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE "AutonomyProposals"
                        SET "Status" = {AutonomyProposalStatus.Rejected.ToString()},
                            "DecidedAt" = {now}
                        WHERE "Id" = {proposalId}
                          AND "SessionId" = {autonomySessionId}
                          AND "Status" IN ('Draft', 'Submitted')
                        """,
                        ct);
                }

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "AutonomySessions"
                    SET "Status" = {AutonomySessionStatus.Failed.ToString()},
                        "StopReason" = {AutonomyStopReason.MultiTaskProposalRejected.ToString()},
                        "EndedAt" = {now},
                        "Error" = {detail}
                    WHERE "Id" = {autonomySessionId}
                      AND "Status" IN ('Planned', 'Running', 'WaitingForDecision')
                    """,
                    ct);

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<DelegationCompletion>(
                    true,
                    new DelegationCompletion(true, run, [], agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);
            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"}, not Running; the multi-task rejection was already applied or the claim was lost.",
                outcome.RunId);
        }

        var run = completion.Run;
        var costAdded = run is not null && completion.AgentRows == 1 ? run.CostUsd : 0m;

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "AutonomyMultiTaskRejected",
                stopReason = stopReason.ToString(),
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                autonomySessionId,
                autonomyProposalId = claim.Task.AutonomyProposalId,
                requestedTaskCount = taskCount,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded
            },
            CancellationToken.None);

        logger.LogWarning(
            "Orchestrator run {RunId} for autonomy goal {TaskId} requested {TaskCount} tasks; the proposal was rejected and no child was created.",
            outcome.RunId,
            claim.TaskId,
            taskCount);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Blocked,
            FromStatus = from,
            ToStatus = to,
            StopReason = stopReason,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = completion.AgentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// A one-task plan means the goal is the task. Reassign the existing row to the specialist,
    /// clear its lease and return it to Ready; the next run uses the same worktree and branch, so
    /// no child task and no extra goal are created.
    /// </summary>
    private async Task<RunLifecycleResult> ReassignGoalAsync(
        RunOutcome outcome,
        TaskClaim claim,
        DelegatedTaskSpec spec,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var from = WorkItemStatus.Running;
        var to = WorkItemStatus.Ready;
        var fromName = from.ToString();
        var toName = to.ToString();
        var ready = toName;
        var running = fromName;
        var maxAttempts = claim.Attempt + spec.MaxAttempts;
        var detail = $"Orchestrator run {outcome.RunId} assigned the goal to {spec.RoleName}; the goal moved {fromName} -> {toName} as the specialist task.";

        // Reassignment replaces the description with the specialist plan. Keep the machine-readable
        // split marker at the front so a later rejection still knows the split depth instead of
        // starting a fresh, unbounded chain.
        var reassignedDescription = spec.Description;
        if (ReviewSplitMarker.TryParse(claim.Task.Description, out var splitMarker))
        {
            reassignedDescription =
                ReviewSplitMarker.Build(splitMarker.SourceTaskId, splitMarker.Depth, splitMarker.Signature) +
                "\n\n" +
                reassignedDescription;
        }

        var completion = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {ready},
                        "RoleId" = {spec.RoleId},
                        "Title" = {spec.Title},
                        "Description" = {reassignedDescription},
                        "AcceptanceCriteria" = {spec.AcceptanceCriteria},
                        "Priority" = {spec.Priority},
                        "MaxAttempts" = {maxAttempts},
                        "Attempts" = {claim.Attempt},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {running}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {now}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    return new TransactionStep<DelegationCompletion>(
                        false,
                        new DelegationCompletion(false, null, [], 0));
                }

                var run = outcome.RunId is { } completedRunId
                    ? await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == completedRunId, ct)
                    : null;

                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                return new TransactionStep<DelegationCompletion>(
                    true,
                    new DelegationCompletion(true, run, [], agentRows));
            },
            cancellationToken);

        if (!completion.Applied)
        {
            var current = await ReadTaskStatusAsync(claim.TaskId, CancellationToken.None);
            return NoOp(
                $"Task {claim.TaskId} is {current?.ToString() ?? "missing"}, not Running; the one-task assignment was already applied or the claim was lost.",
                outcome.RunId);
        }

        var run = completion.Run;
        var costAdded = run is not null && completion.AgentRows == 1 ? run.CostUsd : 0m;

        await EmitSafeAsync(
            outcome.RunId,
            "task.reassigned",
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                role = spec.RoleName,
                title = spec.Title,
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                autonomySessionId = claim.Task.AutonomySessionId,
                autonomyProposalId = claim.Task.AutonomyProposalId,
                workScope = claim.Task.WorkScope,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded,
                summary = outcome.Summary
            },
            CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = fromName,
                to = toName,
                actor = SupervisorActor,
                reason = "Reassigned",
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                completedAt = now,
                autonomySessionId = claim.Task.AutonomySessionId,
                autonomyProposalId = claim.Task.AutonomyProposalId,
                workScope = claim.Task.WorkScope,
                agentId = run?.AgentInstanceId,
                costUsd = costAdded
            },
            CancellationToken.None);

        logger.LogInformation(
            "Orchestrator run {RunId} reassigned goal {TaskId} to {Role}; one specialist task, no child created.",
            outcome.RunId,
            claim.TaskId,
            spec.RoleName);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Reassigned,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = completion.AgentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    private sealed record DelegationCompletion(
        bool Applied,
        Run? Run,
        Guid[] ChildTaskIds,
        int AgentRows);

    /// <summary>
    /// Leaves a successful task in Review for the M3 reviewer gate. The durable marker is the
    /// <c>review.pending</c> event for the run: a second application finds it and does not add the
    /// cost again. The advisory lock, marker check, agent update and marker insert run in one
    /// execution-strategy transaction, so the marker and the cost commit or roll back together.
    /// </summary>
    private async Task<RunLifecycleResult> LeaveReviewPendingAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var review = WorkItemStatus.Review;
        var reviewName = review.ToString();

        if (outcome.RunId is not { } runId)
        {
            logger.LogWarning(
                "Task {TaskId} attempt {Attempt} succeeded without a run id; the task stays in Review and no agent cost can be applied.",
                claim.TaskId,
                claim.Attempt);

            return new RunLifecycleResult
            {
                Action = RunLifecycleAction.ReviewPending,
                FromStatus = review,
                ToStatus = review,
                Detail = "A successful outcome without a run id cannot update the agent; the task stays in Review.",
                AgentUpdated = false
            };
        }

        var detail = $"Run {runId} succeeded; Supervisor:AutoCompleteReview is disabled, so the task stays in Review for the M3 reviewer gate.";

        var pending = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var current = await ReadTaskStatusAsync(db, claim.TaskId, ct);
                if (current != review)
                {
                    return new TransactionStep<ReviewPendingCompletion>(
                        false,
                        new ReviewPendingCompletion(ReviewPendingKind.NotReview, current, null, 0));
                }

                // Serialize concurrent applications of the same run. The marker is inserted through
                // this same context and transaction; the transaction-scoped advisory lock makes a
                // second applier wait until this transaction commits, then its marker check sees
                // the committed marker and returns NoOp instead of adding the cost again.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtext({runId.ToString()}), 0)",
                    ct);

                var alreadyApplied = await db.RunEvents
                    .AsNoTracking()
                    .AnyAsync(
                        row => row.RunId == runId && row.Type == ReviewPendingEventType,
                        ct);

                if (alreadyApplied)
                {
                    return new TransactionStep<ReviewPendingCompletion>(
                        false,
                        new ReviewPendingCompletion(ReviewPendingKind.AlreadyApplied, review, null, 0));
                }

                var run = await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == runId, ct);
                var agentRows = 0;
                if (run is not null)
                {
                    agentRows = await UpdateAgentAsync(
                        db,
                        run.Id,
                        run.AgentInstanceId,
                        AgentState.Idle,
                        run.CostUsd,
                        now,
                        ct);
                }

                var costAdded = agentRows == 1 && run is not null ? run.CostUsd : 0m;

                // This event is the durable idempotency marker for the review-pending policy. It
                // is inserted through the same context and transaction as the agent cost, so a
                // failed marker write rolls the cost back and a committed marker always has the
                // cost. Unlike task.transitioned, it is not a post-commit best-effort event.
                var marker = events.CreateEvent(
                    runId,
                    ReviewPendingEventType,
                    new
                    {
                        taskId = claim.TaskId,
                        status = reviewName,
                        actor = SupervisorActor,
                        reason = "review.pending",
                        detail,
                        attempt = claim.Attempt,
                        runId,
                        agentId = run?.AgentInstanceId,
                        costUsd = costAdded,
                        commitSha = outcome.CommitSha,
                        summary = outcome.Summary
                    });

                db.RunEvents.Add(marker);
                await db.SaveChangesAsync(ct);

                return new TransactionStep<ReviewPendingCompletion>(
                    true,
                    new ReviewPendingCompletion(ReviewPendingKind.Applied, review, run, agentRows));
            },
            cancellationToken);

        if (pending.Kind == ReviewPendingKind.NotReview)
        {
            logger.LogInformation(
                "Task {TaskId} is {Status} instead of Review when run {RunId} succeeded; the success was already applied or reviewed.",
                claim.TaskId,
                pending.Status?.ToString() ?? "missing",
                runId);

            return NoOp(
                $"Task {claim.TaskId} is {pending.Status?.ToString() ?? "missing"}, not Review; the success was already applied or reviewed.",
                runId);
        }

        if (pending.Kind == ReviewPendingKind.AlreadyApplied)
        {
            logger.LogInformation(
                "Run {RunId} already has the {EventType} marker and its agent cost; task {TaskId} stays in Review and was not changed again.",
                runId,
                ReviewPendingEventType,
                claim.TaskId);

            return NoOp(
                $"Run {runId} already has the {ReviewPendingEventType} marker and its agent cost; the review-pending state was already committed and this application added no cost.",
                runId);
        }

        var run = pending.Run;
        var agentRows = pending.AgentRows;

        if (run is null)
        {
            logger.LogWarning(
                "Run {RunId} for task {TaskId} no longer exists; the task stays in Review and no agent cost was recorded.",
                runId,
                claim.TaskId);
        }
        else if (agentRows != 1)
        {
            logger.LogWarning(
                "Agent {AgentId} for run {RunId} no longer exists; the task stays in Review but no agent state or cost was recorded.",
                run.AgentInstanceId,
                runId);
        }

        var costAdded = agentRows == 1 && run is not null ? run.CostUsd : 0m;

        logger.LogInformation(
            "Run {RunId} for task {TaskId} is waiting for review; agent cost added: {CostUsd}.",
            runId,
            claim.TaskId,
            costAdded);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.ReviewPending,
            FromStatus = review,
            ToStatus = review,
            Detail = detail,
            RunId = runId,
            AgentUpdated = agentRows == 1,
            CostAddedUsd = costAdded
        };
    }

    /// <summary>
    /// Applies a failed, timed-out, cancelled or run-less failure. Configuration failures
    /// (<see cref="RunFailureReason.AgentMissing"/>, <see cref="RunFailureReason.ProjectMissing"/>,
    /// <see cref="RunFailureReason.PromptFailed"/>) always block: retrying cannot fix missing
    /// configuration. Every other failure retries until the attempt budget is exhausted, then
    /// blocks with the mapped <see cref="TaskStopReason"/>.
    /// </summary>
    /// <remarks>
    /// A block is a decision about the task, not about the agent: the run is over, so the agent
    /// returns to <see cref="AgentState.Idle"/> and can take the next task. The blocked task keeps
    /// its <see cref="TaskStopReason"/> and detail for the board's needs-attention surface.
    /// </remarks>
    private async Task<RunLifecycleResult> ApplyFailureAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        if (RunFailureClassifier.IsInfrastructure(outcome.FailureReason))
        {
            return await ApplyInfrastructureFailureAsync(outcome, claim, cancellationToken);
        }

        var now = time.GetUtcNow();
        var run = await LoadRunAsync(outcome.RunId, cancellationToken);
        var splitPlanFailure =
            outcome.FailureReason == RunFailureReason.DelegationPlanInvalid &&
            ReviewSplitMarker.TryParse(claim.Task.Description, out _);
        // A normal goal may retry a malformed plan, but a split goal exists only because the
        // original reviewer loop already stalled. A malformed split plan is terminal for that
        // goal: block it with the typed stalled reason instead of spending a retry on the same
        // unsafe decomposition.
        var configurationFailure = IsConfigurationFailure(outcome.FailureReason) || splitPlanFailure;
        var budgetExhausted = outcome.FailureReason == RunFailureReason.BudgetExhausted;
        var exhausted = TaskAttemptBudget.IsAgentBudgetExhausted(claim.Task);
        // A budget stop is never retried: the next attempt would keep spending past the limit.
        var block = configurationFailure || budgetExhausted || exhausted;
        var detail = BuildFailureDetail(outcome, claim, configurationFailure, block, splitPlanFailure);

        if (block)
        {
            var stopReason = outcome.FailureReason == RunFailureReason.AuditReportInvalid
                ? TaskStopReason.AuditFailed
                : configurationFailure
                    ? splitPlanFailure
                        ? TaskStopReason.ReviewFeedbackStalled
                        : TaskStopReason.HumanBlocked
                    : budgetExhausted
                        ? TaskStopReason.BudgetExhausted
                        : MapStopReason(outcome.FailureReason, outcome.Status);
            var from = WorkItemStatus.Running;
            var to = PlanTransition(from, WorkItemStatus.Blocked);

            var applied = await queue.BlockAsync(claim, stopReason, detail, cancellationToken);
            if (!applied)
            {
                return await GuardRejected(outcome, claim, "block");
            }

            var agent = await UpdateAgentForFailureAsync(run, AgentState.Idle, now, CancellationToken.None);

            await EmitSafeAsync(
                outcome.RunId,
                TransitionedEventType,
                new
                {
                    taskId = claim.TaskId,
                    from = from.ToString(),
                    to = to.ToString(),
                    actor = SupervisorActor,
                    reason = FailureReasonName(outcome),
                    stopReason = stopReason.ToString(),
                    detail,
                    attempt = claim.Attempt,
                    runId = outcome.RunId,
                    agentId = run?.AgentInstanceId,
                    costUsd = agent.CostAddedUsd
                },
                CancellationToken.None);

            logger.LogWarning(
                "Task {TaskId} is blocked with {StopReason} after attempt {Attempt} of {MaxAttempts}: {Detail}",
                claim.TaskId,
                stopReason,
                claim.Attempt,
                claim.Task.MaxAttempts,
                detail);

            return new RunLifecycleResult
            {
                Action = RunLifecycleAction.Blocked,
                FromStatus = from,
                ToStatus = to,
                StopReason = stopReason,
                Detail = detail,
                RunId = outcome.RunId,
                AgentUpdated = agent.Updated,
                CostAddedUsd = agent.CostAddedUsd
            };
        }

        var retryFrom = WorkItemStatus.Running;
        var retryTo = PlanTransition(retryFrom, WorkItemStatus.Ready);
        var availableAt = now + TimeSpan.FromSeconds(options.Value.RetryBackoffSeconds);

        var requeued = await queue.RequeueAsync(claim, availableAt, cancellationToken);
        if (!requeued)
        {
            return await GuardRejected(outcome, claim, "requeue");
        }

        var retryAgent = await UpdateAgentForFailureAsync(run, AgentState.Idle, now, CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = retryFrom.ToString(),
                to = retryTo.ToString(),
                actor = SupervisorActor,
                reason = FailureReasonName(outcome),
                stopReason = (string?)null,
                detail,
                attempt = claim.Attempt,
                runId = outcome.RunId,
                availableAt,
                agentId = run?.AgentInstanceId,
                costUsd = retryAgent.CostAddedUsd
            },
            CancellationToken.None);

        logger.LogWarning(
            "Task {TaskId} attempt {Attempt} failed with {Reason}; requeued until {AvailableAt}: {Detail}",
            claim.TaskId,
            claim.Attempt,
            outcome.FailureReason,
            availableAt,
            detail);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Retried,
            FromStatus = retryFrom,
            ToStatus = retryTo,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = retryAgent.Updated,
            CostAddedUsd = retryAgent.CostAddedUsd
        };
    }

    /// <summary>
    /// Applies an infrastructure failure (worker/OpenCode lane timeout or unavailability, or a run
    /// deadline). The normal agent attempt is given back, the infrastructure counter advances, the
    /// task is requeued with the retry backoff and the agent returns to Idle. Only when the
    /// separate infrastructure budget is exhausted does the task block, with a clear
    /// <see cref="TaskStopReason.InfrastructureFailed"/> detail.
    /// </summary>
    private async Task<RunLifecycleResult> ApplyInfrastructureFailureAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var run = await LoadRunAsync(outcome.RunId, cancellationToken);
        var failures = claim.Task.InfrastructureAttempts + 1;
        var maximum = Math.Max(1, options.Value.MaxInfrastructureFailures);
        var reason = FailureReasonName(outcome);
        var status = outcome.Status?.ToString() ?? "NotStarted";
        var block = failures >= maximum;

        var detail = CapText(
            (block
                ? $"The task is blocked after {failures} of {maximum} infrastructure failures ({status} / {reason}); the worker or OpenCode lane must be fixed before a retry. "
                : $"Attempt {claim.Task.AgentAttempts} of {claim.Task.MaxAttempts} could not run because of an infrastructure failure ({status} / {reason}); the agent attempt was not spent and the task is returned to the queue. ")
            + (string.IsNullOrWhiteSpace(outcome.Feedback) ? string.Empty : outcome.Feedback.Trim()),
            StopDetailCapBytes);

        if (block)
        {
            var from = WorkItemStatus.Running;
            var to = PlanTransition(from, WorkItemStatus.Blocked);

            var applied = await queue.BlockAsync(
                claim,
                TaskStopReason.InfrastructureFailed,
                detail,
                cancellationToken);
            if (!applied)
            {
                return await GuardRejected(outcome, claim, "block");
            }

            // The task is blocked; the run is over, so the agent is free for another task. The
            // stop reason lives on the task row and the needs-attention surface, not on the agent.
            var agent = await UpdateAgentForFailureAsync(run, AgentState.Idle, now, CancellationToken.None);

            await EmitSafeAsync(
                outcome.RunId,
                TransitionedEventType,
                new
                {
                    taskId = claim.TaskId,
                    from = from.ToString(),
                    to = to.ToString(),
                    actor = SupervisorActor,
                    reason,
                    stopReason = TaskStopReason.InfrastructureFailed.ToString(),
                    detail,
                    attempt = claim.Attempt,
                    agentAttempt = claim.Task.AgentAttempts,
                    infrastructureFailures = failures,
                    maxInfrastructureFailures = maximum,
                    infrastructure = true,
                    runId = outcome.RunId,
                    agentId = run?.AgentInstanceId,
                    costUsd = agent.CostAddedUsd
                },
                CancellationToken.None);

            logger.LogWarning(
                "Task {TaskId} is blocked after {Failures} of {MaxFailures} infrastructure failures: {Detail}",
                claim.TaskId,
                failures,
                maximum,
                detail);

            return new RunLifecycleResult
            {
                Action = RunLifecycleAction.Blocked,
                FromStatus = from,
                ToStatus = to,
                StopReason = TaskStopReason.InfrastructureFailed,
                Detail = detail,
                RunId = outcome.RunId,
                AgentUpdated = agent.Updated,
                CostAddedUsd = agent.CostAddedUsd
            };
        }

        var retryFrom = WorkItemStatus.Running;
        var retryTo = PlanTransition(retryFrom, WorkItemStatus.Ready);
        var availableAt = now + TimeSpan.FromSeconds(options.Value.RetryBackoffSeconds);

        var requeued = await queue.RequeueInfrastructureAsync(claim, availableAt, cancellationToken);
        if (!requeued)
        {
            return await GuardRejected(outcome, claim, "requeue");
        }

        var retryAgent = await UpdateAgentForFailureAsync(run, AgentState.Idle, now, CancellationToken.None);

        await EmitSafeAsync(
            outcome.RunId,
            TransitionedEventType,
            new
            {
                taskId = claim.TaskId,
                from = retryFrom.ToString(),
                to = retryTo.ToString(),
                actor = SupervisorActor,
                reason,
                stopReason = (string?)null,
                detail,
                attempt = claim.Attempt,
                agentAttempt = claim.Task.AgentAttempts,
                infrastructureFailures = failures,
                maxInfrastructureFailures = maximum,
                infrastructure = true,
                availableAt,
                runId = outcome.RunId,
                agentId = run?.AgentInstanceId,
                costUsd = retryAgent.CostAddedUsd
            },
            CancellationToken.None);

        logger.LogWarning(
            "Task {TaskId} hit infrastructure failure {Failures} of {MaxFailures} ({Reason}); requeued until {AvailableAt} without spending an agent attempt: {Detail}",
            claim.TaskId,
            failures,
            maximum,
            reason,
            availableAt,
            detail);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.Retried,
            FromStatus = retryFrom,
            ToStatus = retryTo,
            Detail = detail,
            RunId = outcome.RunId,
            AgentUpdated = retryAgent.Updated,
            CostAddedUsd = retryAgent.CostAddedUsd
        };
    }

    /// <summary>
    /// <see cref="RunFailureReason.ActiveRunExists"/> is not a normal task failure: another
    /// non-terminal run owns the task, so this attempt never started and no run row or agent cost
    /// exists. It is a no-fault infrastructure condition, so it is applied on the separate
    /// infrastructure budget: the attempt spent by the claim is given back,
    /// <see cref="TaskItem.InfrastructureAttempts"/> advances and the task is requeued with the retry
    /// backoff. Repeated collisions block as <see cref="TaskStopReason.InfrastructureFailed"/>
    /// instead of silently spending the agent's normal attempts; the agent itself is never touched.
    /// </summary>
    private Task<RunLifecycleResult> ApplyActiveRunExistsAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken) =>
        ApplyInfrastructureFailureAsync(outcome, claim, cancellationToken);

    private async Task<RunLifecycleResult> GuardRejected(
        RunOutcome outcome,
        TaskClaim claim,
        string operation)
    {
        logger.LogWarning(
            "The queue did not {Operation} task {TaskId} attempt {Attempt} for run {RunId}: the lease owner or attempt changed, so recovery or another writer already moved the task. No agent state or cost was changed.",
            operation,
            claim.TaskId,
            claim.Attempt,
            outcome.RunId);

        return new RunLifecycleResult
        {
            Action = RunLifecycleAction.NoOp,
            Detail = $"The queue no longer owns task {claim.TaskId} attempt {claim.Attempt}; {operation} was rejected and no agent cost was added.",
            RunId = outcome.RunId
        };
    }

    private async Task<AgentUpdate> UpdateAgentForFailureAsync(
        Run? run,
        AgentState state,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (run is null)
        {
            return new AgentUpdate(false, 0m);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await UpdateAgentAsync(
            db,
            run.Id,
            run.AgentInstanceId,
            state,
            run.CostUsd,
            now,
            cancellationToken);

        if (rows != 1)
        {
            logger.LogWarning(
                "Agent {AgentId} for run {RunId} no longer exists; agent state and cost were not updated.",
                run.AgentInstanceId,
                run.Id);
        }

        return new AgentUpdate(rows == 1, rows == 1 ? run.CostUsd : 0m);
    }

    /// <summary>
    /// Adds the completed run's cost and, when no other run for the same agent is still active,
    /// publishes the terminal state. If a newer run owns the agent, its live Working state and
    /// current task win; the older run still adds its cost. One conditional statement keeps the
    /// cost and the state decision together.
    /// </summary>
    private static Task<int> UpdateAgentAsync(
        AtriumDbContext db,
        Guid completedRunId,
        Guid agentId,
        AgentState state,
        decimal cost,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var stateName = state.ToString();

        return db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "Agents" AS a
            SET "State" = CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM "Runs" AS active
                        WHERE active."AgentInstanceId" = a."Id"
                          AND active."Id" <> {completedRunId}
                          AND active."Status" IN ('Starting', 'Running', 'WaitingForApproval')
                    ) THEN a."State"
                    ELSE CAST({stateName} AS character varying(32))
                END,
                "CurrentTask" = CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM "Runs" AS active
                        WHERE active."AgentInstanceId" = a."Id"
                          AND active."Id" <> {completedRunId}
                          AND active."Status" IN ('Starting', 'Running', 'WaitingForApproval')
                    ) THEN a."CurrentTask"
                    ELSE NULL
                END,
                "StateChangedAt" = CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM "Runs" AS active
                        WHERE active."AgentInstanceId" = a."Id"
                          AND active."Id" <> {completedRunId}
                          AND active."Status" IN ('Starting', 'Running', 'WaitingForApproval')
                    ) THEN a."StateChangedAt"
                    ELSE {now}
                END,
                "CostToday" = a."CostToday" + {cost}
            WHERE a."Id" = {agentId}
            """,
            cancellationToken);
    }

    private async Task<Run?> LoadRunAsync(Guid? runId, CancellationToken cancellationToken)
    {
        if (runId is not { } id)
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, cancellationToken);
    }

    private async Task<WorkItemStatus?> ReadTaskStatusAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReadTaskStatusAsync(db, taskId, cancellationToken);
    }

    private static Task<WorkItemStatus?> ReadTaskStatusAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => (WorkItemStatus?)task.Status)
            .SingleOrDefaultAsync(cancellationToken);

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
                "Parent-goal reconciliation after task {TaskId} changed failed; the supervisor tick retries the same rule.",
                taskId);
        }
    }

    private async Task EmitSafeAsync(
        Guid? runId,
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        if (runId is not { } id)
        {
            // There is no run row to attach evidence to. The boundary is logged by the caller.
            return;
        }

        try
        {
            await events.EmitAsync(id, type, payload, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Run event {EventType} for run {RunId} could not be persisted; the task and agent rows remain the primary evidence.",
                type,
                id);
        }
    }

    private static bool IsConfigurationFailure(RunFailureReason reason) =>
        reason is RunFailureReason.AgentMissing
            or RunFailureReason.ProjectMissing
            or RunFailureReason.PromptFailed
            or RunFailureReason.AuditReportInvalid;

    private static string FailureReasonName(RunOutcome outcome) =>
        outcome.FailureReason == RunFailureReason.None && outcome.Status == RunStatus.Cancelled
            ? RunStatus.Cancelled.ToString()
            : outcome.FailureReason.ToString();

    /// <summary>
    /// Maps the run's failure reason to the task's stop reason. Reasons without a dedicated
    /// <see cref="TaskStopReason"/> (Unexpected, SupersededByMigration) only block when the attempt
    /// budget is exhausted, so MaxAttempts is the truthful stop reason; the run's own FailureReason
    /// keeps the precise cause. Lease expiry and lease loss never reach this mapping: they are
    /// infrastructure and are handled by the separate infrastructure budget. A cancelled run with
    /// no failure reason blocks as Cancelled.
    /// </summary>
    public static TaskStopReason MapStopReason(RunFailureReason reason, RunStatus? status) =>
        reason switch
        {
            RunFailureReason.VerifyFailed => TaskStopReason.VerifyFailed,
            RunFailureReason.Timeout => TaskStopReason.Timeout,
            RunFailureReason.Infrastructure => TaskStopReason.InfrastructureFailed,
            RunFailureReason.WorktreeFailed => TaskStopReason.WorktreeFailed,
            RunFailureReason.OpenCodeFailed => TaskStopReason.OpenCodeFailed,
            RunFailureReason.EmptyDiff => TaskStopReason.EmptyDiff,
            RunFailureReason.SessionDirectory => TaskStopReason.SessionDirectory,
            RunFailureReason.BudgetExhausted => TaskStopReason.BudgetExhausted,
            RunFailureReason.AuditReportInvalid => TaskStopReason.AuditFailed,
            RunFailureReason.AgentMissing or
                RunFailureReason.ProjectMissing or
                RunFailureReason.PromptFailed => TaskStopReason.HumanBlocked,
            _ => status == RunStatus.Cancelled && reason == RunFailureReason.None
                ? TaskStopReason.Cancelled
                : TaskStopReason.MaxAttempts
        };

    private static string BuildFailureDetail(
        RunOutcome outcome,
        TaskClaim claim,
        bool configurationFailure,
        bool block,
        bool splitPlanFailure = false)
    {
        var status = outcome.Status?.ToString() ?? "NotStarted";
        var reason = FailureReasonName(outcome);
        var budgetExhausted = outcome.FailureReason == RunFailureReason.BudgetExhausted;
        var auditReportInvalid = outcome.FailureReason == RunFailureReason.AuditReportInvalid;
        var detail = splitPlanFailure
            ? $"The split goal could not produce a valid Orchestrator plan ({reason}); it is blocked with ReviewFeedbackStalled so no child task is invented. Attempt {claim.Attempt} of {claim.Task.MaxAttempts} ended {status}."
            : auditReportInvalid
                ? $"The read-only audit returned a report the parser refused ({reason}); the task is blocked with AuditFailed for a human and is not retried automatically. Attempt {claim.Attempt} of {claim.Task.MaxAttempts} ended {status}."
                : configurationFailure
                    ? $"Attempt {claim.Attempt} of {claim.Task.MaxAttempts} could not start ({reason}); the task is blocked until the configuration is fixed."
                    : budgetExhausted
                    ? $"Attempt {claim.Attempt} of {claim.Task.MaxAttempts} ended {status} ({reason}); the task is blocked and is not retried because a retry would keep spending."
                    : block
                        ? $"Attempt {claim.Attempt} of {claim.Task.MaxAttempts} ended {status} ({reason}); the task is blocked and needs a human."
                        : $"Attempt {claim.Attempt} of {claim.Task.MaxAttempts} ended {status} ({reason}); the task is returned to the queue.";

        if (!string.IsNullOrWhiteSpace(outcome.Feedback))
        {
            detail = detail + " " + outcome.Feedback.Trim();
        }

        return CapText(detail, StopDetailCapBytes);
    }

    private RunLifecycleResult NoOpWithLog(TaskClaim claim, RunOutcome outcome, string detail)
    {
        logger.LogWarning(
            "Run outcome for task {TaskId} attempt {Attempt} has status {Status} and reason {Reason}; nothing was applied. {Detail}",
            claim.TaskId,
            claim.Attempt,
            outcome.Status?.ToString() ?? "none",
            outcome.FailureReason,
            detail);

        return NoOp(detail, outcome.RunId);
    }

    private static RunLifecycleResult NoOp(string detail, Guid? runId) => new()
    {
        Action = RunLifecycleAction.NoOp,
        Detail = detail,
        RunId = runId
    };

    internal static string CapText(string? value, int maxBytes)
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

    /// <summary>
    /// Releases the exact claim's builder reservation. It is best-effort and idempotent: a stale
    /// or missing row is already released, and a transient database failure must not turn a
    /// terminal run into an exception. The next project admission also collects terminal rows.
    /// </summary>
    private async Task ReleaseBudgetReservationAsync(
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            // Do not let a shutdown cancellation skip the release: the terminal cost is already
            // persisted and the reservation would otherwise keep the budget held until cleanup.
            await _budgets.ReleaseClaimAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The budget reservation for task {TaskId} attempt {Attempt} could not be released; the next admission collects it.",
                claim.TaskId,
                claim.Attempt);
        }
    }

    /// <summary>
    /// Runs one step in a user-initiated transaction through the context's execution strategy.
    /// Production enables <c>NpgsqlRetryingExecutionStrategy</c>; EF throws as soon as a query
    /// runs inside a plain user transaction under that strategy. The strategy retries the whole
    /// step, so every step must be guarded by a conditional update or another idempotent check.
    /// The step decides whether to commit; a rolled-back step returns its value without writing.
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

    private sealed record TransactionStep<T>(bool Commit, T Value);

    private sealed record ReviewCompletion(bool Applied, Run? Run, int AgentRows);

    private enum ReviewPendingKind
    {
        Applied,
        NotReview,
        AlreadyApplied
    }

    private sealed record ReviewPendingCompletion(
        ReviewPendingKind Kind,
        WorkItemStatus? Status,
        Run? Run,
        int AgentRows);

    private sealed record AgentUpdate(bool Updated, decimal CostAddedUsd);
}
