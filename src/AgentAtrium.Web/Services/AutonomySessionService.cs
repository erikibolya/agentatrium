using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Read/write contract for the autonomy board surfaces. The production implementation delegates
/// writes to the supervisor runner; tests can provide a read-only stub without a database.
/// </summary>
public interface IAutonomySessionService
{
    event Action? Changed;

    Task<AutonomyBoardView?> GetBoardAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<AutonomyActionResult> StartAsync(AutonomyStartInput input, CancellationToken cancellationToken = default);

    Task<AutonomyActionResult> StopAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<AutonomySessionDetail?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The board's read/write entry point for autonomous development. The read side projects only
/// persisted sessions, proposals, tasks and reports; the write side validates input and delegates
/// to <see cref="AutonomySessionRunner"/> so the same durable rules apply to the UI and the HTTP
/// API. No session is ever assembled from a requested state.
/// </summary>
public sealed class AutonomySessionService(
    AutonomySessionRunner runner,
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null) : IAutonomySessionService
{
    private static readonly AutonomySessionStatus[] ActiveStatuses =
    [
        AutonomySessionStatus.Planned,
        AutonomySessionStatus.Running,
        AutonomySessionStatus.WaitingForDecision
    ];

    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    /// <summary>
    /// Raised after a start or stop is durably applied so the banner can re-read the same row. It
    /// carries no state itself; every listener reads the persisted board again.
    /// </summary>
    public event Action? Changed;

    /// <summary>Reads the project's persisted autonomy state, including the current linked task.</summary>
    public async Task<AutonomyBoardView?> GetBoardAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        var result = await runner.GetStatusAsync(projectId, cancellationToken);
        return result.Succeeded && result.Status is not null
            ? await BuildBoardAsync(result.Status, cancellationToken)
            : null;
    }

    /// <summary>
    /// Validates the dialog's draft and starts a one-off or recurring schedule. A review-mode or
    /// supervisor refusal is returned with its field error and the project mode is never changed.
    /// </summary>
    public async Task<AutonomyActionResult> StartAsync(
        AutonomyStartInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.ProjectId is { } requestedProjectId &&
            !await access.AllowsAsync(requestedProjectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return AutonomyActionResult.Failure(
                UiText.Messages.AdminOnly,
                [new AutonomyFieldError("project", UiText.Messages.AdminOnly)]);
        }

        var errors = Validate(input);
        if (errors.Count > 0)
        {
            return AutonomyActionResult.Failure(
                UiText.Messages.AutonomyFields,
                errors,
                input.ProjectId is { } projectId ? await GetBoardAsync(projectId, cancellationToken) : null);
        }

        // Server-side guard: a project runs one autonomy session at a time. The runner would accept
        // a second schedule, so the refusing check lives here where the dialog and any future
        // caller share it.
        if (input.ProjectId is { } guardedProjectId)
        {
            var current = await GetBoardAsync(guardedProjectId, cancellationToken);
            if (current is
                {
                    Session.Status: AutonomySessionStatus.Planned
                        or AutonomySessionStatus.Running
                        or AutonomySessionStatus.WaitingForDecision
                })
            {
                return AutonomyActionResult.Failure(
                    AutonomyMessages.ActiveSession,
                    [new AutonomyFieldError("project", AutonomyMessages.ActiveSession)],
                    current);
            }
        }

        var startLocal = input.Start!.Value;
        var endLocal = input.End!.Value;
        var timeZoneId = input.TimeZoneId!;
        var (recurrence, intervalMinutes, daysOfWeek) = ParseCadence(input.Cadence!, startLocal);

        DateTimeOffset start;
        DateTimeOffset end;
        try
        {
            start = AutonomyScheduleCalculator.ResolveLocal(startLocal, timeZoneId).ToUniversalTime();
            end = AutonomyScheduleCalculator.ResolveLocal(endLocal, timeZoneId).ToUniversalTime();
        }
        catch (ArgumentException exception)
        {
            return AutonomyActionResult.Failure(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.UnknownTimeZone, timeZoneId),
                [new AutonomyFieldError("timezone", string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.UnknownTimeZone, timeZoneId))],
                input.ProjectId is { } failedProjectId
                    ? await GetBoardAsync(failedProjectId, cancellationToken)
                    : null);
        }

        var duration = DurationFor(recurrence, intervalMinutes, start, end);
        if (recurrence == AutonomyRecurrence.OneOff && duration is < 1 or > 480)
        {
            return AutonomyActionResult.Failure(
                UiText.Messages.AutonomyOneOffDuration,
                [new AutonomyFieldError("end", UiText.Messages.AutonomyOneOffDuration)],
                input.ProjectId is { } durationProjectId
                    ? await GetBoardAsync(durationProjectId, cancellationToken)
                    : null);
        }

        var request = new StartAutonomyScheduleRequest(
            ScheduleName(startLocal),
            input.Objective?.Trim() ?? string.Empty,
            recurrence,
            timeZoneId,
            start,
            end,
            duration,
            input.MaxProposals!.Value,
            input.BudgetCapUsd!.Value,
            intervalMinutes,
            daysOfWeek);

        var result = await runner.StartScheduleAsync(
            input.ProjectId!.Value,
            request,
            ProjectLoopActors.Human,
            cancellationToken);

        var board = result.Status is not null
            ? await BuildBoardAsync(result.Status, cancellationToken)
            : null;

        if (!result.Succeeded)
        {
            var issues = result.Issues is { Count: > 0 }
                ? result.Issues
                    .Select(issue => new AutonomyFieldError(issue.Field, issue.Message))
                    .ToArray()
                : [new AutonomyFieldError("project", result.Message ?? UiText.Messages.AutonomyNotStarted)];

            return AutonomyActionResult.Failure(
                result.Message ?? UiText.Messages.AutonomyNotStarted,
                issues,
                board);
        }

        var message = result.Session is null
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ScheduleSaved, startLocal.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture))
            : UiText.Messages.AutonomyStarted;

        Changed?.Invoke();
        return AutonomyActionResult.Success(board!, result.Session?.Id, message);
    }

    /// <summary>Stops the active persisted session and re-reads the board.</summary>
    public async Task<AutonomyActionResult> StopAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return AutonomyActionResult.Failure(
                UiText.Messages.AdminOnly,
                [new AutonomyFieldError("project", UiText.Messages.AdminOnly)]);
        }

        var result = await runner.StopAsync(projectId, ProjectLoopActors.Human, cancellationToken);
        var board = result.Status is not null
            ? await BuildBoardAsync(result.Status, cancellationToken)
            : null;

        if (!result.Succeeded)
        {
            return AutonomyActionResult.Failure(
                result.Message ?? UiText.Messages.AutonomyNotStopped,
                [new AutonomyFieldError("project", result.Message ?? UiText.Messages.AutonomyNotStopped)],
                board);
        }

        Changed?.Invoke();
        return AutonomyActionResult.Success(board!, null, UiText.Messages.AutonomyStopped);
    }

    /// <summary>Reads one persisted session for the report page, or null when the id is unknown.</summary>
    public async Task<AutonomySessionDetail?> GetSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAutonomySessionAsync(sessionId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var session = await db.AutonomySessions
            .AsNoTracking()
            .Where(row => row.Id == sessionId)
            .Select(row => new
            {
                row.Id,
                row.ProjectId,
                ProjectName = row.Project.Name,
                row.Objective,
                row.Status,
                row.StopReason,
                row.Error,
                row.Summary,
                row.ScheduledFor,
                row.EndsAt,
                row.StartedAt,
                row.EndedAt,
                row.MaxProposals,
                row.BudgetCapUsd,
                TimeZoneId = row.Schedule != null ? row.Schedule.TimeZoneId : "UTC"
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (session is null)
        {
            return null;
        }

        var proposals = await db.AutonomyProposals
            .AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.Ordinal)
            .ThenBy(row => row.Id)
            .Select(row => new AutonomyProposalView(
                row.Id,
                row.Ordinal,
                row.Title,
                row.Summary,
                row.Rationale,
                row.Status,
                row.CreatedAt))
            .ToListAsync(cancellationToken);

        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(row => row.AutonomySessionId == sessionId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new AutonomyTaskView(
                row.Id,
                row.Title,
                row.Status,
                row.CreatedAt,
                row.StartedAt,
                row.CompletedAt))
            .ToListAsync(cancellationToken);

        var reports = await db.AutonomyReports
            .AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new AutonomyReportView(
                row.Id,
                row.Kind,
                row.Title,
                row.Body,
                row.CreatedAt))
            .ToListAsync(cancellationToken);

        var from = session.StartedAt ?? session.ScheduledFor;
        var spend = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.AutonomySessionId == sessionId
                && TerminalRunStatuses.Contains(run.Status)
                && run.StartedAt >= from)
            .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);

        return new AutonomySessionDetail(
            session.Id,
            session.ProjectId,
            session.ProjectName,
            session.Objective,
            session.Status,
            session.StopReason,
            session.Error,
            session.Summary,
            session.ScheduledFor,
            session.EndsAt,
            session.StartedAt,
            session.EndedAt,
            session.MaxProposals,
            proposals.Count,
            session.BudgetCapUsd,
            spend,
            tasks,
            proposals,
            reports,
            session.TimeZoneId);
    }

    private static IReadOnlyList<AutonomyFieldError> Validate(AutonomyStartInput input)
    {
        var errors = new List<AutonomyFieldError>();

        if (input.ProjectId is null || input.ProjectId == Guid.Empty)
        {
            errors.Add(new AutonomyFieldError("project", UiText.Messages.ChooseProject));
        }

        if (input.Start is null)
        {
            errors.Add(new AutonomyFieldError("start", UiText.Messages.EnterStart));
        }

        if (input.End is null)
        {
            errors.Add(new AutonomyFieldError("end", UiText.Messages.EnterEnd));
        }

        if (input.Start is { } start && input.End is { } end && end <= start)
        {
            errors.Add(new AutonomyFieldError("end", UiText.Messages.EndAfterStart));
        }

        if (string.IsNullOrWhiteSpace(input.Cadence))
        {
            errors.Add(new AutonomyFieldError("cadence", UiText.Messages.ChooseCadence));
        }
        else
        {
            var (recurrence, interval, days) = ParseCadence(input.Cadence, input.Start ?? DateTime.Now);
            if (recurrence == (AutonomyRecurrence)(-1))
            {
                errors.Add(new AutonomyFieldError("cadence", UiText.Messages.ChooseSupportedCadence));
            }
            else if (recurrence == AutonomyRecurrence.Interval && interval is null)
            {
                errors.Add(new AutonomyFieldError("cadence", UiText.Messages.ChooseSupportedCadence));
            }
            else if (recurrence == AutonomyRecurrence.Weekly && days == AutonomyWeekday.None)
            {
                errors.Add(new AutonomyFieldError("cadence", UiText.Messages.WeeklyNeedsDay));
            }
        }

        if (string.IsNullOrWhiteSpace(input.TimeZoneId))
        {
            errors.Add(new AutonomyFieldError("timezone", UiText.Messages.ChooseTimeZone));
        }
        else
        {
            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(input.TimeZoneId);
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                errors.Add(new AutonomyFieldError("timezone", string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.UnknownTimeZone, input.TimeZoneId)));
            }
        }

        if (input.BudgetCapUsd is null)
        {
            errors.Add(new AutonomyFieldError("budgetCap", UiText.Messages.EnterBudgetCap));
        }
        else if (!AutonomyScheduleLimits.IsValidBudgetCap(input.BudgetCapUsd.Value))
        {
            errors.Add(new AutonomyFieldError(
                "budgetCap",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.BudgetCapRange, AutonomyScheduleLimits.MinBudgetCapUsd, AutonomyScheduleLimits.MaxBudgetCapUsd)));
        }

        if (input.MaxProposals is null)
        {
            errors.Add(new AutonomyFieldError("maxProposals", UiText.Messages.EnterMaxProposals));
        }
        else if (!AutonomyScheduleLimits.IsValidMaxProposals(input.MaxProposals.Value))
        {
            errors.Add(new AutonomyFieldError(
                "maxProposals",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.MaxProposalsRange, AutonomyScheduleLimits.MinMaxProposals, AutonomyScheduleLimits.MaxMaxProposals)));
        }

        return errors;
    }

    private static (AutonomyRecurrence Recurrence, int? Interval, AutonomyWeekday Days) ParseCadence(
        string cadence,
        DateTime startLocal)
    {
        return cadence.Trim().ToLowerInvariant() switch
        {
            "one-off" or "oneoff" => (AutonomyRecurrence.OneOff, null, AutonomyWeekday.None),
            "interval-30" or "every-30" => (AutonomyRecurrence.Interval, 30, AutonomyWeekday.None),
            "interval-60" or "every-60" => (AutonomyRecurrence.Interval, 60, AutonomyWeekday.None),
            "daily" => (AutonomyRecurrence.Daily, null, AutonomyWeekday.None),
            "weekly" => (AutonomyRecurrence.Weekly, null, Weekday(startLocal.DayOfWeek)),
            _ => ((AutonomyRecurrence)(-1), null, AutonomyWeekday.None)
        };
    }

    private static int DurationFor(
        AutonomyRecurrence recurrence,
        int? intervalMinutes,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        var totalMinutes = Math.Max(0, (int)Math.Ceiling((end - start).TotalMinutes));
        return recurrence switch
        {
            AutonomyRecurrence.OneOff => totalMinutes,
            AutonomyRecurrence.Interval => intervalMinutes ?? 60,
            _ => Math.Clamp(totalMinutes, 1, 60)
        };
    }

    private static string ScheduleName(DateTime startLocal) =>
        $"Autonomy development · {startLocal:yyyy-MM-dd HH:mm} · {Guid.CreateVersion7().ToString("N")[..6]}";

    private static AutonomyWeekday Weekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => AutonomyWeekday.Sunday,
        DayOfWeek.Monday => AutonomyWeekday.Monday,
        DayOfWeek.Tuesday => AutonomyWeekday.Tuesday,
        DayOfWeek.Wednesday => AutonomyWeekday.Wednesday,
        DayOfWeek.Thursday => AutonomyWeekday.Thursday,
        DayOfWeek.Friday => AutonomyWeekday.Friday,
        DayOfWeek.Saturday => AutonomyWeekday.Saturday,
        _ => AutonomyWeekday.None
    };

    private async Task<AutonomyBoardView> BuildBoardAsync(
        AutonomyProjectStatus status,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var sessionViews = status.RecentSessions.ToList();
        if (status.ActiveSession is { } active && sessionViews.All(view => view.Id != active.Id))
        {
            sessionViews.Add(active);
        }

        var sessionIds = sessionViews.Select(view => view.Id).ToArray();
        List<TaskRow> tasks = sessionIds.Length == 0
            ? []
            : await db.TaskItems
                .AsNoTracking()
                .Where(task => task.AutonomySessionId != null
                    && sessionIds.Contains(task.AutonomySessionId.Value))
                .Select(task => new TaskRow(
                    task.AutonomySessionId!.Value,
                    task.Id,
                    task.Title,
                    task.Status,
                    task.CreatedAt,
                    task.StartedAt,
                    task.CompletedAt))
                .ToListAsync(cancellationToken);

        var reportCounts = sessionIds.Length == 0
            ? new Dictionary<Guid, int>()
            : await db.AutonomyReports
                .AsNoTracking()
                .Where(report => sessionIds.Contains(report.SessionId))
                .GroupBy(report => report.SessionId)
                .Select(group => new { SessionId = group.Key, Count = group.Count() })
                .ToDictionaryAsync(row => row.SessionId, row => row.Count, cancellationToken);

        // The session row stores instants; the wall-clock window the operator entered lives on the
        // schedule's IANA timezone. Read it for scheduled sessions so the banner formats the same
        // window the dialog submitted instead of the server's local zone.
        var scheduleIds = sessionViews
            .Where(view => view.ScheduleId is not null)
            .Select(view => view.ScheduleId!.Value)
            .Distinct()
            .ToArray();
        var scheduleZones = scheduleIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.AutonomySchedules
                .AsNoTracking()
                .Where(schedule => scheduleIds.Contains(schedule.Id))
                .Select(schedule => new { schedule.Id, schedule.TimeZoneId })
                .ToDictionaryAsync(row => row.Id, row => row.TimeZoneId, cancellationToken);

        var cards = sessionViews
            .Select(view => ToCard(view, tasks, reportCounts, scheduleZones))
            .ToList();

        var activeCard = status.ActiveSession is { } activeSession
            ? cards.FirstOrDefault(card => card.Id == activeSession.Id)
            : null;

        return new AutonomyBoardView(
            status.ProjectId,
            status.ProjectName,
            status.ReviewMode,
            status.LoopStatus,
            status.CanStart,
            status.BlockingMessage,
            activeCard ?? cards.FirstOrDefault(),
            cards,
            status.HumanQueueCount,
            time.GetUtcNow());
    }

    private static AutonomySessionCard ToCard(
        AutonomySessionView session,
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyDictionary<Guid, int> reportCounts,
        IReadOnlyDictionary<Guid, string> scheduleZones)
    {
        var current = ChooseCurrentTask(session, tasks);
        var timeZoneId = session.ScheduleId is { } scheduleId
            && scheduleZones.TryGetValue(scheduleId, out var zoneId)
            && !string.IsNullOrWhiteSpace(zoneId)
                ? zoneId
                : "UTC";

        return new AutonomySessionCard(
            session.Id,
            session.ProjectId,
            session.ScheduleId,
            session.Objective,
            session.Status,
            session.StopReason,
            session.StopDetail,
            session.Summary,
            session.ScheduledFor,
            session.EndsAt,
            session.StartedAt,
            session.EndedAt,
            session.MaxProposals,
            session.ProposalCount,
            session.BudgetCapUsd,
            session.SpendUsd,
            current?.Title,
            current?.Id,
            current?.Status,
            reportCounts.TryGetValue(session.Id, out var reportCount) ? reportCount : 0,
            timeZoneId);
    }

    private static TaskRow? ChooseCurrentTask(AutonomySessionView session, IReadOnlyList<TaskRow> tasks)
    {
        var mine = tasks.Where(task => task.SessionId == session.Id).ToList();
        if (mine.Count == 0)
        {
            return null;
        }

        // A run that is still working is the honest current task even after the session envelope
        // becomes terminal, because Stop deliberately lets in-flight work finish.
        var inFlight = mine
            .Where(task => task.Status is WorkItemStatus.Running or WorkItemStatus.Review)
            .OrderByDescending(task => task.StartedAt ?? task.CreatedAt)
            .ThenByDescending(task => task.CreatedAt)
            .FirstOrDefault();
        if (inFlight is not null)
        {
            return inFlight;
        }

        if (ActiveStatuses.Contains(session.Status))
        {
            var queued = mine
                .OrderBy(task => StatusPriority(task.Status))
                .ThenByDescending(task => task.StartedAt ?? task.CreatedAt)
                .ThenByDescending(task => task.CreatedAt)
                .FirstOrDefault(task => StatusPriority(task.Status) < StatusPriority(WorkItemStatus.Done));

            if (queued is not null)
            {
                return queued;
            }
        }

        return mine
            .OrderByDescending(task => task.CompletedAt ?? task.StartedAt ?? task.CreatedAt)
            .ThenByDescending(task => task.CreatedAt)
            .First();
    }

    private static int StatusPriority(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Running => 0,
        WorkItemStatus.Review => 1,
        WorkItemStatus.Ready => 2,
        WorkItemStatus.Backlog => 3,
        WorkItemStatus.Done => 4,
        WorkItemStatus.Blocked => 5,
        WorkItemStatus.Cancelled => 6,
        _ => 7
    };

    private sealed record TaskRow(
        Guid SessionId,
        Guid Id,
        string Title,
        WorkItemStatus Status,
        DateTimeOffset CreatedAt,
        DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt);
}
