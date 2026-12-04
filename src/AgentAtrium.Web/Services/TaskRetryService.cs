using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>The durable result of a human retry request for one blocked task.</summary>
public sealed record TaskRetryResult(bool Succeeded, Guid? TaskId, string? Error)
{
    public static TaskRetryResult Retried(Guid taskId) => new(true, taskId, null);

    public static TaskRetryResult Failed(Guid? taskId, string error) => new(false, taskId, error);
}

/// <summary>
/// Puts a blocked task back into the durable queue from the board's needs-attention surface.
/// </summary>
public interface ITaskRetryService
{
    /// <summary>
    /// Moves a <see cref="WorkItemStatus.Blocked"/> task to <see cref="WorkItemStatus.Ready"/> with
    /// a fresh attempt budget and no retry backoff. The blocked task keeps its prior stop reason in
    /// the emitted <c>task.retried</c> event; the row itself no longer shows a stop reason.
    /// </summary>
    Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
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
/// The task returns to <see cref="WorkItemStatus.Ready"/> with <c>Attempts = 0</c>: a human asking
/// for a retry is granting a fresh budget, otherwise a task blocked at <c>MaxAttempts</c> could
/// never be claimed. The agent is deliberately untouched; a blocked run already left it
/// <see cref="AgentState.Idle"/> and the retry does not start a run. The supervisor signal wakes the
/// worker, and its keep-alive restarts a loop that stopped only because the queue was empty.
/// </remarks>
public sealed class TaskRetryService(
    IDbContextFactory<AtriumDbContext> factory,
    IRunEventSink events,
    SupervisorSignal signal,
    SupervisorEvents supervisorEvents,
    TimeProvider time,
    ILogger<TaskRetryService> logger) : ITaskRetryService
{
    /// <summary>Run event emitted when a human retries a blocked task.</summary>
    public const string RetriedEventType = "task.retried";

    public async Task<TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string actor = TaskRetryActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var now = time.GetUtcNow();
        var blocked = WorkItemStatus.Blocked.ToString();
        var ready = WorkItemStatus.Ready.ToString();

        Guid? latestRunId = null;
        TaskStopReason? previousStopReason = null;
        string? previousStopDetail = null;
        string? title = null;

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var task = await db.TaskItems
                .AsNoTracking()
                .Where(candidate => candidate.Id == taskId)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.Status,
                    candidate.Title,
                    candidate.StopReason,
                    candidate.StopDetail,
                    LatestRunId = candidate.Runs
                        .OrderByDescending(run => run.StartedAt)
                        .ThenByDescending(run => run.Id)
                        .Select(run => (Guid?)run.Id)
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (task is null)
            {
                return TaskRetryResult.Failed(taskId, "The task no longer exists.");
            }

            if (task.Status != WorkItemStatus.Blocked)
            {
                return TaskRetryResult.Failed(
                    taskId,
                    $"Only a blocked task can be retried; this task is {task.Status}.");
            }

            // The transition is planned through the shared state machine before anything is written,
            // so the retry can never invent an illegal move.
            TaskStateMachine.Transition(WorkItemStatus.Blocked, WorkItemStatus.Ready);

            latestRunId = task.LatestRunId;
            previousStopReason = task.StopReason;
            previousStopDetail = task.StopDetail;
            title = task.Title;

            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "TaskItems"
                SET "Status" = {ready},
                    "Attempts" = 0,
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
                    "The task changed while the retry was being applied; reload and try again.");
            }
        }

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

        signal.Signal();
        supervisorEvents.NotifyChanged();

        logger.LogInformation(
            "Task {TaskId} ({Title}) was retried by {Actor}; it is Ready with a fresh attempt budget.",
            taskId,
            title,
            actor);

        return TaskRetryResult.Retried(taskId);
    }
}
