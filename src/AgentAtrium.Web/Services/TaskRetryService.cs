using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Guidance;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Web.Services;

/// <summary>The durable result of a human resolution request for one blocked task.</summary>
/// <param name="LoopRestarted">
/// True when the retry also lifted a repeated-failure gate that had stopped the project loop, so
/// the retried task can run without a separate Start.
/// </param>
public sealed record TaskRetryResult(bool Succeeded, Guid? TaskId, string? Error, bool LoopRestarted)
{
    public static TaskRetryResult Retried(Guid taskId, bool loopRestarted = false) =>
        new(true, taskId, null, loopRestarted);

    public static TaskRetryResult Cancelled(Guid taskId) => new(true, taskId, null, false);

    public static TaskRetryResult Failed(Guid? taskId, string error) => new(false, taskId, error, false);
}

/// <summary>
/// The human resolutions for a blocked task: put it back in the durable queue, or cancel it while
/// keeping its branch and worktree for audit.
/// </summary>
public interface ITaskRetryService
{
    /// <summary>
    /// Moves a <see cref="WorkItemStatus.Blocked"/> task to <see cref="WorkItemStatus.Ready"/> with
    /// a fresh agent attempt budget and no retry backoff. The monotonic claim sequence
    /// (<see cref="TaskItem.Attempts"/>, the run's attempt and lease guard) is never rewound, so the
    /// next claim gets a new run attempt. An infrastructure block also clears the separate
    /// infrastructure budget. The blocked task keeps its prior stop reason in the emitted
    /// <c>task.retried</c> event; the row itself no longer shows a stop reason. A retry by a human
    /// also restarts a loop that the repeated-failure gate stopped. An optional guidance note is
    /// persisted on the task and rendered into the next run prompt as advice; it never replaces the
    /// task or its acceptance criteria.
    /// </summary>
    Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string? guidance = null,
        string actor = TaskRetryActors.Human,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a <see cref="WorkItemStatus.Blocked"/> task to <see cref="WorkItemStatus.Cancelled"/>
    /// without deleting its branch or worktree. The persisted stop reason stays for audit and a
    /// short cancellation note is prepended to the stop detail. A conditional update makes two
    /// clicks or a task another writer already moved a conflict, never a double transition. The
    /// cancellation is emitted on the latest run as <c>task.cancelled</c> and
    /// <c>task.transitioned</c>, and the worker is signalled so the board settles.
    /// </summary>
    Task<TaskRetryResult> CancelBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
        CancellationToken cancellationToken = default);
}

/// <summary>The actors allowed to resolve a blocked task.</summary>
public static class TaskRetryActors
{
    public const string Human = "human";
}

/// <summary>
/// The board's blocked-task resolution service. It is a conditional update on the task row, so two
/// clicks or a task that another writer already moved cannot double-transition or overwrite a
/// newer decision.
/// </summary>
/// <remarks>
/// The task returns to <see cref="WorkItemStatus.Ready"/> with <c>AgentAttempts = 0</c>: a human
/// asking for a retry is granting a fresh agent budget, otherwise a task blocked at
/// <c>MaxAttempts</c> could never be claimed. The monotonic <c>Attempts</c> sequence is left alone —
/// it is the claim sequence and the run's attempt, so the next claim produces attempt N+1 instead
/// of reusing an attempt number that already exists. A block caused by infrastructure failure also
/// clears <c>InfrastructureAttempts</c>, so the next infrastructure failure starts a new budget
/// rather than re-blocking on the first one. The agent is deliberately untouched; a blocked run
/// already left it <see cref="AgentState.Idle"/> and the retry does not start a run. The retry is a
/// human decision to continue, so a loop that the repeated-failure gate stopped is started again as
/// the human; a budget, deadline or deliberate human stop is never overridden. The supervisor
/// signal wakes the worker, and its keep-alive restarts a loop that stopped only because the queue
/// was empty.
/// </para>
/// <para>
/// An optional guidance note is persisted with the task and an allowed actor (the human board
/// action or the deterministic recovery coordinator). A retry with a note replaces the previous
/// note and marks it pending until the next claim renders it into the run prompt; a retry without a
/// note keeps the previous note untouched. Both values are recorded in the <c>task.retried</c>
/// event and in a durable <see cref="RetryGuidanceAudit"/> row that also exists for a task with no
/// run.
/// </para>
/// <para>
/// <see cref="CancelBlockedAsync"/> is the other human decision. It moves Blocked to Cancelled
/// through the same state machine and keeps the branch, worktree, stop reason and run evidence for
/// audit; it never starts a run or restarts a loop.
/// </para>
/// </remarks>
public sealed class TaskRetryService(
    IDbContextFactory<AtriumDbContext> factory,
    IRunEventSink events,
    SupervisorSignal signal,
    SupervisorEvents supervisorEvents,
    ProjectLoopStore loops,
    TimeProvider time,
    ILogger<TaskRetryService> logger,
    IProjectAccess? access = null,
    IGoalStatusReconciler? goalStatus = null) : ITaskRetryService
{
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    /// <summary>Run event emitted when a human retries a blocked task.</summary>
    public const string RetriedEventType = "task.retried";

    /// <summary>Run event emitted when a human cancels a blocked task from the resolve dialog.</summary>
    public const string CancelledEventType = "task.cancelled";

    /// <summary>The ordinary transition evidence emitted for the blocked -> cancelled move.</summary>
    public const string TransitionedEventType = "task.transitioned";

    /// <summary>Task stop details are stored in a 1000-character column.</summary>
    public const int MaxStopDetailChars = 1000;

    public async Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string? guidance = null,
        string actor = TaskRetryActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (HumanGuidance.IsTooLong(guidance))
        {
            return TaskRetryResult.Failed(
                taskId,
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.Messages.TaskRetryGuidanceTooLong,
                    HumanGuidance.MaxLength));
        }

        var nextGuidance = HumanGuidance.Normalize(guidance);

        // Non-blank input that normalizes to nothing (for example a note made only of control
        // characters) is a mistake the human must see, not a silent no-note retry.
        if (nextGuidance is null && HumanGuidance.IsUnusable(guidance))
        {
            return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGuidanceUnusable);
        }

        // Guidance steers the next attempt, so it may only come from a human or the deterministic
        // recovery coordinator (which retries as its own audited system actor). An agent cannot
        // attach advice to its own retry.
        if (nextGuidance is not null && !IsGuidanceActorAllowed(actor))
        {
            return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGuidanceRequiresHuman);
        }

        var now = time.GetUtcNow();
        var auditId = Guid.CreateVersion7();
        var blocked = WorkItemStatus.Blocked.ToString();
        var ready = WorkItemStatus.Ready.ToString();
        var infrastructureFailed = TaskStopReason.InfrastructureFailed.ToString();

        Guid? projectId = null;
        Guid? latestRunId = null;
        TaskStopReason? previousStopReason = null;
        string? previousStopDetail = null;
        string? title = null;
        string? previousGuidance = null;
        string? previousGuidanceActor = null;
        DateTimeOffset? previousGuidanceUpdatedAt = null;
        bool previousGuidancePending = false;
        DateTimeOffset? previousGuidanceAppliedAt = null;
        string? nextGuidanceActor = null;
        DateTimeOffset? nextGuidanceUpdatedAt = null;
        DateTimeOffset? nextGuidanceAppliedAt = null;
        bool nextGuidancePending = false;
        bool guidanceReplaced = false;
        int? previousAttempts = null;
        int? previousAgentAttempts = null;
        int? previousMaxAttempts = null;
        var newMaxAttempts = TaskAttemptBudget.DefaultMaxAttempts;

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var task = await db.TaskItems
                .AsNoTracking()
                .Where(candidate => candidate.Id == taskId)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.ProjectId,
                    candidate.Status,
                    candidate.Title,
                    candidate.StopReason,
                    candidate.StopDetail,
                    candidate.RetryGuidance,
                    candidate.RetryGuidanceActor,
                    candidate.RetryGuidanceUpdatedAt,
                    candidate.RetryGuidancePending,
                    candidate.RetryGuidanceAppliedAt,
                    candidate.Attempts,
                    candidate.AgentAttempts,
                    candidate.MaxAttempts,
                    LatestRunId = candidate.Runs
                        .OrderByDescending(run => run.StartedAt)
                        .ThenByDescending(run => run.Id)
                        .Select(run => (Guid?)run.Id)
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (task is null)
            {
                return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGone);
            }

            if (!await access.AllowsAsync(task.ProjectId, ProjectCapability.SubmitTask, cancellationToken))
            {
                return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGone);
            }

            if (task.Status != WorkItemStatus.Blocked)
            {
                return TaskRetryResult.Failed(
                    taskId,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        UiText.Messages.TaskRetryOnlyBlocked,
                        UiText.Status.TaskLabel(task.Status)));
            }

            // The transition is planned through the shared state machine before anything is written,
            // so the retry can never invent an illegal move.
            TaskStateMachine.Transition(WorkItemStatus.Blocked, WorkItemStatus.Ready);

            projectId = task.ProjectId;
            latestRunId = task.LatestRunId;
            previousStopReason = task.StopReason;
            previousStopDetail = task.StopDetail;
            title = task.Title;
            previousAttempts = task.Attempts;
            previousAgentAttempts = task.AgentAttempts;
            previousMaxAttempts = task.MaxAttempts;
            // A hand-repaired non-positive maximum would still make AgentAttempts = 0 unclaimable
            // (0 >= 0). Repair it here so a direct retry always produces a claimable row.
            newMaxAttempts = TaskAttemptBudget.NormalizeMaxAttempts(task.MaxAttempts);

            // A new note replaces the previous one. A retry without a note keeps the existing
            // guidance untouched, including a note that is still waiting to be applied.
            previousGuidance = task.RetryGuidance;
            previousGuidanceActor = task.RetryGuidanceActor;
            previousGuidanceUpdatedAt = task.RetryGuidanceUpdatedAt;
            previousGuidancePending = task.RetryGuidancePending;
            previousGuidanceAppliedAt = task.RetryGuidanceAppliedAt;
            guidanceReplaced = nextGuidance is not null && !string.IsNullOrWhiteSpace(previousGuidance);
            nextGuidanceActor = nextGuidance is null ? task.RetryGuidanceActor : actor;
            nextGuidanceUpdatedAt = nextGuidance is null ? task.RetryGuidanceUpdatedAt : now;
            nextGuidancePending = nextGuidance is null ? task.RetryGuidancePending : true;
            nextGuidanceAppliedAt = nextGuidance is null ? task.RetryGuidanceAppliedAt : null;
            var storedGuidance = nextGuidance ?? task.RetryGuidance;

            // The conditional update and its durable audit row are one statement: either the task
            // moved and the old/new guidance was recorded, or neither changed. The audit table is
            // independent of the run timeline, so a blocked task with no run still keeps the note
            // that a later retry replaced instead of only logging it.
            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                WITH updated AS (
                    UPDATE "TaskItems"
                    SET "Status" = {ready},
                        "AgentAttempts" = 0,
                        "MaxAttempts" = {newMaxAttempts},
                        "InfrastructureAttempts" = CASE
                            WHEN "StopReason" = {infrastructureFailed} THEN 0
                            ELSE "InfrastructureAttempts"
                        END,
                        "AvailableAt" = {now},
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "RetryGuidance" = {storedGuidance},
                        "RetryGuidanceActor" = {nextGuidanceActor},
                        "RetryGuidanceUpdatedAt" = {nextGuidanceUpdatedAt},
                        "RetryGuidancePending" = {nextGuidancePending},
                        "RetryGuidanceAppliedAt" = {nextGuidanceAppliedAt}
                    WHERE "Id" = {taskId}
                      AND "Status" = {blocked}
                    RETURNING "Id"
                )
                INSERT INTO "RetryGuidanceAudits"
                    ("Id", "TaskId", "RunId", "Actor",
                     "PreviousGuidance", "PreviousGuidanceActor", "PreviousGuidanceUpdatedAt",
                     "PreviousGuidancePending", "PreviousGuidanceAppliedAt",
                     "Guidance", "GuidanceActor", "GuidanceUpdatedAt",
                     "GuidancePending", "GuidanceAppliedAt", "GuidanceReplaced", "CreatedAt")
                SELECT {auditId}, "Id", {latestRunId}, {actor},
                       {previousGuidance}, {previousGuidanceActor}, {previousGuidanceUpdatedAt},
                       {previousGuidancePending}, {previousGuidanceAppliedAt},
                       {storedGuidance}, {nextGuidanceActor}, {nextGuidanceUpdatedAt},
                       {nextGuidancePending}, {nextGuidanceAppliedAt}, {guidanceReplaced}, {now}
                FROM updated
                """,
                cancellationToken);

            if (rows != 1)
            {
                return TaskRetryResult.Failed(
                    taskId,
                    UiText.Messages.TaskRetryChanged);
            }
        }

        var loopRestarted = await RestartRepeatedFailureLoopAsync(
            projectId,
            taskId,
            actor,
            now,
            cancellationToken);

        if (latestRunId is { } runId)
        {
            try
            {
                await events.EmitAsync(
                    runId,
                    RetriedEventType,
                    new
                    {
                        taskId,
                        from = blocked,
                        to = ready,
                        actor,
                        previousStopReason = previousStopReason?.ToString(),
                        previousStopDetail,
                        previousGuidance,
                        previousGuidanceActor,
                        previousGuidanceUpdatedAt,
                        previousGuidancePending,
                        previousGuidanceAppliedAt,
                        guidance = nextGuidance ?? previousGuidance,
                        guidanceActor = nextGuidanceActor,
                        guidanceUpdatedAt = nextGuidanceUpdatedAt,
                        guidancePending = nextGuidancePending,
                        guidanceAppliedAt = nextGuidanceAppliedAt,
                        guidanceReplaced,
                        previousAttempts,
                        previousAgentAttempts,
                        previousMaxAttempts,
                        // Attempts is the claim sequence and does not move on a retry; the retry
                        // only grants a fresh agent budget, so that is the number that changes.
                        newAttempts = previousAttempts,
                        newAgentAttempts = 0,
                        newMaxAttempts,
                        loopRestarted,
                        retriedAt = now
                    },
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The task row is the durable decision; a timeline failure must not undo the retry.
                logger.LogWarning(
                    ex,
                    "Run event {EventType} for run {RunId} could not be persisted after retrying task {TaskId}.",
                    RetriedEventType,
                    runId,
                    taskId);
            }
        }
        else
        {
            // A blocked task without any run has no run timeline to attach the retry event to. The
            // durable RetryGuidanceAudit row written with the status update above already keeps the
            // old note, the new note and both actors, so nothing is lost. This log only adds the
            // replacement flag for operational triage; the note text is never logged.
            logger.LogInformation(
                "Task {TaskId} ({Title}) retried by {Actor} without a run timeline. Guidance replaced: {GuidanceReplaced}; previous actor: {PreviousActor}; new actor: {NewActor}.",
                taskId,
                title,
                actor,
                guidanceReplaced,
                previousGuidanceActor ?? "(none)",
                nextGuidanceActor ?? "(none)");
        }

        // Reopening a child must reopen its goal immediately: a Done goal with a Ready child is
        // exactly the contradiction this rule forbids. The supervisor tick repeats the same rule.
        try
        {
            await _goalStatus.ReconcileForTaskAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after retrying task {TaskId} failed; the supervisor tick retries the same rule.",
                taskId);
        }

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogInformation(
            "Task {TaskId} ({Title}) was retried by {Actor}; it is Ready with a fresh attempt budget. Loop restarted: {LoopRestarted}.",
            taskId,
            title,
            actor,
            loopRestarted);

        return TaskRetryResult.Retried(taskId, loopRestarted);
    }

    public async Task<TaskRetryResult> CancelBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var now = time.GetUtcNow();
        var blocked = WorkItemStatus.Blocked.ToString();
        var cancelled = WorkItemStatus.Cancelled.ToString();
        var reason = "ResolveCancelled";

        Guid? latestRunId = null;
        TaskStopReason? previousStopReason = null;
        string? previousStopDetail = null;
        string? title = null;
        int? previousAttempts = null;
        int? previousAgentAttempts = null;
        int? previousMaxAttempts = null;
        var cancellationDetail = $"Cancelled by {actor} from the resolve dialog.";

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var task = await db.TaskItems
                .AsNoTracking()
                .Where(candidate => candidate.Id == taskId)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.ProjectId,
                    candidate.Status,
                    candidate.Title,
                    candidate.StopReason,
                    candidate.StopDetail,
                    candidate.Attempts,
                    candidate.AgentAttempts,
                    candidate.MaxAttempts,
                    LatestRunId = candidate.Runs
                        .OrderByDescending(run => run.StartedAt)
                        .ThenByDescending(run => run.Id)
                        .Select(run => (Guid?)run.Id)
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (task is null)
            {
                return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGone);
            }

            if (!await access.AllowsAsync(task.ProjectId, ProjectCapability.SubmitTask, cancellationToken))
            {
                return TaskRetryResult.Failed(taskId, UiText.Messages.TaskRetryGone);
            }

            if (task.Status != WorkItemStatus.Blocked)
            {
                return TaskRetryResult.Failed(
                    taskId,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        UiText.Messages.TaskCancelOnlyBlocked,
                        UiText.Status.TaskLabel(task.Status)));
            }

            // The state machine is the authority: cancellation is the only other edge out of
            // Blocked, and it is planned before the conditional update.
            TaskStateMachine.Transition(WorkItemStatus.Blocked, WorkItemStatus.Cancelled);

            latestRunId = task.LatestRunId;
            previousStopReason = task.StopReason;
            previousStopDetail = task.StopDetail;
            title = task.Title;
            previousAttempts = task.Attempts;
            previousAgentAttempts = task.AgentAttempts;
            previousMaxAttempts = task.MaxAttempts;

            // The stop detail is kept for audit; the note goes first so the cancellation is
            // visible without losing the supervisor's explanation. The column is bounded.
            if (!string.IsNullOrWhiteSpace(task.StopDetail))
            {
                cancellationDetail = cancellationDetail + " " + task.StopDetail.Trim();
            }

            if (cancellationDetail.Length > MaxStopDetailChars)
            {
                cancellationDetail = cancellationDetail[..MaxStopDetailChars];
            }

            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "TaskItems"
                SET "Status" = {cancelled},
                    "CompletedAt" = {now},
                    "StartedAt" = NULL,
                    "LeaseOwner" = NULL,
                    "LeaseUntil" = NULL,
                    "RetryGuidancePending" = false,
                    "StopDetail" = {cancellationDetail}
                WHERE "Id" = {taskId}
                  AND "Status" = {blocked}
                """,
                cancellationToken);

            if (rows != 1)
            {
                return TaskRetryResult.Failed(taskId, UiText.Messages.TaskCancelChanged);
            }
        }

        if (latestRunId is { } runId)
        {
            await EmitSafeAsync(
                runId,
                CancelledEventType,
                new
                {
                    taskId,
                    from = blocked,
                    to = cancelled,
                    actor,
                    reason,
                    previousStopReason = previousStopReason?.ToString(),
                    previousStopDetail,
                    previousAttempts,
                    previousAgentAttempts,
                    previousMaxAttempts,
                    cancelledAt = now,
                    completedAt = now
                },
                taskId,
                "cancelling");

            await EmitSafeAsync(
                runId,
                TransitionedEventType,
                new
                {
                    taskId,
                    from = blocked,
                    to = cancelled,
                    actor,
                    reason,
                    detail = cancellationDetail,
                    attempt = previousAttempts,
                    runId,
                    completedAt = now
                },
                taskId,
                "recording the cancellation transition for");
        }

        // Cancelling a child closes it, so it may be the last open child of a goal. The parent is
        // reconciled immediately for the same reason the retry path does it: the board must never
        // read a Backlog goal whose children are all closed. The supervisor tick repeats the rule.
        try
        {
            await _goalStatus.ReconcileForTaskAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after cancelling task {TaskId} failed; the supervisor tick retries the same rule.",
                taskId);
        }

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogInformation(
            "Task {TaskId} ({Title}) was cancelled by {Actor} from the resolve dialog; the branch and worktree are kept for audit.",
            taskId,
            title,
            actor);

        return TaskRetryResult.Cancelled(taskId);
    }

    /// <summary>
    /// Best-effort timeline evidence. The task row is the durable decision; a timeline failure
    /// must not undo it or throw at the caller.
    /// </summary>
    private async Task EmitSafeAsync(
        Guid runId,
        string eventType,
        object payload,
        Guid taskId,
        string action)
    {
        try
        {
            await events.EmitAsync(runId, eventType, payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Run event {EventType} for run {RunId} could not be persisted after {Action} task {TaskId}.",
                eventType,
                runId,
                action,
                taskId);
        }
    }

    /// <summary>
    /// Whether an actor may attach guidance to a retry. Only the board's human actor and the
    /// deterministic recovery coordinator may do so; arbitrary agents cannot steer their own retry.
    /// </summary>
    private static bool IsGuidanceActorAllowed(string actor) =>
        string.Equals(actor, TaskRetryActors.Human, StringComparison.Ordinal) ||
        string.Equals(actor, TaskRecoveryActors.Orchestrator, StringComparison.Ordinal);

    /// <summary>
    /// A human retry grants a fresh attempt budget, so a loop the repeated-failure gate stopped may
    /// run again. The start is the ordinary human transition: it resets <c>StartedAt</c> (the gate
    /// only considers runs after that marker) and clears the stop reason. Budget, deadline and a
    /// deliberate human stop remain untouched, and a failed start is logged without undoing the
    /// retry.
    /// </summary>
    private async Task<bool> RestartRepeatedFailureLoopAsync(
        Guid? projectId,
        Guid taskId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (projectId is not { } id || !string.Equals(actor, TaskRetryActors.Human, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var loop = await loops.GetOrCreateAsync(id, cancellationToken);
            if (loop.Status != LoopStatus.Stopped || loop.StopReason != LoopStopReason.RepeatedFailure)
            {
                return false;
            }

            var result = await loops.StartAsync(id, ProjectLoopActors.Human, now, cancellationToken);
            if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
            {
                logger.LogInformation(
                    "Restarted project {ProjectId} loop because task {TaskId} was retried past a repeated-failure gate.",
                    id,
                    taskId);
                return true;
            }

            // Another actor moved the loop between the read and the start. The retry is still
            // durable; the next tick or the human can start the loop.
            logger.LogInformation(
                "Project {ProjectId} loop changed before the retry could restart it ({Outcome}).",
                id,
                result.Outcome);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Task {TaskId} was retried but its project {ProjectId} loop could not be restarted.",
                taskId,
                id);
            return false;
        }
    }
}
