using System.Globalization;
using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AgentAtrium.Infrastructure.Autonomy;

/// <summary>
/// Aggregates one autonomy session into the durable <c>autonomy-report/v1</c> shape. The report is
/// built from persisted rows only: a missing branch, commit, verify result, reviewer verdict or
/// screenshot becomes the explicit <see cref="AutonomyReportSchema.Missing"/> marker, never an
/// inferred value.
/// </summary>
/// <remarks>
/// Generation is idempotent by content hash. Repeating a window-end generation with unchanged
/// inputs returns the existing version; an explicit regeneration appends a new version. The hash
/// excludes the generated time, so the content hash stays stable while the version records that
/// the report was regenerated.
/// </remarks>
public sealed class AutonomyReportService(
    IDbContextFactory<AtriumDbContext> factory,
    IReviewEvidenceStore evidence,
    TimeProvider time,
    ILogger<AutonomyReportService> logger) : IAutonomyReportService
{
    private const int MaxVersionAttempts = 3;

    /// <summary>One sweep is bounded so a large backlog never holds a single tick indefinitely.</summary>
    private const int MaxWindowEndSweepBatch = 100;

    private const string WindowEndTrigger = "window_end";
    private const string OnDemandTrigger = "on_demand";

    public async Task<AutonomyReportResult> GetAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await LoadSessionAsync(db, sessionId, tracking: false, cancellationToken);
        if (session is null)
        {
            return SessionNotFound(sessionId);
        }

        var latest = await LoadLatestReportAsync(db, sessionId, tracking: false, cancellationToken);
        if (latest is not null)
        {
            return ToView(latest);
        }

        var window = AutonomyWindow.For(session);
        if (!AutonomyWindow.HasEnded(window, time.GetUtcNow()))
        {
            return AutonomyReportResult.Failure(
                AutonomyReportError.NotReady,
                window.End is null
                    ? "The session has no window end and no on-demand report yet."
                    : $"The session window ends at {window.End:O} and no on-demand report exists yet.");
        }

        return await GenerateCoreAsync(
            sessionId,
            AutonomyReportTrigger.WindowEnd,
            forceNewVersion: false,
            cancellationToken);
    }

    public async Task<AutonomyReportResult> GenerateAtWindowEndAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await LoadSessionAsync(db, sessionId, tracking: false, cancellationToken);
        if (session is null)
        {
            return SessionNotFound(sessionId);
        }

        var window = AutonomyWindow.For(session);
        if (!AutonomyWindow.HasEnded(window, time.GetUtcNow()))
        {
            return AutonomyReportResult.Failure(
                AutonomyReportError.NotReady,
                window.End is null
                    ? "The session has no window end."
                    : $"The session window ends at {window.End:O}.");
        }

        return await GenerateCoreAsync(
            sessionId,
            AutonomyReportTrigger.WindowEnd,
            forceNewVersion: false,
            cancellationToken);
    }

    public async Task<int> GenerateDueWindowEndReportsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var due = await db.AutonomySessions
            .AsNoTracking()
            // A finalized session uses EndedAt; a session that has only reached the end of its
            // durable window uses EndsAt. Either instant is a legitimate end of window.
            .Where(session =>
                (session.EndedAt != null && session.EndedAt <= now) ||
                (session.EndedAt == null && session.EndsAt != null && session.EndsAt <= now))
            // Only sessions without a window_end version need the automatic report. An earlier
            // on-demand report must not suppress it: the window-end version records that the
            // window actually closed. A session that already has that version is skipped, so the
            // sweep is idempotent; later state changes are captured by explicit regeneration.
            .Where(session => !db.AutonomyReports.Any(report =>
                report.SessionId == session.Id && report.Trigger == WindowEndTrigger))
            .OrderBy(session => session.EndedAt)
            .ThenBy(session => session.Id)
            .Select(session => session.Id)
            .Take(MaxWindowEndSweepBatch)
            .ToArrayAsync(cancellationToken);

        var generated = 0;
        foreach (var sessionId in due)
        {
            var result = await GenerateAtWindowEndAsync(sessionId, cancellationToken);
            if (result.Succeeded)
            {
                generated++;
                continue;
            }

            logger.LogWarning(
                "Could not generate the end-of-window autonomy report for session {SessionId}: {Error} {Message}",
                sessionId,
                result.Error,
                result.Message);
        }

        return generated;
    }

    public async Task<AutonomyReportResult> RegenerateAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.AutonomySessions
                .AsNoTracking()
                .AnyAsync(session => session.Id == sessionId, cancellationToken))
        {
            return SessionNotFound(sessionId);
        }

        return await GenerateCoreAsync(
            sessionId,
            AutonomyReportTrigger.OnDemand,
            forceNewVersion: true,
            cancellationToken);
    }

    private async Task<AutonomyReportResult> GenerateCoreAsync(
        Guid sessionId,
        AutonomyReportTrigger trigger,
        bool forceNewVersion,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxVersionAttempts; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var session = await LoadSessionAsync(db, sessionId, tracking: false, cancellationToken);
            if (session is null)
            {
                return SessionNotFound(sessionId);
            }

            var generatedAt = time.GetUtcNow();
            var window = AutonomyWindow.For(session);
            var payload = await BuildPayloadAsync(session, window, generatedAt, cancellationToken);
            var contentHash = AutonomyReportJson.ContentHash(payload);

            var latest = await LoadLatestReportAsync(db, sessionId, tracking: false, cancellationToken);
            // A repeated window-end generation with unchanged inputs returns the existing
            // window-end version. An on-demand version does not count as that match: the window
            // still needs its own end-of-window version. A changed payload always gets a new
            // version even when a window-end report already exists.
            if (!forceNewVersion &&
                latest is not null &&
                string.Equals(latest.Trigger, WindowEndTrigger, StringComparison.Ordinal) &&
                string.Equals(latest.ContentHash, contentHash, StringComparison.Ordinal))
            {
                return ToView(latest);
            }

            var version = (latest?.Version ?? 0) + 1;
            var row = new AutonomyReport
            {
                SessionId = sessionId,
                Kind = AutonomyReportKind.Outcome,
                Title = $"Autonomy report v{version}",
                Body = BuildBody(payload),
                SchemaVersion = AutonomyReportSchema.Version,
                Version = version,
                ContentHash = contentHash,
                Trigger = ToTriggerValue(trigger),
                WindowStart = window.Start,
                WindowEnd = window.End,
                GeneratedAt = generatedAt,
                PayloadJson = AutonomyReportJson.Serialize(payload),
                CreatedAt = generatedAt
            };

            db.AutonomyReports.Add(row);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return ToView(row);
            }
            catch (DbUpdateException exception) when (IsVersionConflict(exception))
            {
                // Another writer inserted this version. Reload and retry with the next one.
                continue;
            }
        }

        return AutonomyReportResult.Failure(
            AutonomyReportError.Conflict,
            "Another writer repeatedly generated a report version for this session.");
    }

    private async Task<AutonomyReportPayload> BuildPayloadAsync(
        AutonomySession session,
        AutonomyWindowRange window,
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken)
    {
        var completed = session.Tasks
            .Where(task => task.Status == WorkItemStatus.Done)
            .OrderBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .ToArray();
        var blocked = session.Tasks
            .Where(task => task.Status == WorkItemStatus.Blocked)
            .OrderBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .ToArray();

        var evidenceBuilder = new EvidenceBuilder(evidence, logger);
        var completedTasks = new List<AutonomyReportTask>(completed.Length);
        var blockedTasks = new List<AutonomyReportTask>(blocked.Length);
        foreach (var task in completed)
        {
            completedTasks.Add(await BuildTaskAsync(task, evidenceBuilder, cancellationToken));
        }

        foreach (var task in blocked)
        {
            blockedTasks.Add(await BuildTaskAsync(task, evidenceBuilder, cancellationToken));
        }

        var selectedTasks = completed.Concat(blocked).ToArray();
        var reviews = completedTasks
            .Concat(blockedTasks)
            .Select(task => task.Review)
            .ToArray();
        var evidenceResult = await evidenceBuilder.BuildAsync(cancellationToken);
        var tests = selectedTasks
            .Select(task => BuildTest(task, LatestRun(task)))
            .Where(test => test is not null)
            .Select(test => test!)
            .ToArray();
        var risk = ComputeRisk(
            selectedTasks.Length,
            blockedTasks.Count,
            completedTasks,
            blockedTasks,
            evidenceResult);
        var decision = ComputeDecision(risk);

        return new AutonomyReportPayload
        {
            Schema = AutonomyReportSchema.Version,
            SessionId = session.Id,
            Window = new AutonomyReportWindow(
                FormatInstant(window.Start),
                FormatInstant(window.End)),
            Schedule = BuildSchedule(session),
            ProposalCount = session.Proposals.Count,
            CompletedTasks = completedTasks,
            BlockedTasks = blockedTasks,
            Review = AggregateReview(reviews),
            Evidence = evidenceResult,
            Tests = tests,
            Risk = risk,
            RecommendedDecision = decision,
            GeneratedAt = generatedAt
        };
    }

    private async Task<AutonomyReportTask> BuildTaskAsync(
        TaskItem task,
        EvidenceBuilder evidenceBuilder,
        CancellationToken cancellationToken)
    {
        var run = LatestRun(task);
        var review = BuildTaskReview(task, run);
        if (run is not null)
        {
            await evidenceBuilder.AddAsync(task, run, cancellationToken);
        }

        return new AutonomyReportTask(
            task.Id.ToString("D"),
            run is null ? AutonomyReportSchema.Missing : run.Id.ToString("D"),
            Text(task.Title),
            task.Status.ToString().ToLowerInvariant(),
            Text(run?.BranchName),
            Text(run?.CommitSha),
            Text(run?.VerifyCommand),
            Number(run?.VerifyExitCode),
            Number(run?.VerifyDurationMs),
            task.StopReason is null ? AutonomyReportSchema.Missing : task.StopReason.Value.ToString().ToLowerInvariant(),
            Text(task.StopDetail),
            review);
    }

    private static AutonomyReportReview BuildTaskReview(TaskItem task, Run? run)
    {
        if (run is null)
        {
            return AutonomyReportPayload.EmptyReview();
        }

        var approval = run.Approvals
            .Where(row => string.Equals(row.Kind, ReviewSchema.ReviewKind, StringComparison.Ordinal))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefault();
        if (approval is null)
        {
            return AutonomyReportPayload.EmptyReview();
        }

        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson);
        if (payload is null)
        {
            return AutonomyReportPayload.EmptyReview();
        }

        return new AutonomyReportReview(
            payload.Verdict.ToString().ToLowerInvariant(),
            Text(payload.Summary),
            payload.Findings.Select(finding => new AutonomyReportFinding(
                task.Id.ToString("D"),
                run.Id.ToString("D"),
                Text(finding.File),
                finding.Line is null ? AutonomyReportSchema.Missing : finding.Line.Value.ToString(CultureInfo.InvariantCulture),
                finding.Severity.ToString().ToLowerInvariant(),
                Text(finding.Message))).ToArray());
    }

    private static AutonomyReportTest? BuildTest(TaskItem task, Run? run)
    {
        if (run is null || string.IsNullOrWhiteSpace(run.VerifyCommand))
        {
            return null;
        }

        var status = run.VerifyExitCode switch
        {
            0 => "passed",
            null => AutonomyReportSchema.Missing,
            _ => "failed"
        };

        return new AutonomyReportTest(
            task.Id.ToString("D"),
            run.Id.ToString("D"),
            run.VerifyCommand!,
            Number(run.VerifyExitCode),
            Number(run.VerifyDurationMs),
            status);
    }

    private static AutonomyReportSchedule BuildSchedule(AutonomySession session)
    {
        var schedule = session.Schedule;
        if (schedule is null)
        {
            return AutonomyReportPayload.EmptySchedule() with
            {
                OccurrenceKey = Text(session.OccurrenceKey),
                ScheduledFor = FormatInstant(session.ScheduledFor)
            };
        }

        return new AutonomyReportSchedule(
            schedule.Id.ToString("D"),
            Text(schedule.Name),
            schedule.Recurrence.ToString().ToLowerInvariant(),
            Cadence(schedule),
            Text(schedule.TimeZoneId),
            FormatInstant(schedule.StartAt),
            FormatInstant(schedule.EndAt),
            Text(session.OccurrenceKey),
            FormatInstant(session.ScheduledFor));
    }

    private static string Cadence(AutonomySchedule schedule) => schedule.Recurrence switch
    {
        AutonomyRecurrence.OneOff => "one-off",
        AutonomyRecurrence.Daily => "daily",
        AutonomyRecurrence.Weekly => "weekly:" + Weekdays(schedule.DaysOfWeek),
        AutonomyRecurrence.Interval => $"every {schedule.IntervalMinutes?.ToString(CultureInfo.InvariantCulture) ?? AutonomyReportSchema.Missing} minutes",
        _ => AutonomyReportSchema.Missing
    };

    private static string Weekdays(AutonomyWeekday days)
    {
        if (days == AutonomyWeekday.None)
        {
            return AutonomyReportSchema.Missing;
        }

        var names = new List<string>();
        foreach (var day in Enum.GetValues<AutonomyWeekday>())
        {
            if (day == AutonomyWeekday.None || day == AutonomyWeekday.EveryDay)
            {
                continue;
            }

            if ((days & day) == day)
            {
                names.Add(day.ToString());
            }
        }

        return names.Count == 0 ? AutonomyReportSchema.Missing : string.Join(",", names);
    }

    private static AutonomyReportReview AggregateReview(IReadOnlyList<AutonomyReportReview> reviews)
    {
        var present = reviews
            .Where(review => !string.Equals(review.Verdict, AutonomyReportSchema.Missing, StringComparison.Ordinal))
            .ToArray();
        if (present.Length == 0)
        {
            return AutonomyReportPayload.EmptyReview();
        }

        var verdict = present
            .Select(review => review.Verdict)
            .OrderByDescending(RankVerdict)
            .First();
        var summary = string.Join(
            " | ",
            present
                .Select(review => review.Summary)
                .Where(value => !string.Equals(value, AutonomyReportSchema.Missing, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal));

        return new AutonomyReportReview(
            verdict,
            summary.Length == 0 ? AutonomyReportSchema.Missing : summary,
            present.SelectMany(review => review.Findings).ToArray());
    }

    private static int RankVerdict(string verdict) => verdict switch
    {
        "error" => 3,
        "reject" => 2,
        "approve" => 1,
        _ => 0
    };

    private static string ComputeRisk(
        int selectedTaskCount,
        int blockedCount,
        IReadOnlyList<AutonomyReportTask> completedTasks,
        IReadOnlyList<AutonomyReportTask> blockedTasks,
        AutonomyReportEvidence evidence)
    {
        if (selectedTaskCount == 0)
        {
            return AutonomyReportSchema.RiskUnknown;
        }

        var verdicts = completedTasks
            .Concat(blockedTasks)
            .Select(task => task.Review.Verdict)
            .ToArray();
        if (blockedCount > 0 ||
            verdicts.Any(verdict => verdict is "reject" or "error"))
        {
            return AutonomyReportSchema.RiskHigh;
        }

        var incomplete = completedTasks.Any(task =>
            string.Equals(task.Review.Verdict, AutonomyReportSchema.Missing, StringComparison.Ordinal) ||
            string.Equals(task.VerifyExitCode, AutonomyReportSchema.Missing, StringComparison.Ordinal) ||
            string.Equals(task.Branch, AutonomyReportSchema.Missing, StringComparison.Ordinal) ||
            string.Equals(task.Commit, AutonomyReportSchema.Missing, StringComparison.Ordinal));
        if (incomplete ||
            string.Equals(evidence.Status, AutonomyReportSchema.EvidenceMissing, StringComparison.Ordinal))
        {
            return AutonomyReportSchema.RiskMedium;
        }

        return AutonomyReportSchema.RiskLow;
    }

    private static string ComputeDecision(string risk) => risk switch
    {
        AutonomyReportSchema.RiskLow => AutonomyReportSchema.DecisionApprove,
        AutonomyReportSchema.RiskMedium => AutonomyReportSchema.DecisionReview,
        AutonomyReportSchema.RiskHigh => AutonomyReportSchema.DecisionReject,
        _ => AutonomyReportSchema.DecisionHold
    };

    private static string BuildBody(AutonomyReportPayload payload) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Autonomy report v1 for session {payload.SessionId:D}: {payload.CompletedTasks.Count} completed, {payload.BlockedTasks.Count} blocked; risk {payload.Risk}; recommended decision {payload.RecommendedDecision}.");

    private static Run? LatestRun(TaskItem task) =>
        task.Runs
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefault();

    private static async Task<AutonomySession?> LoadSessionAsync(
        AtriumDbContext db,
        Guid sessionId,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var query = db.AutonomySessions
            .Include(session => session.Schedule)
            .Include(session => session.Proposals)
            .Include(session => session.Tasks)
                .ThenInclude(task => task.Runs)
                    .ThenInclude(run => run.Approvals)
            .AsQueryable();
        if (!tracking)
        {
            query = query.AsNoTracking();
        }

        return await query.SingleOrDefaultAsync(session => session.Id == sessionId, cancellationToken);
    }

    private static Task<AutonomyReport?> LoadLatestReportAsync(
        AtriumDbContext db,
        Guid sessionId,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var query = db.AutonomyReports
            .Where(report => report.SessionId == sessionId)
            .OrderByDescending(report => report.Version)
            .ThenByDescending(report => report.GeneratedAt)
            .AsQueryable();
        if (!tracking)
        {
            query = query.AsNoTracking();
        }

        return query.FirstOrDefaultAsync(cancellationToken);
    }

    private static AutonomyReportResult ToView(AutonomyReport row)
    {
        var payload = AutonomyReportJson.Deserialize(row.PayloadJson);
        if (payload is null ||
            !string.Equals(row.SchemaVersion, AutonomyReportSchema.Version, StringComparison.Ordinal) ||
            !string.Equals(payload.Schema, AutonomyReportSchema.Version, StringComparison.Ordinal) ||
            payload.SessionId != row.SessionId)
        {
            // A migrated row can carry the migration's "{}" default. Deserializing it would
            // produce an empty session id and all-missing fields, so reject it instead of
            // presenting invented data; the caller can regenerate a valid version.
            return AutonomyReportResult.Failure(
                AutonomyReportError.InvalidPayload,
                $"Autonomy report version {row.Version} for session {row.SessionId} does not contain a valid {AutonomyReportSchema.Version} payload.");
        }

        return AutonomyReportResult.Success(new AutonomyReportView(
            row.Id,
            row.SessionId,
            row.Version,
            row.ContentHash,
            row.Trigger,
            payload));
    }

    private static AutonomyReportResult SessionNotFound(Guid sessionId) =>
        AutonomyReportResult.Failure(
            AutonomyReportError.SessionNotFound,
            $"No autonomy session exists with id {sessionId}.");

    private static bool IsVersionConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation
        };

    private static string ToTriggerValue(AutonomyReportTrigger trigger) =>
        trigger == AutonomyReportTrigger.WindowEnd ? WindowEndTrigger : OnDemandTrigger;

    private static string Text(string? value) =>
        string.IsNullOrWhiteSpace(value) ? AutonomyReportSchema.Missing : value;

    private static string Number(int? value) =>
        value is null ? AutonomyReportSchema.Missing : value.Value.ToString(CultureInfo.InvariantCulture);

    private static string FormatInstant(DateTimeOffset? value) =>
        value is null
            ? AutonomyReportSchema.Missing
            : value.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private sealed class EvidenceBuilder(
        IReviewEvidenceStore evidenceStore,
        ILogger logger)
    {
        private readonly List<AutonomyReportEvidenceItem> _items = [];
        private bool _failed;

        public async Task AddAsync(
            TaskItem task,
            Run run,
            CancellationToken cancellationToken)
        {
            try
            {
                var screenshots = await evidenceStore.ListAsync(run.Id, cancellationToken);
                foreach (var screenshot in screenshots)
                {
                    var file = await evidenceStore.OpenAsync(run.Id, screenshot.FileName, cancellationToken);
                    _items.Add(new AutonomyReportEvidenceItem(
                        task.Id.ToString("D"),
                        run.Id.ToString("D"),
                        screenshot.FileName,
                        screenshot.Title,
                        screenshot.Caption,
                        file?.Path ?? AutonomyReportSchema.Missing));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _failed = true;
                logger.LogWarning(
                    exception,
                    "Could not read visual evidence for run {RunId} while building the autonomy report.",
                    run.Id);
            }
        }

        public Task<AutonomyReportEvidence> BuildAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = _items
                .OrderBy(item => item.TaskId, StringComparer.Ordinal)
                .ThenBy(item => item.RunId, StringComparer.Ordinal)
                .ThenBy(item => item.File, StringComparer.Ordinal)
                .ToArray();
            var status = ordered.Length == 0 || _failed
                ? AutonomyReportSchema.EvidenceMissing
                : AutonomyReportSchema.EvidencePresent;

            return Task.FromResult(new AutonomyReportEvidence(
                status,
                ordered,
                ordered.Select(item => item.Path).ToArray()));
        }
    }
}

/// <summary>The resolved session window. A null end means the schedule has no bound and the session
/// has not ended, so the report cannot be generated at window end.</summary>
internal sealed record AutonomyWindowRange(DateTimeOffset Start, DateTimeOffset? End);

/// <summary>Resolves the session window and decides whether it has ended.</summary>
internal static class AutonomyWindow
{
    public static AutonomyWindowRange For(AutonomySession session)
    {
        var start = session.StartedAt ?? session.ScheduledFor;
        // The autonomy runner persists the durable window end on the session. Older rows and
        // manual sessions fall back to the schedule's next occurrence.
        var end = session.EndedAt ?? session.EndsAt ?? NextOccurrence(session);
        return new AutonomyWindowRange(start, end);
    }

    public static bool HasEnded(AutonomyWindowRange window, DateTimeOffset now) =>
        window.End is { } end && now >= end;

    private static DateTimeOffset? NextOccurrence(AutonomySession session)
    {
        var schedule = session.Schedule;
        if (schedule is null)
        {
            return null;
        }

        try
        {
            var until = schedule.EndAt ?? session.ScheduledFor.AddYears(5);
            if (until <= session.ScheduledFor)
            {
                return schedule.EndAt;
            }

            var occurrences = AutonomyScheduleCalculator.Resolve(
                schedule,
                session.ScheduledFor.AddTicks(1),
                until,
                1);
            return occurrences.Count > 0 ? occurrences[0].StartAt : schedule.EndAt;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return schedule.EndAt;
        }
    }
}
