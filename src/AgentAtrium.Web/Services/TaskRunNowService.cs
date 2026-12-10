using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>Which capacity path a Run now request should use.</summary>
public enum TaskRunNowMode
{
    /// <summary>Raise the task to the front of the queue and wake the current pool.</summary>
    UseFreeCapacity = 0,

    /// <summary>Start the existing TaskSet temporary boost for this one task.</summary>
    BoostExternal = 1
}

/// <summary>The typed result of a Run now request.</summary>
public enum TaskRunNowOutcome
{
    None = 0,

    /// <summary>The task is Ready at the highest priority and the supervisor was signalled.</summary>
    Queued = 1,

    /// <summary>A TaskSet temporary boost was started for the task.</summary>
    Boosted = 2,

    /// <summary>No idle same-role agent or free builder slot; the UI offers the boost.</summary>
    NeedsBoost = 3,

    /// <summary>The design study is still a Draft; a human must approve the brief first.</summary>
    BriefApprovalRequired = 4,

    /// <summary>The task is Blocked; resolve it before running it again.</summary>
    ResolveRequired = 5,

    /// <summary>The task is Running or Review; Run now must not start a duplicate run.</summary>
    AlreadyInProgress = 6,

    /// <summary>Done, Cancelled, Backlog (non-design) or otherwise not runnable now.</summary>
    NotEligible = 7,

    NotFound = 8,

    Failed = 9
}

/// <summary>
/// One typed Run now result. The task id is always echoed so the UI can keep its dialog pointed at
/// the same row; the role is present for <see cref="TaskRunNowOutcome.NeedsBoost"/>.
/// </summary>
public sealed record TaskRunNowResult(
    TaskRunNowOutcome Outcome,
    Guid TaskId,
    string? Role = null,
    string? Message = null,
    Guid? BoostId = null)
{
    public bool Succeeded => Outcome is TaskRunNowOutcome.Queued or TaskRunNowOutcome.Boosted;

    public bool RequiresBoost => Outcome == TaskRunNowOutcome.NeedsBoost;

    public static TaskRunNowResult Queued(Guid taskId, string? role, string? message = null) =>
        new(TaskRunNowOutcome.Queued, taskId, role, message ?? UiText.Task.RunNowQueued);

    public static TaskRunNowResult Boosted(
        Guid taskId,
        string? role,
        Guid? boostId,
        string message) =>
        new(TaskRunNowOutcome.Boosted, taskId, role, message, boostId);

    public static TaskRunNowResult NeedsBoost(Guid taskId, string? role, string message) =>
        new(TaskRunNowOutcome.NeedsBoost, taskId, role, message);

    public static TaskRunNowResult Failed(Guid taskId, string? role, string message) =>
        new(TaskRunNowOutcome.Failed, taskId, role, message);
}

/// <summary>The trusted actor label for a human Run now action.</summary>
public static class TaskRunNowActors
{
    public const string Human = "human";
}

/// <summary>
/// The task-level Run now action. It never claims a task itself: it raises one Ready task to the
/// highest queue priority, makes it due, clears any stale lease and signals the supervisor, which
/// still claims through the durable queue CAS. A role without an idle same-role agent, or a full
/// worker/pool, returns <see cref="TaskRunNowOutcome.NeedsBoost"/> so the UI can open the existing
/// TaskSet temporary boost. A design Draft returns <see cref="TaskRunNowOutcome.BriefApprovalRequired"/>
/// and a Blocked task returns <see cref="TaskRunNowOutcome.ResolveRequired"/>; neither gate is
/// bypassed. Budget, review and the loop state machine remain the supervisor's authority.
/// </summary>
public interface ITaskRunNowService
{
    /// <summary>
    /// Prepares one task for an immediate claim, or starts the existing TaskSet boost for it.
    /// </summary>
    Task<TaskRunNowResult> RunNowAsync(
        Guid taskId,
        TaskRunNowMode mode = TaskRunNowMode.UseFreeCapacity,
        string actor = TaskRunNowActors.Human,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TaskRunNowService(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    SupervisorSignal signal,
    SupervisorEvents events,
    TimeProvider time,
    IProjectAccess? access = null,
    TemporaryBoostService? boosts = null,
    ProjectLoopStore? loops = null,
    SupervisorScheduleStore? schedules = null,
    IOptions<SupervisorScheduleOptions>? scheduleOptions = null,
    ILogger<TaskRunNowService>? logger = null) : ITaskRunNowService
{
    /// <summary>The one queue priority that runs first (1 is highest; ties stay oldest-first).</summary>
    public const int RunNowPriority = 1;

    private readonly ProjectLoopStore? _loops = loops;
    private readonly SupervisorScheduleStore? _schedules = schedules;
    private readonly SupervisorScheduleOptions _scheduleOptions =
        scheduleOptions?.Value ?? new SupervisorScheduleOptions();
    private readonly ILogger<TaskRunNowService>? _logger = logger;

    public async Task<TaskRunNowResult> RunNowAsync(
        Guid taskId,
        TaskRunNowMode mode = TaskRunNowMode.UseFreeCapacity,
        string actor = TaskRunNowActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var task = await ReadTaskAsync(db, taskId, cancellationToken);
        if (task is null)
        {
            return new TaskRunNowResult(TaskRunNowOutcome.NotFound, taskId);
        }

        if (!await access.AllowsAsync(task.ProjectId, ProjectCapability.SubmitTask, cancellationToken))
        {
            return new TaskRunNowResult(TaskRunNowOutcome.NotFound, taskId);
        }

        var gate = Gate(task);
        if (gate is not null)
        {
            return gate;
        }

        var target = PrepareStatus(task.Status);
        if (target is null)
        {
            return NotEligible(task, UiText.Task.RunNowUnavailable);
        }

        if (task.AgentAttempts >= task.MaxAttempts)
        {
            return new TaskRunNowResult(
                TaskRunNowOutcome.NotEligible,
                task.Id,
                task.Role,
                UiText.Task.RunNowExhausted);
        }

        var now = time.GetUtcNow();
        var expected = target.Value.ToString();
        var ready = WorkItemStatus.Ready.ToString();

        // The conditional update is the same state-machine edge the board uses. It never touches a
        // Running or Review row, so two clicks or a concurrent claim can never double-start work.
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = {ready},
                "Priority" = {RunNowPriority},
                "AvailableAt" = {now},
                "StartedAt" = NULL,
                "CompletedAt" = NULL,
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL,
                "ClaimedAgentId" = NULL
            WHERE "Id" = {taskId}
              AND "Status" = {expected}
            """,
            cancellationToken);

        if (rows != 1)
        {
            // A claim or another writer moved the row between the read and the update. Re-read the
            // durable state and return the honest typed result instead of retrying silently.
            var current = await ReadTaskAsync(db, taskId, cancellationToken);
            return current is null
                ? new TaskRunNowResult(TaskRunNowOutcome.NotFound, taskId)
                : Gate(current) ?? NotEligible(current, UiText.Task.RunNowUnavailable);
        }

        // A human Run now outside the working hours opens the bounded override, and a loop paused
        // only by the schedule is resumed as the human. The queue CAS above is already durable; a
        // schedule write failure is logged and must not turn the Run now into a failure.
        await ApplyScheduleOverrideAsync(task.ProjectId, now, cancellationToken);

        // The row is durable before the signal. A supervisor pass that is busy with a long run
        // probes the exact claim predicate on its bounded interval, so this wake is the fast path,
        // not the only path.
        signal.Signal();
        events.NotifyChanged();

        return mode == TaskRunNowMode.BoostExternal
            ? await BoostAsync(task, actor, cancellationToken)
            : await EvaluateFreeCapacityAsync(db, task, cancellationToken);
    }

    /// <summary>
    /// The exact state gates. A Draft design study is never approved here; a Blocked task is never
    /// retried here; Running and Review never start a duplicate run. A design task with any status
    /// other than the claimable BriefApproved/RevisionRequested pair is refused as well, so the
    /// Run now action cannot bypass the brief gate.
    /// </summary>
    private static TaskRunNowResult? Gate(TaskSnapshot task)
    {
        var state = task.Status switch
        {
            WorkItemStatus.Blocked => new TaskRunNowResult(
                TaskRunNowOutcome.ResolveRequired,
                task.Id,
                task.Role,
                UiText.Task.RunNowBlocked),
            WorkItemStatus.Running or WorkItemStatus.Review => new TaskRunNowResult(
                TaskRunNowOutcome.AlreadyInProgress,
                task.Id,
                task.Role,
                UiText.Task.RunNowBusy),
            WorkItemStatus.Done or WorkItemStatus.Cancelled => new TaskRunNowResult(
                TaskRunNowOutcome.NotEligible,
                task.Id,
                task.Role,
                UiText.Task.RunNowTerminal),
            _ => null
        };
        if (state is not null)
        {
            return state;
        }

        if (task.Kind != TaskKind.DesignStudy)
        {
            // Run now is for queued work. A normal Backlog task is not queued yet; moving it to
            // Ready is a separate submission decision, not a capacity action.
            return task.Status == WorkItemStatus.Backlog
                ? new TaskRunNowResult(
                    TaskRunNowOutcome.NotEligible,
                    task.Id,
                    task.Role,
                    UiText.Task.RunNowUnavailable)
                : null;
        }

        return task.DesignStatus switch
        {
            null or DesignStudyStatus.Draft => new TaskRunNowResult(
                TaskRunNowOutcome.BriefApprovalRequired,
                task.Id,
                task.Role,
                UiText.Task.RunNowBriefRequired),
            DesignStudyStatus.BriefApproved or DesignStudyStatus.RevisionRequested => null,
            _ => new TaskRunNowResult(
                TaskRunNowOutcome.NotEligible,
                task.Id,
                task.Role,
                UiText.Task.RunNowUnavailable)
        };
    }

    /// <summary>
    /// Ready is already runnable. A Backlog design task is only eligible after a human approved
    /// its brief; the state machine is still the authority for the edge.
    /// </summary>
    private static WorkItemStatus? PrepareStatus(WorkItemStatus status)
    {
        if (status == WorkItemStatus.Ready)
        {
            return WorkItemStatus.Ready;
        }

        if (status == WorkItemStatus.Backlog &&
            TaskStateMachine.CanTransition(WorkItemStatus.Backlog, WorkItemStatus.Ready))
        {
            return WorkItemStatus.Backlog;
        }

        return null;
    }

    private async Task ApplyScheduleOverrideAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_schedules is null)
        {
            return;
        }

        // Run now is a SubmitTask action: a member may promote the task, but extending the
        // working-hours window or resuming a schedule-paused loop is loop control. Require the
        // same ManageLoop capability as the Loop panel. A null access service is the documented
        // internal/test convention (production always registers one).
        if (access is not null &&
            !await access.AllowsAsync(projectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return;
        }

        try
        {
            await _schedules.TrySetManualOverrideOutsideWindowsAsync(
                projectId,
                now,
                _scheduleOptions.ManualOverrideMinutes,
                TaskRunNowActors.Human,
                cancellationToken);

            if (_loops is null)
            {
                return;
            }

            var loop = await _loops.GetAsync(projectId, cancellationToken);
            if (loop is { Status: LoopStatus.Paused, StopReason: LoopStopReason.PausedBySchedule })
            {
                // The human explicitly asked for this work to run now. This is a human resume,
                // not the scheduler overriding a human pause; every other pause reason is left
                // untouched.
                await _loops.ResumeAsync(
                    projectId,
                    ProjectLoopActors.Human,
                    now,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "The working-hours override could not be applied after Run now for project {ProjectId}.",
                projectId);
        }
    }

    private async Task<TaskRunNowResult> EvaluateFreeCapacityAsync(
        AtriumDbContext db,
        TaskSnapshot task,
        CancellationToken cancellationToken)
    {
        // A dependency or earlier same-scope task is a wait, not a staffing problem: a boost would
        // not make this row claimable, so the answer is NotEligible rather than NeedsBoost.
        if (await WaitsForEarlierWorkAsync(db, task, cancellationToken))
        {
            return NotEligible(task, UiText.Task.RunNowWaitingForEarlier);
        }

        if (task.RoleId is null)
        {
            return NotEligible(task, UiText.Task.RunNowNoRole);
        }

        if (!await HasIdleRoleAgentAsync(db, task, cancellationToken))
        {
            return NeedsBoost(task);
        }

        var workerBlocked = await queue.GetWorkerCapacityBlockedReadyAsync(task.ProjectId, cancellationToken);
        if (workerBlocked is not null)
        {
            return NeedsBoost(task);
        }

        // The task is due, its dependency/scope gate is open, an idle same-role agent exists and
        // the queue's worker predicate is not full. The row is now the highest priority and the
        // supervisor was signalled; the durable queue CAS remains the only claim.
        return TaskRunNowResult.Queued(task.Id, task.Role);
    }

    private async Task<TaskRunNowResult> BoostAsync(
        TaskSnapshot task,
        string actor,
        CancellationToken cancellationToken)
    {
        if (task.RoleId is null)
        {
            return NotEligible(task, UiText.Task.RunNowNoRole);
        }

        if (boosts is null)
        {
            return TaskRunNowResult.Failed(task.Id, task.Role, UiText.Task.RunNowUnavailable);
        }

        var request = TemporaryBoostStartRequest.TaskSet(task.RoleId.Value, 1, [task.Id]);
        var result = await boosts.StartAsync(task.ProjectId, request, actor, cancellationToken);
        if (!result.Succeeded || result.Boost is null)
        {
            return TaskRunNowResult.Failed(
                task.Id,
                task.Role,
                result.Error ?? result.Preview.Error ?? UiText.Task.RunNowUnavailable);
        }

        return TaskRunNowResult.Boosted(
            task.Id,
            task.Role,
            result.Boost.Id,
            UiText.Task.RunNowBoosted);
    }

    private static TaskRunNowResult NeedsBoost(TaskSnapshot task) =>
        TaskRunNowResult.NeedsBoost(
            task.Id,
            task.Role,
            string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                UiText.Task.RunNowNeedsBoost,
                task.Role ?? UiText.Task.Unassigned));

    /// <summary>
    /// Whether a same-role agent could claim the task right now. This mirrors the queue's staffed
    /// predicate: permanent agents and live boost agents only, no active run, no other Running task
    /// claimed to the same agent. Worker session capacity is checked separately through the queue.
    /// </summary>
    private async Task<bool> HasIdleRoleAgentAsync(
        AtriumDbContext db,
        TaskSnapshot task,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent =>
                agent.ProjectId == task.ProjectId &&
                agent.RoleId == task.RoleId &&
                agent.State == AgentState.Idle &&
                (agent.TemporaryUntil == null || agent.TemporaryUntil > now))
            .Select(agent => new { agent.Id, agent.TemporaryBoostId })
            .ToListAsync(cancellationToken);
        if (agents.Count == 0)
        {
            return false;
        }

        var agentIds = agents.Select(agent => agent.Id).ToArray();
        var boostIds = agents
            .Where(agent => agent.TemporaryBoostId is not null)
            .Select(agent => agent.TemporaryBoostId!.Value)
            .Distinct()
            .ToArray();
        var boostsById = boostIds.Length == 0
            ? new Dictionary<Guid, TemporaryBoost>()
            : (await db.TemporaryBoosts
                .AsNoTracking()
                .Where(boost => boostIds.Contains(boost.Id))
                .ToListAsync(cancellationToken))
                .ToDictionary(boost => boost.Id);

        var busyAgentIds = (await db.Runs
                .AsNoTracking()
                .Where(run => agentIds.Contains(run.AgentInstanceId)
                    && (run.Status == RunStatus.Starting
                        || run.Status == RunStatus.Running
                        || run.Status == RunStatus.WaitingForApproval))
                .Select(run => run.AgentInstanceId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        busyAgentIds.UnionWith(await db.TaskItems
            .AsNoTracking()
            .Where(row => row.ClaimedAgentId != null
                && agentIds.Contains(row.ClaimedAgentId!.Value)
                && row.Status == WorkItemStatus.Running)
            .Select(row => row.ClaimedAgentId!.Value)
            .ToListAsync(cancellationToken));

        return agents.Any(agent =>
            !busyAgentIds.Contains(agent.Id) &&
            (agent.TemporaryBoostId is null ||
             boostsById.GetValueOrDefault(agent.TemporaryBoostId.Value) is { } boost &&
             boost.Status == TemporaryBoostStatus.Active &&
             (boost.ExpiresAt is null || boost.ExpiresAt > now) &&
             (boost.Mode is TemporaryBoostMode.Duration or TemporaryBoostMode.Auto
                 || boost.TaskSetTaskIds.Contains(task.Id))));
    }

    private static async Task<bool> WaitsForEarlierWorkAsync(
        AtriumDbContext db,
        TaskSnapshot task,
        CancellationToken cancellationToken)
    {
        if (task.DependsOnTaskIds.Count > 0)
        {
            var dependencies = task.DependsOnTaskIds.Distinct().ToArray();
            var done = await db.TaskItems
                .AsNoTracking()
                .CountAsync(
                    row => dependencies.Contains(row.Id) && row.Status == WorkItemStatus.Done,
                    cancellationToken);
            if (done != dependencies.Length)
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(task.WorkScope))
        {
            var earlier = await db.TaskItems
                .AsNoTracking()
                .AnyAsync(
                    row => row.ProjectId == task.ProjectId
                        && row.WorkScope == task.WorkScope
                        && row.Id != task.Id
                        && (row.CreatedAt < task.CreatedAt ||
                            (row.CreatedAt == task.CreatedAt && row.Id < task.Id))
                        && (row.Status == WorkItemStatus.Ready
                            || row.Status == WorkItemStatus.Running
                            || row.Status == WorkItemStatus.Review),
                    cancellationToken);
            if (earlier)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<TaskSnapshot?> ReadTaskAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => new TaskSnapshot(
                task.Id,
                task.ProjectId,
                task.Status,
                task.Kind,
                task.RoleId,
                task.Role != null ? task.Role.Name : null,
                task.AgentAttempts,
                task.MaxAttempts,
                task.CreatedAt,
                task.WorkScope,
                task.DependsOnTaskIds,
                task.DesignStudy != null ? task.DesignStudy.Status : null))
            .SingleOrDefaultAsync(cancellationToken);

    private static TaskRunNowResult NotEligible(TaskSnapshot task, string message) =>
        new(TaskRunNowOutcome.NotEligible, task.Id, task.Role, message);

    /// <summary>The persisted task state the decision reads in one snapshot.</summary>
    private sealed record TaskSnapshot(
        Guid Id,
        Guid ProjectId,
        WorkItemStatus Status,
        TaskKind Kind,
        Guid? RoleId,
        string? Role,
        int AgentAttempts,
        int MaxAttempts,
        DateTimeOffset CreatedAt,
        string? WorkScope,
        IReadOnlyList<Guid> DependsOnTaskIds,
        DesignStudyStatus? DesignStatus);
}
