using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The board's single entry point for reading and changing a project loop. Every successful action
/// persists through <see cref="ProjectLoopStore"/>, wakes the supervisor and re-reads the durable
/// row; the returned status is never assembled from the requested change.
/// </summary>
public sealed class LoopControlService(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    ITaskQueue queue,
    SupervisorState supervisor,
    SupervisorSignal signal,
    SupervisorEvents events,
    TimeProvider time,
    ILogger<LoopControlService> logger,
    IProjectAccess? access = null,
    IEnumerable<PlatformMaintenanceCoordinator>? maintenance = null,
    SupervisorScheduleStore? schedules = null,
    IOptions<SupervisorScheduleOptions>? scheduleOptions = null)
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    private readonly SupervisorScheduleStore? _schedules = schedules;
    private readonly SupervisorScheduleOptions _scheduleOptions =
        scheduleOptions?.Value ?? new SupervisorScheduleOptions();

    /// <summary>
    /// Reads the loop row, the number of claimable tasks, the active run/task and the in-memory
    /// worker state. A project without a row reads as Stopped and nothing is written, so rendering
    /// the board never creates loop state; the supervisor, the maintenance tick or a human action
    /// owns that write.
    /// </summary>
    public async Task<LoopControlResult> GetStatusAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return ProjectNotFound(projectId);
        }

        var project = await FindProjectAsync(projectId, cancellationToken);
        if (project is null)
        {
            return ProjectNotFound(projectId);
        }

        // A project without a row reads as Stopped with no update evidence. The row's timestamp and
        // actor stay null so the board can say "no loop row yet" instead of inventing a write that
        // never happened; the supervisor, the maintenance tick or a human action owns that insert.
        var loop = await loops.GetAsync(projectId, cancellationToken);
        var readyCount = await queue.CountReadyAsync(projectId, cancellationToken);
        var activeTasks = await LoadActiveTasksAsync(projectId, cancellationToken);
        var roleCapacities = await LoadRoleCapacitiesAsync(projectId, cancellationToken);
        var spend = await LoadSpendAsync(projectId, project.Value.DailyBudgetUsd, cancellationToken);
        var snapshot = supervisor.Snapshot();
        var shares = await LoadProjectSharesAsync(snapshot.Loads, projectId, cancellationToken);
        var maintenanceCoordinator = maintenance?.LastOrDefault();
        var platformHealth = maintenanceCoordinator is null
            ? null
            : await maintenanceCoordinator.GetProjectHealthAsync(projectId, cancellationToken);

        return LoopControlResult.Success(new LoopStatusView(
            project.Value.Id,
            project.Value.Name,
            project.Value.ReviewMode,
            loop?.Status ?? LoopStatus.Stopped,
            loop?.StopReason,
            loop?.StopDetail,
            loop?.StartedAt,
            loop?.DeadlineAt,
            loop?.UpdatedAt,
            loop?.UpdatedBy,
            loop?.LastHeartbeatAt,
            readyCount,
            activeTasks.Count,
            activeTasks.FirstOrDefault(),
            // The panel shows this project's own roster. The in-memory pool capacity spans every
            // active project, so rendering it on one project's card would overstate that project.
            roleCapacities.Sum(role => role.Agents),
            roleCapacities,
            snapshot,
            project.Value.BudgetUsd,
            project.Value.DailyBudgetUsd,
            spend.TotalSpentUsd,
            spend.SpentTodayUsd,
            shares,
            platformHealth));
    }

    /// <summary>
    /// Resolves the project names of the live share plan in one query. The plan itself stays in
    /// the supervisor (it is in-memory evidence from the last scheduling decision); this only adds
    /// the labels the loop panel needs. A project row that disappeared is named honestly instead of
    /// being dropped from the plan.
    /// </summary>
    private async Task<IReadOnlyList<ProjectShareView>> LoadProjectSharesAsync(
        IReadOnlyList<SupervisorProjectShare> loads,
        Guid currentProjectId,
        CancellationToken cancellationToken)
    {
        if (loads.Count == 0)
        {
            return [];
        }

        var ids = loads.Select(load => load.ProjectId).Distinct().ToArray();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var names = await db.Projects
            .AsNoTracking()
            .Where(candidate => ids.Contains(candidate.Id))
            .ToDictionaryAsync(candidate => candidate.Id, candidate => candidate.Name, cancellationToken);

        return loads
            .Select(load => new ProjectShareView(
                load.ProjectId,
                names.GetValueOrDefault(load.ProjectId, "Unknown project"),
                load.Slots,
                load.Active,
                load.Waiting,
                load.Eligible,
                load.ProjectId == currentProjectId))
            .ToArray();
    }

    /// <summary>
    /// Switches the project between human approval and full autonomy. Reviewer rejects and errors
    /// always retry; this only changes what happens to reviewer-approved work.
    /// </summary>
    public Task<LoopControlResult> SetReviewModeAsync(
        Guid projectId,
        ReviewMode mode,
        string actor,
        CancellationToken cancellationToken = default) =>
        SetReviewModeAsync(projectId, mode, expectedCurrentMode: null, actor, cancellationToken);

    /// <summary>
    /// Switches the review mode only when the persisted mode still matches
    /// <paramref name="expectedCurrentMode"/>. The caller sends the mode its button label promised
    /// and the mode it rendered from; a concurrent admin change returns a typed conflict and the
    /// caller re-reads instead of writing the stale opposite. A null expectation keeps the
    /// unconditional API semantics.
    /// </summary>
    public async Task<LoopControlResult> SetReviewModeAsync(
        Guid projectId,
        ReviewMode mode,
        ReviewMode? expectedCurrentMode,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (access is not null)
        {
            var check = await access.CheckAsync(projectId, ProjectCapability.ManageLoop, cancellationToken);
            if (!check.Allowed)
            {
                return check.Error is ProjectAccessError.NotMember or ProjectAccessError.ProjectNotFound
                    ? ProjectNotFound(projectId)
                    : LoopControlResult.Failure(LoopControlError.Forbidden, UiText.Messages.AdminOnly);
            }
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var current = await db.Projects
                .AsNoTracking()
                .Where(candidate => candidate.Id == projectId)
                .Select(candidate => (ReviewMode?)candidate.ReviewMode)
                .SingleOrDefaultAsync(cancellationToken);
            if (current is null)
            {
                return ProjectNotFound(projectId);
            }

            if (expectedCurrentMode is { } expected && current.Value != expected)
            {
                logger.LogInformation(
                    "Project {ProjectId} review mode switch by {Actor} was not applied: expected {Expected}, persisted {Current}.",
                    projectId,
                    actor,
                    expected,
                    current.Value);
                return ReviewModeConflict(current.Value);
            }

            if (current.Value != mode)
            {
                // The UPDATE re-checks the rendered mode, so a change between the read above and
                // this write cannot be overwritten by the stale intent.
                var update = db.Projects.Where(candidate => candidate.Id == projectId);
                if (expectedCurrentMode is { } stillExpected)
                {
                    update = update.Where(candidate => candidate.ReviewMode == stillExpected);
                }

                var applied = await update.ExecuteUpdateAsync(
                    setters => setters.SetProperty(candidate => candidate.ReviewMode, mode),
                    cancellationToken);

                if (applied == 0)
                {
                    var latest = await db.Projects
                        .AsNoTracking()
                        .Where(candidate => candidate.Id == projectId)
                        .Select(candidate => (ReviewMode?)candidate.ReviewMode)
                        .SingleOrDefaultAsync(cancellationToken);
                    if (latest is null)
                    {
                        return ProjectNotFound(projectId);
                    }

                    logger.LogInformation(
                        "Project {ProjectId} review mode switch by {Actor} was not applied: the persisted mode changed to {Current}.",
                        projectId,
                        actor,
                        latest.Value);
                    return ReviewModeConflict(latest.Value);
                }

                logger.LogInformation(
                    "Project {ProjectId} review mode changed to {Mode} by {Actor}.",
                    projectId,
                    mode,
                    actor);
            }
        }

        // A mode switch can make an already approved Review task actionable; wake the worker.
        signal.Signal();
        events.NotifyChanged();

        return await GetStatusAsync(projectId, cancellationToken);
    }

    /// <summary>Starts a Stopped loop and re-reads the row.</summary>
    public Task<LoopControlResult> StartAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            projectId,
            "start",
            actor,
            (now, token) => loops.StartAsync(projectId, actor, now, token),
            cancellationToken);

    /// <summary>Pauses a Running loop and re-reads the row.</summary>
    public Task<LoopControlResult> PauseAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            projectId,
            "pause",
            actor,
            (now, token) => loops.PauseAsync(projectId, actor, now, token),
            cancellationToken);

    /// <summary>Resumes a Paused loop and re-reads the row.</summary>
    public Task<LoopControlResult> ResumeAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            projectId,
            "resume",
            actor,
            (now, token) => loops.ResumeAsync(projectId, actor, now, token),
            cancellationToken);

    /// <summary>
    /// Stops a Running or Paused loop as a human. The detail is persisted with
    /// <see cref="LoopStopReason.StoppedByHuman"/> so the board can explain the stop.
    /// </summary>
    public Task<LoopControlResult> StopAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            projectId,
            "stop",
            actor,
            (now, token) => loops.StopAsync(
                projectId,
                actor,
                $"Stopped by {actor} from the board.",
                now,
                token),
            cancellationToken);

    private async Task<LoopControlResult> ExecuteAsync(
        Guid projectId,
        string action,
        string actor,
        Func<DateTimeOffset, CancellationToken, Task<ProjectLoopTransitionResult>> transition,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (access is not null)
        {
            var check = await access.CheckAsync(projectId, ProjectCapability.ManageLoop, cancellationToken);
            if (!check.Allowed)
            {
                return check.Error is ProjectAccessError.NotMember or ProjectAccessError.ProjectNotFound
                    ? ProjectNotFound(projectId)
                    : LoopControlResult.Failure(LoopControlError.Forbidden, UiText.Messages.AdminOnly);
            }
        }

        if (await FindProjectAsync(projectId, cancellationToken) is null)
        {
            return ProjectNotFound(projectId);
        }

        // Read the clock once per action so every column a transition writes agrees.
        var now = time.GetUtcNow();
        var result = await transition(now, cancellationToken);

        if (!result.Succeeded)
        {
            logger.LogInformation(
                "Loop {Action} for project {ProjectId} by {Actor} was not applied: {Outcome}; current state {Status}.",
                action,
                projectId,
                actor,
                result.Outcome,
                result.Loop.Status);

            return result.Outcome == ProjectLoopTransitionOutcome.Conflict
                ? LoopControlResult.Failure(
                    LoopControlError.Conflict,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        UiText.Loop.ChangedWhileApplying,
                        UiText.Loop.ActionName(action),
                        UiText.Status.LoopLabel(result.Loop.Status)))
                : LoopControlResult.Failure(
                    LoopControlError.InvalidState,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        UiText.Loop.CannotApplyWhile,
                        UiText.Loop.ActionName(action),
                        UiText.Status.LoopLabel(result.Loop.Status)));
        }

        // The action is durable before the worker is woken, so the tick always sees the new row.
        await ApplyScheduleOverrideAsync(projectId, action, actor, now, cancellationToken);
        signal.Signal();
        events.NotifyChanged();

        // No optimistic state: return a fresh read, including the queue and active run.
        return await GetStatusAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// A human Start/Resume outside the configured hours opens the bounded manual override so the
    /// working-hours pass does not immediately pause the loop. An explicit Pause/Stop clears it.
    /// The loop transition is already durable; a schedule write failure is logged, never allowed to
    /// turn the successful human action into an error.
    /// </summary>
    private async Task ApplyScheduleOverrideAsync(
        Guid projectId,
        string action,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_schedules is null)
        {
            return;
        }

        try
        {
            if (action is "start" or "resume")
            {
                await _schedules.TrySetManualOverrideOutsideWindowsAsync(
                    projectId,
                    now,
                    _scheduleOptions.ManualOverrideMinutes,
                    actor.Trim(),
                    cancellationToken);
            }
            else if (action is "pause" or "stop")
            {
                await _schedules.ClearManualOverrideAsync(
                    projectId,
                    now,
                    actor.Trim(),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The working-hours manual override could not be updated after the {Action} action for project {ProjectId}.",
                action,
                projectId);
        }
    }

    private async Task<(Guid Id, string Name, ReviewMode ReviewMode, decimal BudgetUsd, decimal? DailyBudgetUsd)?> FindProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(candidate => candidate.Id == projectId)
            .Select(candidate => new
            {
                candidate.Id,
                candidate.Name,
                candidate.ReviewMode,
                candidate.BudgetUsd,
                candidate.DailyBudgetUsd
            })
            .FirstOrDefaultAsync(cancellationToken);

        return project is null
            ? null
            : (project.Id, project.Name, project.ReviewMode, project.BudgetUsd, project.DailyBudgetUsd);
    }

    /// <summary>
    /// The project's persisted terminal-run spend, matching the supervisor's budget gate: the
    /// project total and, when a daily limit exists, the total for the current UTC day.
    /// </summary>
    private async Task<(decimal TotalSpentUsd, decimal SpentTodayUsd)> LoadSpendAsync(
        Guid projectId,
        decimal? dailyBudgetUsd,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var terminalRuns = db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && TerminalRunStatuses.Contains(run.Status));

        var total = await terminalRuns.SumAsync(
            run => run.CostUsd + run.ReviewCostUsd,
            cancellationToken);
        if (dailyBudgetUsd is null)
        {
            return (total, 0m);
        }

        var now = time.GetUtcNow();
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        var today = await terminalRuns
            .Where(run => run.StartedAt >= dayStart && run.StartedAt < dayEnd)
            .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);

        return (total, today);
    }

    /// <summary>
    /// Reads the per-role roster capacity and current occupancy. This is read-only evidence: the
    /// only way to raise a role's capacity is to hire another agent.
    /// </summary>
    private async Task<IReadOnlyList<RoleCapacityView>> LoadRoleCapacitiesAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ProjectRoleCapacity.ReadAsync(db, projectId, cancellationToken);
    }

    private async Task<IReadOnlyList<LoopActiveTask>> LoadActiveTasksAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && ActiveRunStatuses.Contains(run.Status))
            .OrderBy(run => run.StartedAt)
            .ThenBy(run => run.Id)
            .Select(run => new LoopActiveTask(
                run.TaskId,
                run.Task.Title,
                run.Status,
                run.StartedAt))
            .ToListAsync(cancellationToken);
    }

    private static LoopControlResult ProjectNotFound(Guid projectId) =>
        LoopControlResult.Failure(
            LoopControlError.ProjectNotFound,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ProjectGoneWithId, projectId));

    /// <summary>
    /// A stale review-mode switch is a typed conflict, not a silent overwrite: the message names
    /// the mode another admin persisted so the caller can re-read and retry.
    /// </summary>
    private static LoopControlResult ReviewModeConflict(ReviewMode currentMode) =>
        LoopControlResult.Failure(
            LoopControlError.Conflict,
            string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                UiText.Loop.ReviewModeChangedWhileApplying,
                currentMode == ReviewMode.Autonomous
                    ? UiText.Loop.FullAutonomy
                    : UiText.Loop.HumansOnly));
}
