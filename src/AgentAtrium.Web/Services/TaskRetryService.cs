using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Web.Services;

/// <summary>The durable result of a human retry request for one blocked task.</summary>
/// <param name="LoopRestarted">
/// True when the retry also lifted a repeated-failure gate that had stopped the project loop, so
/// the retried task can run without a separate Start.
/// </param>
public sealed record TaskRetryResult(bool Succeeded, Guid? TaskId, string? Error, bool LoopRestarted)
{
    public static TaskRetryResult Retried(Guid taskId, bool loopRestarted = false) =>
        new(true, taskId, null, loopRestarted);

    public static TaskRetryResult Failed(Guid? taskId, string error) => new(false, taskId, error, false);
}

/// <summary>
/// Puts a blocked task back into the durable queue from the board's needs-attention surface.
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
    /// appended to the task description before the next attempt so the builder sees the human's
    /// expected fix.
    /// </summary>
    Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
        string? guidance = null,
        CancellationToken cancellationToken = default);
}

/// <summary>The actors allowed to retry a blocked task.</summary>
public static class TaskRetryActors
{
    public const string Human = "human";
}

/// <summary>
/// The board's retry action. It is a conditional update on the task row, so two clicks or a task
/// that another writer already moved cannot double-retry or overwrite a newer decision.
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

    /// <summary>The maximum guidance note appended to a task description by a retry.</summary>
    public const int MaxGuidanceChars = 1000;

    public async Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
        string? guidance = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var guidanceText = NormalizeGuidance(guidance);
        var descriptionSuffix = guidanceText is null
            ? string.Empty
            : "\n\nHuman guidance for the next attempt:\n" + guidanceText;
        var now = time.GetUtcNow();
        var blocked = WorkItemStatus.Blocked.ToString();
        var ready = WorkItemStatus.Ready.ToString();
        var infrastructureFailed = TaskStopReason.InfrastructureFailed.ToString();

        Guid? projectId = null;
        Guid? latestRunId = null;
        TaskStopReason? previousStopReason = null;
        string? previousStopDetail = null;
        string? title = null;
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

            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "TaskItems"
                SET "Status" = {ready},
                    "AgentAttempts" = 0,
                    "MaxAttempts" = {newMaxAttempts},
                    "InfrastructureAttempts" = CASE
                        WHEN "StopReason" = {infrastructureFailed} THEN 0
                        ELSE "InfrastructureAttempts"
                    END,
                    "Description" = "Description" || {descriptionSuffix},
                    "AvailableAt" = {now},
                    "StartedAt" = NULL,
                    "CompletedAt" = NULL,
                    "LeaseOwner" = NULL,
                    "LeaseUntil" = NULL,
                    "StopReason" = NULL,
                    "StopDetail" = NULL
                WHERE "Id" = {taskId}
                  AND "Status" = {blocked}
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
                        previousAttempts,
                        previousAgentAttempts,
                        previousMaxAttempts,
                        // Attempts is the claim sequence and does not move on a retry; the retry
                        // only grants a fresh agent budget, so that is the number that changes.
                        newAttempts = previousAttempts,
                        newAgentAttempts = 0,
                        newMaxAttempts,
                        guidance = guidanceText,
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

    /// <summary>
    /// Trims a human guidance note and bounds it. Blank guidance is not stored and does not change
    /// the task description.
    /// </summary>
    private static string? NormalizeGuidance(string? guidance)
    {
        if (string.IsNullOrWhiteSpace(guidance))
        {
            return null;
        }

        var trimmed = guidance.Trim();
        return trimmed.Length <= MaxGuidanceChars
            ? trimmed
            : trimmed[..MaxGuidanceChars];
    }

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
