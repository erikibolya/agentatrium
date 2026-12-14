using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AgentAtrium.Supervisor;

/// <summary>What one deterministic scheduler tick did.</summary>
public sealed record AutonomyTickResult(int CreatedSessions, int AdvancedSessions);

/// <summary>
/// The deterministic autonomy scheduler and control service. A tick creates exactly one session per
/// due schedule occurrence, then advances each active session through the end-time, review-mode,
/// supervisor, budget and failure gates before it may create a proposal.
/// </summary>
/// <remarks>
/// <para>
/// The runner never executes work and never starts an OpenCode session. A proposal is one normal
/// <see cref="TaskItem"/> assigned to the project Orchestrator, with the autonomy session/proposal
/// links and the session work scope. The normal supervisor loop claims that goal and the normal
/// <see cref="RunLifecycle"/> turns a one-task plan into the specialist task. A multi-task plan is
/// rejected by the lifecycle.
/// </para>
/// <para>
/// Every write is guarded by durable state. Occurrences are inserted with
/// <c>ON CONFLICT ("ScheduleId", "OccurrenceKey") DO NOTHING</c> and proposals use the unique
/// <c>(SessionId, Ordinal)</c> index, so a restart or a concurrent tick cannot duplicate a session or
/// a proposal. Sessions already terminal are never advanced again.
/// </para>
/// <para>All time comes from <see cref="TimeProvider"/>; tests drive the service with a fake clock.</para>
/// </remarks>
public sealed class AutonomySessionRunner(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    SupervisorSignal signal,
    SupervisorEvents events,
    IOptions<SupervisorOptions> supervisorOptions,
    IOptions<AutonomyOptions> autonomyOptions,
    TimeProvider time,
    ILogger<AutonomySessionRunner> logger,
    MaintenanceGate? maintenanceGate = null,
    ILanguageSettingSource? language = null,
    IGoalStatusReconciler? goalStatus = null)
{
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    private static readonly WorkItemStatus[] HumanQueueStatuses =
    [
        WorkItemStatus.Ready,
        WorkItemStatus.Running,
        WorkItemStatus.Review
    ];

    private static readonly WorkItemStatus[] InFlightStatuses =
    [
        WorkItemStatus.Ready,
        WorkItemStatus.Running,
        WorkItemStatus.Review
    ];

    private static readonly AutonomySessionStatus[] ActiveSessionStatuses =
    [
        AutonomySessionStatus.Planned,
        AutonomySessionStatus.Running,
        AutonomySessionStatus.WaitingForDecision
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Resolves due occurrences and advances every active session once. Safe to call from the
    /// background worker and from a control action; calls are serialized inside one process.
    /// </summary>
    public async Task<AutonomyTickResult> TickAsync(CancellationToken cancellationToken = default)
    {
        // A deployment drain blocks new proposals as well as new claims. Existing sessions stay
        // durable and are advanced by the next process; none is dropped by this check.
        if (maintenanceGate?.ClaimsBlocked == true)
        {
            return new AutonomyTickResult(0, 0);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            var created = await ResolveDueSessionsAsync(now, cancellationToken);
            var active = await LoadActiveSessionIdsAsync(cancellationToken);
            var advanced = 0;

            foreach (var sessionId in active)
            {
                try
                {
                    if (await AdvanceSessionAsync(sessionId, now, cancellationToken))
                    {
                        advanced++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Autonomy session {SessionId} could not be advanced; the next tick retries.",
                        sessionId);
                }
            }

            return new AutonomyTickResult(created, advanced);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts one manual session for a project. The supervisor must already be Running; a Paused
    /// or Stopped loop is refused with a persisted typed session and is never resumed. Autonomous
    /// review mode is refused the same way, and the project mode is never changed.
    /// </summary>
    public async Task<AutonomyControlResult> StartAsync(
        Guid projectId,
        StartAutonomySessionRequest request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.Id, row.Name, row.ReviewMode })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.ProjectNotFound,
                $"No project exists with id {projectId}.");
        }

        if (project.ReviewMode != ReviewMode.Human)
        {
            var refused = await PersistRefusedSessionAsync(
                projectId,
                project.Name,
                request,
                AutonomyStopReason.ReviewModeAutonomous,
                AutonomyPrompt.ReviewModeAutonomousMessage,
                now,
                cancellationToken);

            return AutonomyControlResult.Failure(
                AutonomyControlError.ReviewModeAutonomous,
                AutonomyPrompt.ReviewModeAutonomousMessage,
                await BuildStatusAsync(projectId, cancellationToken),
                refused);
        }

        var existing = await LoadActiveSessionAsync(projectId, cancellationToken);
        if (existing is not null)
        {
            return AutonomyControlResult.Success(
                (await BuildStatusAsync(projectId, cancellationToken))!,
                await ProjectSessionAsync(existing, cancellationToken));
        }

        var options = autonomyOptions.Value;
        var duration = Math.Clamp(
            request.DurationMinutes ?? options.DefaultDurationMinutes,
            1,
            480);
        var maxProposals = Math.Clamp(
            request.MaxProposals ?? options.DefaultMaxProposals,
            0,
            10);
        var budgetCap = request.BudgetCapUsd ?? options.DefaultBudgetCapUsd;
        if (budgetCap < 0m)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.InvalidState,
                "The session budget cap must not be negative.");
        }

        var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
        if (loop.Status == LoopStatus.Paused)
        {
            var refused = await PersistSessionAsync(
                projectId,
                objective: NormalizeObjective(request.Objective, project.Name),
                durationMinutes: duration,
                maxProposals: maxProposals,
                budgetCapUsd: budgetCap,
                status: AutonomySessionStatus.Skipped,
                stopReason: AutonomyStopReason.SupervisorPaused,
                error: "The project loop is paused by a human; autonomy never resumes a paused loop.",
                startedAt: now,
                endedAt: now,
                now,
                cancellationToken);

            events.NotifyChanged();
            return AutonomyControlResult.Failure(
                AutonomyControlError.SupervisorPaused,
                "The project loop is paused by a human; autonomy never resumes a paused loop.",
                await BuildStatusAsync(projectId, cancellationToken),
                refused);
        }

        if (loop.Status == LoopStatus.Stopped)
        {
            var refused = await PersistSessionAsync(
                projectId,
                objective: NormalizeObjective(request.Objective, project.Name),
                durationMinutes: duration,
                maxProposals: maxProposals,
                budgetCapUsd: budgetCap,
                status: AutonomySessionStatus.Skipped,
                stopReason: AutonomyStopReason.SupervisorStopped,
                error: "The project loop is stopped; start the supervisor before starting autonomy.",
                startedAt: now,
                endedAt: now,
                now,
                cancellationToken);

            events.NotifyChanged();
            return AutonomyControlResult.Failure(
                AutonomyControlError.SupervisorStopped,
                "The project loop is stopped; start the supervisor before starting autonomy.",
                await BuildStatusAsync(projectId, cancellationToken),
                refused);
        }

        var sessionId = Guid.CreateVersion7();
        await using (var insert = await factory.CreateDbContextAsync(cancellationToken))
        {
            insert.AutonomySessions.Add(new AutonomySession
            {
                Id = sessionId,
                ProjectId = projectId,
                ScheduleId = null,
                OccurrenceKey = ManualOccurrenceKey(projectId, now),
                ScheduledFor = now,
                Status = AutonomySessionStatus.Planned,
                Objective = NormalizeObjective(request.Objective, project.Name),
                EndsAt = now.AddMinutes(duration),
                MaxProposals = maxProposals,
                BudgetCapUsd = budgetCap,
                CreatedAt = now
            });

            await insert.SaveChangesAsync(cancellationToken);
        }

        signal.Signal();
        events.NotifyChanged();

        // Evaluate immediately so a control action has a deterministic result instead of waiting
        // for the poll interval. The background worker remains the production driver.
        await TickAsync(cancellationToken);

        var status = await BuildStatusAsync(projectId, cancellationToken);
        if (status is null)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.ProjectNotFound,
                $"No project exists with id {projectId}.");
        }

        var session = await ReadSessionViewAsync(sessionId, cancellationToken);
        return AutonomyControlResult.Success(status, session);
    }

    /// <summary>
    /// Persists one one-off or recurring schedule and immediately resolves any due occurrence. The
    /// same review-mode and supervisor gates as a manual start apply before any row is written; a
    /// refusal is persisted as a typed skipped session and the project mode is never changed.
    /// </summary>
    public async Task<AutonomyControlResult> StartScheduleAsync(
        Guid projectId,
        StartAutonomyScheduleRequest request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var issues = AutonomyScheduleValidation.Validate(request);
        if (issues.Count > 0)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.InvalidState,
                issues[0].Message,
                issues: issues);
        }

        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.Id, row.Name, row.ReviewMode })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.ProjectNotFound,
                $"No project exists with id {projectId}.");
        }

        var manualRequest = new StartAutonomySessionRequest(
            request.Objective,
            request.DurationMinutes,
            request.MaxProposals,
            request.BudgetCapUsd);

        if (project.ReviewMode != ReviewMode.Human)
        {
            var refused = await PersistRefusedSessionAsync(
                projectId,
                project.Name,
                manualRequest,
                AutonomyStopReason.ReviewModeAutonomous,
                AutonomyPrompt.ReviewModeAutonomousMessage,
                now,
                cancellationToken);

            return AutonomyControlResult.Failure(
                AutonomyControlError.ReviewModeAutonomous,
                AutonomyPrompt.ReviewModeAutonomousMessage,
                await BuildStatusAsync(projectId, cancellationToken),
                refused,
                [new AutonomyValidationIssue("reviewMode", AutonomyPrompt.ReviewModeAutonomousMessage)]);
        }

        var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
        if (loop.Status is LoopStatus.Paused or LoopStatus.Stopped)
        {
            var paused = loop.Status == LoopStatus.Paused;
            var reason = paused
                ? AutonomyStopReason.SupervisorPaused
                : AutonomyStopReason.SupervisorStopped;
            var message = paused
                ? "The project loop is paused by a human; autonomy never resumes a paused loop."
                : "The project loop is stopped; start the supervisor before starting autonomy.";

            var refused = await PersistSessionAsync(
                projectId,
                objective: NormalizeObjective(request.Objective, project.Name),
                durationMinutes: request.DurationMinutes,
                maxProposals: request.MaxProposals,
                budgetCapUsd: request.BudgetCapUsd,
                status: AutonomySessionStatus.Skipped,
                stopReason: reason,
                error: message,
                startedAt: now,
                endedAt: now,
                now,
                cancellationToken);

            events.NotifyChanged();
            return AutonomyControlResult.Failure(
                paused ? AutonomyControlError.SupervisorPaused : AutonomyControlError.SupervisorStopped,
                message,
                await BuildStatusAsync(projectId, cancellationToken),
                refused,
                [new AutonomyValidationIssue("project", message)]);
        }

        var schedule = new AutonomySchedule
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Name = request.Name.Trim(),
            Objective = NormalizeObjective(request.Objective, project.Name),
            Recurrence = request.Recurrence,
            TimeZoneId = request.TimeZoneId,
            StartAt = request.StartAt.ToUniversalTime(),
            EndAt = request.EndAt?.ToUniversalTime(),
            IntervalMinutes = request.Recurrence == AutonomyRecurrence.Interval
                ? request.IntervalMinutes
                : null,
            DaysOfWeek = request.Recurrence == AutonomyRecurrence.Weekly
                ? request.DaysOfWeek
                : AutonomyWeekday.None,
            DurationMinutes = request.DurationMinutes,
            MaxProposals = request.MaxProposals,
            BudgetCapUsd = request.BudgetCapUsd,
            Enabled = true,
            CreatedAt = now
        };

        await using (var insert = await factory.CreateDbContextAsync(cancellationToken))
        {
            insert.AutonomySchedules.Add(schedule);
            try
            {
                await insert.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex, "IX_AutonomySchedules_ProjectId_Name"))
            {
                return AutonomyControlResult.Failure(
                    AutonomyControlError.InvalidState,
                    "A schedule with this name already exists for the project.",
                    await BuildStatusAsync(projectId, cancellationToken),
                    issues: [new AutonomyValidationIssue("name", "A schedule with this name already exists for the project.")]);
            }
        }

        signal.Signal();
        events.NotifyChanged();

        // Resolve any occurrence that is due now; a future start simply waits for the worker.
        await TickAsync(cancellationToken);

        var status = await BuildStatusAsync(projectId, cancellationToken);
        if (status is null)
        {
            return AutonomyControlResult.Failure(
                AutonomyControlError.ProjectNotFound,
                $"No project exists with id {projectId}.");
        }

        AutonomySessionView? session = null;
        await using (var read = await factory.CreateDbContextAsync(cancellationToken))
        {
            var sessionId = await read.AutonomySessions
                .AsNoTracking()
                .Where(row => row.ScheduleId == schedule.Id)
                .OrderByDescending(row => row.ScheduledFor)
                .ThenByDescending(row => row.Id)
                .Select(row => (Guid?)row.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (sessionId is { } id)
            {
                session = await ReadSessionViewAsync(id, cancellationToken);
            }
        }

        return AutonomyControlResult.Success(status, session);
    }

    /// <summary>
    /// Stops the active session as a human. In-flight runs are not cancelled: they finish under the
    /// existing supervisor review semantics, and only the session envelope becomes terminal.
    /// </summary>
    public async Task<AutonomyControlResult> StopAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            await using (var exists = await factory.CreateDbContextAsync(cancellationToken))
            {
                if (!await exists.Projects.AsNoTracking().AnyAsync(row => row.Id == projectId, cancellationToken))
                {
                    return AutonomyControlResult.Failure(
                        AutonomyControlError.ProjectNotFound,
                        $"No project exists with id {projectId}.");
                }
            }

            var active = await LoadActiveSessionAsync(projectId, cancellationToken);
            if (active is null)
            {
                return AutonomyControlResult.Failure(
                    AutonomyControlError.InvalidState,
                    "No autonomy session is active for this project.",
                    await BuildStatusAsync(projectId, cancellationToken));
            }

            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "AutonomySessions"
                SET "Status" = {AutonomySessionStatus.Cancelled.ToString()},
                    "StopReason" = {AutonomyStopReason.StoppedByHuman.ToString()},
                    "EndedAt" = {now},
                    "Summary" = {$"Stopped by {actor}."},
                    "Error" = NULL
                WHERE "Id" = {active.Id}
                  AND "Status" IN ('Planned', 'Running', 'WaitingForDecision')
                """,
                cancellationToken);

            await CancelQueuedAutonomyTasksAsync(
                active.Id,
                AutonomyStopReason.StoppedByHuman,
                $"Stopped by {actor}.",
                now,
                cancellationToken);

            events.NotifyChanged();
            logger.LogInformation(
                "Autonomy session {SessionId} for project {ProjectId} stopped by {Actor}.",
                active.Id,
                projectId,
                actor);

            var status = await BuildStatusAsync(projectId, cancellationToken);
            if (status is null)
            {
                return AutonomyControlResult.Failure(
                    AutonomyControlError.ProjectNotFound,
                    $"No project exists with id {projectId}.");
            }

            return AutonomyControlResult.Success(
                status,
                await ReadSessionViewAsync(active.Id, cancellationToken));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads the durable project/session state for the board and API.</summary>
    public async Task<AutonomyControlResult> GetStatusAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var status = await BuildStatusAsync(projectId, cancellationToken);
        return status is null
            ? AutonomyControlResult.Failure(
                AutonomyControlError.ProjectNotFound,
                $"No project exists with id {projectId}.")
            : AutonomyControlResult.Success(status, status.ActiveSession);
    }

    private async Task<int> ResolveDueSessionsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var grace = TimeSpan.FromMinutes(Math.Max(0, autonomyOptions.Value.MissedGraceMinutes));
        var until = now.AddSeconds(1);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.AutonomySchedules
            .AsNoTracking()
            .Where(schedule => schedule.Enabled)
            .ToListAsync(cancellationToken);

        var created = 0;
        foreach (var schedule in schedules)
        {
            // A one-off occurrence is due from its start. Daily and weekly schedules look back to
            // the current local day/week so today's occurrence is never lost to a late tick;
            // interval schedules use the bounded missed grace.
            var floor = OccurrenceFloor(schedule, now, grace);

            if (schedule.EndAt is { } end && end <= floor)
            {
                continue;
            }

            if (schedule.StartAt >= until)
            {
                continue;
            }

            var windowStart = schedule.StartAt > floor ? schedule.StartAt : floor;
            if (windowStart >= until)
            {
                continue;
            }

            IReadOnlyList<AutonomyOccurrence> occurrences;
            try
            {
                occurrences = AutonomyScheduleCalculator.Resolve(
                    schedule,
                    windowStart,
                    until,
                    maxOccurrences: 50);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Autonomy schedule {ScheduleId} could not be resolved; its next tick retries.",
                    schedule.Id);
                continue;
            }

            foreach (var occurrence in occurrences)
            {
                var endsAt = occurrence.StartAt.AddMinutes(
                    Math.Clamp(schedule.DurationMinutes, 1, 480));
                if (schedule.EndAt is { } scheduleEnd && scheduleEnd < endsAt)
                {
                    endsAt = scheduleEnd;
                }

                var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "AutonomySessions"
                        ("Id", "ProjectId", "ScheduleId", "OccurrenceKey", "ScheduledFor", "Status",
                         "Objective", "StopReason", "EndsAt", "MaxProposals", "BudgetCapUsd", "CreatedAt")
                    VALUES
                        ({Guid.CreateVersion7()}, {schedule.ProjectId}, {schedule.Id},
                         {occurrence.Key}, {occurrence.StartAtUtc},
                         {AutonomySessionStatus.Planned.ToString()}, {schedule.Objective}, NULL,
                         {endsAt}, {Math.Clamp(schedule.MaxProposals, 0, 10)}, {schedule.BudgetCapUsd}, {now})
                    ON CONFLICT ("ScheduleId", "OccurrenceKey") DO NOTHING
                    """,
                    cancellationToken);

                created += rows;
            }
        }

        return created;
    }

    private async Task<List<Guid>> LoadActiveSessionIdsAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.AutonomySessions
            .AsNoTracking()
            .Where(session => ActiveSessionStatuses.Contains(session.Status))
            .OrderBy(session => session.ScheduledFor)
            .ThenBy(session => session.Id)
            .Select(session => session.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> AdvanceSessionAsync(
        Guid sessionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.AutonomySessions
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);

        if (session is null || !ActiveSessionStatuses.Contains(session.Status))
        {
            return false;
        }

        var scheduledFor = session.ScheduledFor.ToUniversalTime();
        var endsAt = session.EndsAt ?? scheduledFor;

        if (now < scheduledFor)
        {
            return false;
        }

        if (now >= endsAt)
        {
            await StopSessionAsync(
                session,
                session.Status == AutonomySessionStatus.Planned
                    ? AutonomySessionStatus.Skipped
                    : AutonomySessionStatus.Completed,
                AutonomyStopReason.EndTimeReached,
                $"The session window ended at {FormatUtc(endsAt)}.",
                now,
                cancellationToken);
            return true;
        }

        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == session.ProjectId)
            .Select(row => new { row.Id, row.Name, row.ReviewMode })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            await StopSessionAsync(
                session,
                AutonomySessionStatus.Failed,
                AutonomyStopReason.ProposalCreationFailed,
                "The project no longer exists.",
                now,
                cancellationToken);
            return true;
        }

        if (project.ReviewMode != ReviewMode.Human)
        {
            await StopSessionAsync(
                session,
                session.Status == AutonomySessionStatus.Planned
                    ? AutonomySessionStatus.Skipped
                    : AutonomySessionStatus.Failed,
                AutonomyStopReason.ReviewModeAutonomous,
                AutonomyPrompt.ReviewModeAutonomousMessage,
                now,
                cancellationToken);
            return true;
        }

        var loop = await loops.GetOrCreateAsync(session.ProjectId, cancellationToken);
        if (loop.Status != LoopStatus.Running)
        {
            var paused = loop.Status == LoopStatus.Paused;
            await StopSessionAsync(
                session,
                session.Status == AutonomySessionStatus.Planned
                    ? AutonomySessionStatus.Skipped
                    : AutonomySessionStatus.Failed,
                paused ? AutonomyStopReason.SupervisorPaused : AutonomyStopReason.SupervisorStopped,
                paused
                    ? "The project loop is paused; autonomy does not propose while it is not running."
                    : "The project loop is stopped; autonomy does not propose while it is not running.",
                now,
                cancellationToken);
            return true;
        }

        if (session.Status == AutonomySessionStatus.Planned)
        {
            await StartSessionAsync(session.Id, now, cancellationToken);
            session = CloneWithStatus(session, AutonomySessionStatus.Running, now);
        }

        var spend = await GetSessionSpendAsync(session, cancellationToken);
        if (session.BudgetCapUsd < 0m || spend >= Math.Max(0m, session.BudgetCapUsd))
        {
            var detail = session.BudgetCapUsd < 0m
                ? "The session budget cap is invalid (negative); no proposal may be created."
                : $"The session budget cap of ${FormatMoney(session.BudgetCapUsd)} is exhausted: ${FormatMoney(spend)} spent by terminal runs.";
            await StopSessionAsync(
                session,
                AutonomySessionStatus.Failed,
                AutonomyStopReason.BudgetExhausted,
                detail,
                now,
                cancellationToken);
            return true;
        }

        var maxFailures = supervisorOptions.Value.MaxConsecutiveFailures;
        if (maxFailures > 0 && await HasRepeatedFailuresAsync(session, maxFailures, cancellationToken))
        {
            await StopSessionAsync(
                session,
                AutonomySessionStatus.Failed,
                AutonomyStopReason.RepeatedFailure,
                $"The last {maxFailures} terminal runs for the session all failed.",
                now,
                cancellationToken);
            return true;
        }

        var proposalCount = await db.AutonomyProposals
            .AsNoTracking()
            .CountAsync(proposal => proposal.SessionId == session.Id, cancellationToken);

        if (proposalCount >= session.MaxProposals)
        {
            return false;
        }

        var humanQueue = await CountHumanQueueAsync(session.ProjectId, cancellationToken);
        if (humanQueue > 0)
        {
            logger.LogDebug(
                "Autonomy session {SessionId} is not proposing: {HumanQueue} human task(s) are Ready, Running or Review.",
                session.Id,
                humanQueue);
            return false;
        }

        if (await HasAutonomyTaskInFlightAsync(session.Id, cancellationToken))
        {
            return false;
        }

        await CreateProposalAsync(session, project.Name, proposalCount + 1, now, cancellationToken);
        return true;
    }

    private async Task StartSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "AutonomySessions"
            SET "Status" = {AutonomySessionStatus.Running.ToString()},
                "StartedAt" = COALESCE("StartedAt", {now})
            WHERE "Id" = {sessionId}
              AND "Status" = 'Planned'
            """,
            cancellationToken);
    }

    private async Task CreateProposalAsync(
        AutonomySession session,
        string projectName,
        int ordinal,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var orchestratorRoleId = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == session.ProjectId &&
                agent.Role.Name == "Orchestrator")
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => (Guid?)agent.RoleId)
            .FirstOrDefaultAsync(cancellationToken);

        if (orchestratorRoleId is null)
        {
            await StopSessionAsync(
                session,
                AutonomySessionStatus.Failed,
                AutonomyStopReason.OrchestratorMissing,
                $"Project '{projectName}' has no Orchestrator agent; the session cannot propose work.",
                now,
                cancellationToken);
            return;
        }

        var title = AutonomyPrompt.BuildTitle(session.Objective);
        var outputLanguage = await ReadOutputLanguageAsync(cancellationToken);
        var proposal = new AutonomyProposal
        {
            Id = Guid.CreateVersion7(),
            SessionId = session.Id,
            Ordinal = ordinal,
            Title = title,
            Summary = "Autonomy proposes one small, independently verifiable improvement.",
            Rationale = session.Objective,
            Status = AutonomyProposalStatus.Submitted,
            CreatedAt = now
        };

        var goal = new TaskItem
        {
            Id = Guid.CreateVersion7(),
            ProjectId = session.ProjectId,
            RoleId = orchestratorRoleId.Value,
            Title = title,
            Description = AutonomyPrompt.RenderGoalDescription(session.Objective, outputLanguage),
            AcceptanceCriteria = AutonomyPrompt.AcceptanceCriteria,
            Status = WorkItemStatus.Ready,
            Priority = 2,
            Attempts = 0,
            MaxAttempts = 3,
            CreatedAt = now,
            AvailableAt = now,
            WorkScope = AutonomyWorkScope.ForSession(session.Id),
            AutonomySessionId = session.Id,
            AutonomyProposalId = proposal.Id
        };

        db.AutonomyProposals.Add(proposal);
        db.TaskItems.Add(goal);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, "ux_autonomy_proposals_session_ordinal"))
        {
            logger.LogInformation(
                "Autonomy session {SessionId} already has proposal ordinal {Ordinal}; no duplicate was created.",
                session.Id,
                ordinal);
            return;
        }

        await using (var update = await factory.CreateDbContextAsync(cancellationToken))
        {
            await update.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "AutonomySessions"
                SET "Status" = {AutonomySessionStatus.WaitingForDecision.ToString()},
                    "StartedAt" = COALESCE("StartedAt", {now})
                WHERE "Id" = {session.Id}
                  AND "Status" IN ('Planned', 'Running')
                """,
                cancellationToken);
        }

        signal.Signal();
        events.NotifyChanged();

        logger.LogInformation(
            "Autonomy session {SessionId} proposed '{Title}' as orchestrator goal {TaskId} (ordinal {Ordinal}).",
            session.Id,
            title,
            goal.Id,
            ordinal);
    }

    private async Task<string> ReadOutputLanguageAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await (language ?? EnglishLanguageSettingSource.Instance)
                .GetLanguageAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The persisted output language could not be read; the autonomy goal falls back to English.");
            return AtriumLanguages.Default;
        }
    }

    private async Task StopSessionAsync(
        AutonomySession session,
        AutonomySessionStatus status,
        AutonomyStopReason reason,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (AutonomySessionStateMachine.IsTerminal(session.Status))
        {
            return;
        }

        if (!AutonomySessionStateMachine.CanTransition(session.Status, status))
        {
            status = session.Status switch
            {
                AutonomySessionStatus.Planned => AutonomySessionStatus.Skipped,
                _ => AutonomySessionStatus.Failed
            };
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "AutonomySessions"
            SET "Status" = {status.ToString()},
                "StopReason" = {reason.ToString()},
                "EndedAt" = {now},
                "Error" = {detail}
            WHERE "Id" = {session.Id}
              AND "Status" IN ('Planned', 'Running', 'WaitingForDecision')
            """,
            cancellationToken);

        if (rows == 1)
        {
            await CancelQueuedAutonomyTasksAsync(
                session.Id,
                reason,
                detail,
                now,
                cancellationToken);

            // Cancelled children count as closed, so the parent goal may now be complete. The
            // same rule also reopens a stale parent while any other child is still open.
            await ReconcileGoalsSafeAsync();

            logger.LogInformation(
                "Autonomy session {SessionId} stopped as {Status} ({Reason}): {Detail}",
                session.Id,
                status,
                reason,
                detail);
            events.NotifyChanged();
        }
    }

    /// <summary>
    /// Cancels autonomy work that never started. Running and Review tasks are in flight and must
    /// finish under the normal supervisor semantics; a stopped session must not create new runs.
    /// </summary>
    private async Task CancelQueuedAutonomyTasksAsync(
        Guid sessionId,
        AutonomyStopReason reason,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var taskDetail = CapText(
            $"The autonomy session stopped ({reason}): {detail}",
            1000);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = {WorkItemStatus.Cancelled.ToString()},
                "StopReason" = {TaskStopReason.Cancelled.ToString()},
                "StopDetail" = {taskDetail},
                "CompletedAt" = {now},
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL
            WHERE "AutonomySessionId" = {sessionId}
              AND "Status" IN ('Backlog', 'Ready')
            """,
            cancellationToken);
    }

    private async Task ReconcileGoalsSafeAsync()
    {
        try
        {
            await _goalStatus.ReconcileAllAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after stopping an autonomy session failed; the supervisor tick retries the same rule.");
        }
    }

    private async Task<AutonomySessionView> PersistRefusedSessionAsync(
        Guid projectId,
        string projectName,
        StartAutonomySessionRequest request,
        AutonomyStopReason reason,
        string message,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var options = autonomyOptions.Value;
        var duration = Math.Clamp(
            request.DurationMinutes ?? options.DefaultDurationMinutes,
            1,
            480);
        var maxProposals = Math.Clamp(
            request.MaxProposals ?? options.DefaultMaxProposals,
            0,
            10);
        var budgetCap = Math.Max(0m, request.BudgetCapUsd ?? options.DefaultBudgetCapUsd);

        var session = await PersistSessionAsync(
            projectId,
            NormalizeObjective(request.Objective, projectName),
            duration,
            maxProposals,
            budgetCap,
            AutonomySessionStatus.Skipped,
            reason,
            message,
            startedAt: now,
            endedAt: now,
            now,
            cancellationToken);

        events.NotifyChanged();
        return session;
    }

    private async Task<AutonomySessionView> PersistSessionAsync(
        Guid projectId,
        string objective,
        int durationMinutes,
        int maxProposals,
        decimal budgetCapUsd,
        AutonomySessionStatus status,
        AutonomyStopReason? stopReason,
        string? error,
        DateTimeOffset? startedAt,
        DateTimeOffset? endedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var session = new AutonomySession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            ScheduleId = null,
            OccurrenceKey = ManualOccurrenceKey(projectId, now),
            ScheduledFor = now,
            Status = status,
            Objective = objective,
            StopReason = stopReason,
            EndsAt = now.AddMinutes(durationMinutes),
            MaxProposals = maxProposals,
            BudgetCapUsd = budgetCapUsd,
            CreatedAt = now,
            StartedAt = startedAt,
            EndedAt = endedAt,
            Error = error
        };

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.AutonomySessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return await ProjectSessionAsync(session, cancellationToken);
    }

    private async Task<AutonomySessionView> ReadSessionViewAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.AutonomySessions
            .AsNoTracking()
            .SingleAsync(row => row.Id == sessionId, cancellationToken);
        return await ProjectSessionAsync(session, cancellationToken);
    }

    private async Task<AutonomySessionView> ProjectSessionAsync(
        AutonomySession session,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var proposalCount = await db.AutonomyProposals
            .AsNoTracking()
            .CountAsync(proposal => proposal.SessionId == session.Id, cancellationToken);
        var spend = await GetSessionSpendAsync(session, cancellationToken);

        return new AutonomySessionView(
            session.Id,
            session.ProjectId,
            session.ScheduleId,
            session.Objective,
            session.Status,
            session.StopReason,
            session.Error,
            session.Summary,
            session.ScheduledFor,
            session.EndsAt,
            session.CreatedAt,
            session.StartedAt,
            session.EndedAt,
            session.MaxProposals,
            proposalCount,
            session.BudgetCapUsd,
            spend);
    }

    private async Task<AutonomySession?> LoadActiveSessionAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.AutonomySessions
            .AsNoTracking()
            .Where(session => session.ProjectId == projectId &&
                ActiveSessionStatuses.Contains(session.Status))
            .OrderByDescending(session => session.CreatedAt)
            .ThenByDescending(session => session.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<AutonomyProjectStatus?> BuildStatusAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.Id, row.Name, row.ReviewMode })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return null;
        }

        var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
        var recent = await db.AutonomySessions
            .AsNoTracking()
            .Where(session => session.ProjectId == projectId)
            .OrderByDescending(session => session.CreatedAt)
            .ThenByDescending(session => session.Id)
            .Take(10)
            .ToListAsync(cancellationToken);

        var views = new List<AutonomySessionView>(recent.Count);
        foreach (var session in recent)
        {
            views.Add(await ProjectSessionAsync(session, cancellationToken));
        }

        var active = views.FirstOrDefault(view => ActiveSessionStatuses.Contains(view.Status));
        var humanQueue = await CountHumanQueueAsync(projectId, cancellationToken);
        var canStart = project.ReviewMode == ReviewMode.Human && active is null;
        var blocking = project.ReviewMode == ReviewMode.Human
            ? null
            : AutonomyPrompt.ReviewModeAutonomousMessage;

        return new AutonomyProjectStatus(
            project.Id,
            project.Name,
            project.ReviewMode,
            loop.Status,
            active,
            views,
            humanQueue,
            canStart,
            blocking);
    }

    private async Task<int> CountHumanQueueAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.TaskItems
            .AsNoTracking()
            .CountAsync(task => task.ProjectId == projectId
                && task.AutonomySessionId == null
                && task.AutonomyProposalId == null
                && (task.WorkScope == null
                    || !task.WorkScope.StartsWith(AutonomyWorkScope.Prefix))
                && HumanQueueStatuses.Contains(task.Status),
                cancellationToken);
    }

    private async Task<bool> HasAutonomyTaskInFlightAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.TaskItems
            .AsNoTracking()
            .AnyAsync(task => task.AutonomySessionId == sessionId
                && InFlightStatuses.Contains(task.Status),
                cancellationToken);
    }

    private async Task<decimal> GetSessionSpendAsync(
        AutonomySession session,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var from = session.StartedAt ?? session.ScheduledFor;
        return await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.AutonomySessionId == session.Id
                && TerminalRunStatuses.Contains(run.Status)
                && run.StartedAt >= from)
            .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);
    }

    private async Task<bool> HasRepeatedFailuresAsync(
        AutonomySession session,
        int maxFailures,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var from = session.StartedAt ?? session.ScheduledFor;
        var infrastructureReasons = RunFailureClassifier.InfrastructureReasonNames.ToArray();
        var verifyFailedName = nameof(RunFailureReason.VerifyFailed);
        var recent = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.AutonomySessionId == session.Id
                && TerminalRunStatuses.Contains(run.Status)
                && run.StartedAt >= from)
            // Infrastructure-shaped failures (worker offline, worktree repair, locked DLL, timeout,
            // lease loss) retry on the task infrastructure budget and must not end the session's
            // loop as a repeated agent failure. Keep the same definition as the project loop.
            .Where(run => run.FailureReason == null ||
                !(infrastructureReasons.Contains(run.FailureReason) ||
                  (run.FailureReason == verifyFailedName &&
                   run.Feedback != null &&
                   (run.Feedback.Contains(VerifyFailureClassifier.Msb3026Marker) ||
                    run.Feedback.Contains(VerifyFailureClassifier.Msb3027Marker)))))
            .OrderByDescending(run => run.EndedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(maxFailures)
            .Select(run => run.Status)
            .ToListAsync(cancellationToken);

        return recent.Count >= maxFailures && recent.All(status =>
            status is RunStatus.Failed or RunStatus.TimedOut or RunStatus.Cancelled);
    }

    private static DateTimeOffset OccurrenceFloor(
        AutonomySchedule schedule,
        DateTimeOffset now,
        TimeSpan grace)
    {
        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
            var local = TimeZoneInfo.ConvertTime(now, timeZone);
            var localMidnight = DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified);
            if (timeZone.IsInvalidTime(localMidnight))
            {
                localMidnight = localMidnight.AddHours(1);
            }

            var floor = new DateTimeOffset(localMidnight, timeZone.GetUtcOffset(localMidnight))
                .ToUniversalTime();

            return schedule.Recurrence switch
            {
                AutonomyRecurrence.OneOff => schedule.StartAt,
                AutonomyRecurrence.Daily => floor,
                AutonomyRecurrence.Weekly => floor.AddDays(-6),
                _ => now - grace
            };
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return schedule.Recurrence == AutonomyRecurrence.OneOff
                ? schedule.StartAt
                : now - grace;
        }
    }

    private static string ManualOccurrenceKey(Guid projectId, DateTimeOffset now) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"manual:{projectId:N}:{now.UtcTicks:D19}:{Guid.CreateVersion7():N}");

    private static string NormalizeObjective(string? objective, string projectName)
    {
        var text = objective?.Trim() ?? string.Empty;
        return text.Length == 0
            ? $"Propose one small, independently verifiable improvement for {projectName}."
            : text.Length <= 8000 ? text : text[..8000];
    }

    private static bool IsUniqueViolation(DbUpdateException exception, string constraint) =>
        exception.InnerException is PostgresException postgres
        && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        && string.Equals(postgres.ConstraintName, constraint, StringComparison.Ordinal);

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static string FormatMoney(decimal value) =>
        value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string CapText(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static AutonomySession CloneWithStatus(
        AutonomySession session,
        AutonomySessionStatus status,
        DateTimeOffset now) => new()
    {
        Id = session.Id,
        ProjectId = session.ProjectId,
        ScheduleId = session.ScheduleId,
        OccurrenceKey = session.OccurrenceKey,
        ScheduledFor = session.ScheduledFor,
        Status = status,
        Objective = session.Objective,
        StopReason = session.StopReason,
        EndsAt = session.EndsAt,
        MaxProposals = session.MaxProposals,
        BudgetCapUsd = session.BudgetCapUsd,
        CreatedAt = session.CreatedAt,
        StartedAt = session.StartedAt ?? now,
        EndedAt = session.EndedAt,
        Summary = session.Summary,
        Error = session.Error
    };
}
