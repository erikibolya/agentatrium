using System.Globalization;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The metrics read model. It loads persisted task, run, run-event, approval and agent rows for one
/// project and derives every number on the page from them. It never uses demo data and never writes
/// on the read path; the only write is the explicit settings save.
/// </summary>
public sealed class MetricsService(
    IDbContextFactory<AtriumDbContext> factory,
    MetricsSettingsStore settingsStore,
    TimeProvider time,
    IProjectAccess? access = null) : IMetricsService
{
    private const string TransitionedEventType = "task.transitioned";

    public async Task<MetricsDashboard?> GetAsync(
        MetricsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.ProjectId is { } requested &&
            !await access.AllowsAsync(requested, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        var now = time.GetUtcNow();
        var settings = await settingsStore.GetAsync(cancellationToken);
        var thresholds = settings.ToThresholds();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var visibleProjectIds = await access.VisibleProjectIdsOrAllAsync(cancellationToken);
        if (visibleProjectIds is { Count: 0 })
        {
            return null;
        }

        var projectRows = await db.Projects
            .AsNoTracking()
            .Where(project => visibleProjectIds == null || visibleProjectIds.Contains(project.Id))
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => new
            {
                project.Id,
                project.Name,
                project.ArchivedAt,
                project.BudgetUsd
            })
            .ToListAsync(cancellationToken);

        var project = query.ProjectId is { } selectedId
            ? projectRows.FirstOrDefault(row => row.Id == selectedId)
            : projectRows.FirstOrDefault(row => row.ArchivedAt is null);

        if (project is null)
        {
            return null;
        }

        var range = MetricsPeriodResolver.Resolve(
            query.Preset,
            query.TimeZoneId,
            now,
            query.CustomFrom,
            query.CustomTo);

        var timeZone = MetricsPeriodResolver.ResolveTimeZone(range.TimeZoneId);
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
        var lookbackDays = Math.Max(1, settings.LookbackDays);
        var lookbackFirstDay = localToday.AddDays(-(lookbackDays - 1));
        var lookbackStart = MetricsPeriodResolver.StartOfLocalDay(lookbackFirstDay, timeZone);
        var dataEnd = range.EndUtc > now ? range.EndUtc : now;
        // Utilization is measured over the part of the range that has actually elapsed. A preset
        // such as Today ends in the future; an open run must stop at "now", not at midnight.
        var observedEnd = range.EndUtc < now ? range.EndUtc : now;
        var observedDuration = observedEnd > range.StartUtc ? observedEnd - range.StartUtc : TimeSpan.Zero;

        var roles = await db.Roles
            .AsNoTracking()
            .OrderBy(role => role.Name)
            .Select(role => new MetricsRoleOption(role.Id, role.Name))
            .ToListAsync(cancellationToken);

        // Hiring evidence is the permanent roster only. A temporary boost is a burst, not a hire,
        // and must never raise the agent count that the hiring projection scales from.
        var agentRows = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == project.Id
                && agent.TemporaryBoostId == null
                && agent.TemporaryUntil == null)
            .Select(agent => new { agent.RoleId })
            .ToListAsync(cancellationToken);

        var agentCounts = agentRows
            .GroupBy(agent => agent.RoleId)
            .ToDictionary(group => group.Key, group => group.Count());

        var taskQuery = db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == project.Id);

        if (query.RoleId is { } roleFilter)
        {
            taskQuery = taskQuery.Where(task => task.RoleId == roleFilter);
        }

        var tasks = await taskQuery
            .Select(task => new TaskRow(
                task.Id,
                task.RoleId,
                task.Status,
                task.CreatedAt,
                task.AvailableAt,
                task.CompletedAt,
                task.Attempts,
                task.AgentAttempts,
                task.MaxAttempts))
            .ToListAsync(cancellationToken);

        var completedInRange = tasks
            .Where(task => task.CompletedAt >= range.StartUtc && task.CompletedAt < range.EndUtc)
            .ToArray();
        var completedInRangeIds = completedInRange.Select(task => task.Id).ToHashSet();

        // Runs must cover the whole selected range, the lookback, and every run of a task that
        // completed in the range, so a long task's agent work is not lost at the window edge.
        var completedCreationFloor = completedInRange.Length == 0
            ? (DateTimeOffset?)null
            : completedInRange.Min(task => task.CreatedAt);
        var dataStart = new[] { range.StartUtc, lookbackStart, completedCreationFloor ?? range.StartUtc }
            .Min();

        var runQuery = db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == project.Id);

        if (query.RoleId is { } runRoleFilter)
        {
            runQuery = runQuery.Where(run => run.Agent.RoleId == runRoleFilter);
        }

        var runs = await runQuery
            .Where(run => (run.StartedAt < dataEnd && (run.EndedAt == null || run.EndedAt > dataStart)) ||
                          completedInRangeIds.Contains(run.TaskId))
            .Select(run => new RunRow(
                run.Id,
                run.TaskId,
                run.Agent.RoleId,
                run.Agent.Role.Name,
                run.StartedAt,
                run.EndedAt,
                run.CostUsd + run.ReviewCostUsd,
                run.Status,
                run.Attempt))
            .ToListAsync(cancellationToken);

        var transitions = await LoadTransitionsAsync(
            db,
            project.Id,
            query.RoleId,
            dataStart,
            dataEnd,
            cancellationToken);

        var reviews = await LoadReviewsAsync(
            db,
            project.Id,
            query.RoleId,
            range.StartUtc,
            range.EndUtc,
            cancellationToken);

        var projectSpent = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == project.Id)
            .SumAsync(run => (decimal?)(run.CostUsd + run.ReviewCostUsd), cancellationToken) ?? 0m;

        var taskById = tasks.ToDictionary(task => task.Id);
        var transitionsByTask = transitions
            .GroupBy(transition => transition.TaskId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(transition => transition.At).ThenBy(transition => transition.To, StringComparer.Ordinal).ToArray());

        var runsByTask = runs
            .GroupBy(run => run.TaskId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(run => run.StartedAt).ThenBy(run => run.Id).ToArray());

        var timings = BuildRunTimings(tasks, runsByTask, transitionsByTask, agentCounts, now);
        var runsInRange = runs
            .Where(run => run.StartedAt >= range.StartUtc && run.StartedAt < range.EndUtc)
            .ToArray();

        var summary = BuildSummary(
            tasks,
            completedInRange,
            runs,
            runsInRange,
            timings,
            transitions,
            reviews,
            range);

        // Buckets that have not started yet are not observed. Plotting them would repeat today's
        // state into the future, so the trends stop at the last started bucket and the current
        // bucket is measured to "now".
        var buckets = MetricsBuckets.Build(range)
            .Where(bucket => bucket.StartUtc < now)
            .ToArray();

        var completedTrend = buckets
            .Select(bucket =>
            {
                var bucketEnd = bucket.EndUtc < now ? bucket.EndUtc : now;
                var count = completedInRange.Count(task => task.CompletedAt >= bucket.StartUtc && task.CompletedAt < bucketEnd);
                return new MetricChartPoint(bucket.Label, count, MetricsDisplay.Number(count));
            })
            .ToArray();

        var queueDepthTrend = buckets
            .Select(bucket =>
            {
                var at = bucket.EndUtc < now ? bucket.EndUtc : now;
                var count = CountReadyAt(tasks, transitionsByTask, at);
                return new MetricChartPoint(bucket.Label, count, count.ToString(CultureInfo.InvariantCulture));
            })
            .ToArray();

        var queueWaitTrend = buckets
            .Select(bucket =>
            {
                var bucketEnd = bucket.EndUtc < now ? bucket.EndUtc : now;
                var bucketWaits = runsInRange
                    .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucketEnd)
                    .Select(run => timings.GetValueOrDefault(run.Id).QueueWait)
                    .ToArray();
                if (bucketWaits.Length == 0)
                {
                    // No run started in this bucket, so the average wait is undefined, not zero.
                    // The line chart draws a gap and names the bucket instead of a false zero.
                    return new MetricChartPoint(bucket.Label, 0d, "No runs started", HasValue: false);
                }

                var average = bucketWaits.Average(wait => wait.TotalMinutes);
                return new MetricChartPoint(
                    bucket.Label,
                    average,
                    MetricsStatistics.FormatDuration(TimeSpan.FromMinutes(average)));
            })
            .ToArray();

        var costTrend = buckets
            .Select(bucket =>
            {
                var bucketEnd = bucket.EndUtc < now ? bucket.EndUtc : now;
                var cost = runsInRange
                    .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucketEnd)
                    .Sum(run => run.CostUsd);
                return new MetricChartPoint(bucket.Label, (double)cost, MetricsDisplay.Cost(cost));
            })
            .ToArray();

        var relevantRoles = roles
            .Where(role => query.RoleId is not { } filter || role.Id == filter)
            .Where(role => query.RoleId is not null ||
                           agentCounts.ContainsKey(role.Id) ||
                           tasks.Any(task => task.RoleId == role.Id) ||
                           runs.Any(run => run.RoleId == role.Id))
            .ToArray();

        var roleRows = relevantRoles
            .Select(role => BuildRoleRow(
                role,
                agentCounts.GetValueOrDefault(role.Id),
                tasks,
                runs,
                runsInRange,
                timings,
                range,
                observedEnd,
                observedDuration))
            .ToArray();

        var hiring = relevantRoles
            .Select(role => BuildHiringEvidence(
                role,
                agentCounts.GetValueOrDefault(role.Id),
                tasks,
                runs,
                timings,
                range,
                lookbackStart,
                lookbackFirstDay,
                localToday,
                lookbackDays,
                now,
                projectSpent,
                project.BudgetUsd,
                thresholds,
                timeZone,
                roleRows.First(row => row.RoleId == role.Id)))
            .ToArray();

        var utilizationByRole = roleRows
            .Select(row => new MetricChartPoint(
                row.RoleName,
                row.UtilizationPercent ?? 0d,
                row.UtilizationLabel))
            .ToArray();

        var bucketLabel = range.Duration.TotalDays > 42 ? "week" : "day";

        var emptyReason = BuildEmptyReason(tasks, runs, agentRows.Count, query.RoleId, roles);

        return new MetricsDashboard(
            project.Id,
            project.Name,
            range.TimeZoneId,
            range,
            new MetricsFilterOptions(
                projectRows.Select(row => new MetricsProjectOption(row.Id, row.Name)).ToArray(),
                roles),
            query,
            summary,
            roleRows,
            completedTrend,
            queueDepthTrend,
            queueWaitTrend,
            costTrend,
            utilizationByRole,
            hiring,
            thresholds,
            emptyReason,
            BuildNotes())
        {
            BucketLabel = bucketLabel
        };
    }

    public Task<MetricsSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        settingsStore.GetAsync(cancellationToken);

    public async Task<MetricsSettingsResult> SaveSettingsAsync(
        MetricsSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return new MetricsSettingsResult(null, UiText.Messages.AdminOnly);
        }

        return await settingsStore.SaveAsync(update, cancellationToken);
    }

    private static async Task<IReadOnlyList<TaskTransitionRow>> LoadTransitionsAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? roleId,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var query = db.RunEvents
            .AsNoTracking()
            .Where(runEvent => runEvent.Type == TransitionedEventType &&
                               runEvent.Run.Task.ProjectId == projectId &&
                               runEvent.CreatedAt >= from &&
                               runEvent.CreatedAt < to);

        // The throughput cards must obey the role filter. Transition events carry no role of their
        // own, so scope them through the task's role; otherwise a Designer's cancelled task would
        // appear under a Programmer-only selection.
        if (roleId is { } roleFilter)
        {
            query = query.Where(runEvent => runEvent.Run.Task.RoleId == roleFilter);
        }

        var rows = await query
            .Select(runEvent => new { runEvent.PayloadJson, runEvent.CreatedAt })
            .ToListAsync(cancellationToken);

        var transitions = new List<TaskTransitionRow>();
        foreach (var row in rows)
        {
            var transition = ParseTransition(row.PayloadJson, row.CreatedAt);
            if (transition is not null)
            {
                transitions.Add(transition);
            }
        }

        return transitions;
    }

    private static TaskTransitionRow? ParseTransition(string payload, DateTimeOffset at)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (!root.TryGetProperty("taskId", out var taskIdElement) ||
                !taskIdElement.TryGetGuid(out var taskId) ||
                !root.TryGetProperty("to", out var toElement))
            {
                return null;
            }

            var to = toElement.GetString();
            if (string.IsNullOrWhiteSpace(to))
            {
                return null;
            }

            var from = root.TryGetProperty("from", out var fromElement)
                ? fromElement.GetString() ?? string.Empty
                : string.Empty;
            var stopReason = root.TryGetProperty("stopReason", out var stopElement)
                ? stopElement.GetString()
                : null;

            return new TaskTransitionRow(taskId, at, from, to, stopReason);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<ReviewVerdict>> LoadReviewsAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? roleId,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var query = db.Approvals
            .AsNoTracking()
            .Where(approval => approval.Kind == ReviewSchema.ReviewKind &&
                               approval.Run.Task.ProjectId == projectId &&
                               approval.CreatedAt >= from &&
                               approval.CreatedAt < to);

        if (roleId is { } filter)
        {
            query = query.Where(approval => approval.Run.Agent.RoleId == filter);
        }

        var payloads = await query
            .Select(approval => approval.PayloadJson)
            .ToListAsync(cancellationToken);

        return payloads
            .Select(payload => ReviewJson.Deserialize<ReviewApprovalPayload>(payload)?.Verdict)
            .Where(verdict => verdict is not null)
            .Select(verdict => verdict!.Value)
            .ToArray();
    }

    /// <summary>
    /// Total queue wait and the capacity part of it, per run. Total wait is the later of creation,
    /// the previous run's end and the last Ready transition; it includes retry backoff. Capacity
    /// wait is the slice of that interval in which every agent of the role was already busy, so
    /// backoff and a free-agent queue do not count as capacity evidence.
    /// </summary>
    private static Dictionary<Guid, RunTiming> BuildRunTimings(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyDictionary<Guid, RunRow[]> runsByTask,
        IReadOnlyDictionary<Guid, TaskTransitionRow[]> transitionsByTask,
        IReadOnlyDictionary<Guid, int> agentCounts,
        DateTimeOffset now)
    {
        var taskById = tasks.ToDictionary(task => task.Id);
        var timings = new Dictionary<Guid, RunTiming>();
        var runById = new Dictionary<Guid, RunRow>();

        foreach (var (taskId, taskRuns) in runsByTask)
        {
            if (!taskById.TryGetValue(taskId, out var task))
            {
                continue;
            }

            transitionsByTask.TryGetValue(taskId, out var transitions);

            foreach (var run in taskRuns)
            {
                var previousEnd = task.CreatedAt;
                foreach (var previous in taskRuns)
                {
                    if (previous.Id == run.Id)
                    {
                        continue;
                    }

                    var previousStop = previous.EndedAt ?? (previous.StartedAt < now ? now : previous.StartedAt);
                    if (previous.StartedAt <= run.StartedAt && previousStop > previousEnd)
                    {
                        previousEnd = previousStop;
                    }
                }

                var readyAt = transitions?
                    .Where(transition => transition.At <= run.StartedAt &&
                                         string.Equals(transition.To, nameof(WorkItemStatus.Ready), StringComparison.OrdinalIgnoreCase))
                    .Select(transition => (DateTimeOffset?)transition.At)
                    .LastOrDefault();

                var entry = new[] { task.CreatedAt, previousEnd, readyAt ?? task.CreatedAt }.Max();
                if (entry > run.StartedAt)
                {
                    entry = run.StartedAt;
                }

                timings[run.Id] = new RunTiming(run.StartedAt - entry, TimeSpan.Zero);
                runById[run.Id] = run;
            }
        }

        foreach (var roleGroup in runById.Values.GroupBy(run => run.RoleId))
        {
            var agentCount = agentCounts.GetValueOrDefault(roleGroup.Key);
            if (agentCount <= 0)
            {
                continue;
            }

            var saturated = BuildSaturatedIntervals(roleGroup, agentCount, now);
            if (saturated.Count == 0)
            {
                continue;
            }

            foreach (var run in roleGroup)
            {
                if (!timings.TryGetValue(run.Id, out var timing))
                {
                    continue;
                }

                var waitStart = run.StartedAt - timing.QueueWait;
                var capacityWait = OverlapWith(saturated, waitStart, run.StartedAt);
                if (capacityWait > timing.QueueWait)
                {
                    capacityWait = timing.QueueWait;
                }

                timings[run.Id] = timing with { CapacityWait = capacityWait };
            }
        }

        return timings;
    }

    /// <summary>
    /// Intervals in which the role had at least <paramref name="agentCount"/> runs active. An open
    /// run is active only up to <paramref name="now"/>, never through a future range end.
    /// </summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End)> BuildSaturatedIntervals(
        IEnumerable<RunRow> runs,
        int agentCount,
        DateTimeOffset now)
    {
        var events = new List<(DateTimeOffset At, int Delta)>();
        foreach (var run in runs)
        {
            if (run.StartedAt >= now)
            {
                continue;
            }

            var end = run.EndedAt is { } ended
                ? (ended < now ? ended : now)
                : now;
            if (end <= run.StartedAt)
            {
                continue;
            }

            events.Add((run.StartedAt, +1));
            events.Add((end, -1));
        }

        // At the same instant, a finishing run frees capacity before the next one starts; sorting
        // ends before starts keeps the occupancy count honest.
        events.Sort((left, right) => left.At == right.At
            ? left.Delta.CompareTo(right.Delta)
            : left.At.CompareTo(right.At));

        var intervals = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        var active = 0;
        DateTimeOffset? saturatedSince = null;

        foreach (var (at, delta) in events)
        {
            var before = active;
            active += delta;

            if (before < agentCount && active >= agentCount)
            {
                saturatedSince = at;
            }
            else if (before >= agentCount && active < agentCount && saturatedSince is { } start)
            {
                if (at > start)
                {
                    intervals.Add((start, at));
                }

                saturatedSince = null;
            }
        }

        return intervals;
    }

    private static TimeSpan OverlapWith(
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> intervals,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        if (end <= start)
        {
            return TimeSpan.Zero;
        }

        var total = TimeSpan.Zero;
        foreach (var (intervalStart, intervalEnd) in intervals)
        {
            var from = intervalStart > start ? intervalStart : start;
            var to = intervalEnd < end ? intervalEnd : end;
            if (to > from)
            {
                total += to - from;
            }
        }

        return total;
    }

    private static MetricStatSummary BuildSummary(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<TaskRow> completed,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyList<RunRow> runsInRange,
        IReadOnlyDictionary<Guid, RunTiming> timings,
        IReadOnlyList<TaskTransitionRow> transitions,
        IReadOnlyList<ReviewVerdict> reviews,
        MetricsPeriodRange range)
    {
        // Transitions are loaded from the lookback window for queue-depth reconstruction and
        // queue waits, but the throughput cards must count only events inside the selected range.
        // An old Blocked/Cancelled event must not appear in today's card just because the lookback
        // reaches further back. The task-id guard also keeps every transition inside the loaded
        // (and therefore role-filtered) task set, so a filtered-out role cannot leak in.
        var taskIds = tasks.Select(task => task.Id).ToHashSet();
        var inRangeTransitions = transitions
            .Where(transition => transition.At >= range.StartUtc &&
                                 transition.At < range.EndUtc &&
                                 taskIds.Contains(transition.TaskId))
            .ToArray();

        var blockedTasks = inRangeTransitions
            .Where(transition => string.Equals(transition.To, nameof(WorkItemStatus.Blocked), StringComparison.OrdinalIgnoreCase))
            .Select(transition => transition.TaskId)
            .ToHashSet();

        // A legacy/hand-blocked row without an event is still visible when its latest run ended in
        // the range; the fallback never invents a timestamp for a row without that evidence.
        foreach (var task in tasks.Where(task => task.Status == WorkItemStatus.Blocked))
        {
            var latestRunEnd = runsInRange
                .Where(run => run.TaskId == task.Id)
                .Select(run => run.EndedAt)
                .Max();
            if (latestRunEnd is { } ended &&
                ended >= range.StartUtc &&
                ended < range.EndUtc &&
                !blockedTasks.Contains(task.Id))
            {
                blockedTasks.Add(task.Id);
            }
        }

        var cancelledTasks = inRangeTransitions
            .Where(transition => string.Equals(transition.To, nameof(WorkItemStatus.Cancelled), StringComparison.OrdinalIgnoreCase))
            .Select(transition => transition.TaskId)
            .ToHashSet();

        var taskDurations = completed
            .Where(task => task.CompletedAt is not null)
            .Select(task => task.CompletedAt!.Value - task.CreatedAt)
            .Where(duration => duration >= TimeSpan.Zero)
            .ToArray();

        var taskIdsWithRuns = allRuns.Select(run => run.TaskId).ToHashSet();
        var agentWorkPerTask = completed
            .Select(task => (
                TaskId: task.Id,
                Duration: allRuns
                    .Where(run => run.TaskId == task.Id && run.EndedAt is not null)
                    .Aggregate(TimeSpan.Zero, (total, run) => total + (run.EndedAt!.Value - run.StartedAt))))
            .Where(row => taskIdsWithRuns.Contains(row.TaskId))
            .Select(row => row.Duration)
            .Where(duration => duration >= TimeSpan.Zero)
            .ToArray();

        var runDurations = runsInRange
            .Where(run => run.EndedAt is not null)
            .Select(run => run.EndedAt!.Value - run.StartedAt)
            .Where(duration => duration >= TimeSpan.Zero)
            .ToArray();

        var waits = runsInRange.Select(run => timings.GetValueOrDefault(run.Id).QueueWait).ToArray();
        var reviewers = reviews.Count;
        var rejected = reviews.Count(verdict => verdict is ReviewVerdict.Reject or ReviewVerdict.Error);
        var retryRuns = runsInRange.Count(run => run.Attempt > 1);

        var created = tasks.Count(task => task.CreatedAt >= range.StartUtc && task.CreatedAt < range.EndUtc);
        var completedCount = completed.Count;
        var blockedCount = blockedTasks.Count;
        var cancelledCount = cancelledTasks.Count;
        var reviewerApproved = reviews.Count(verdict => verdict == ReviewVerdict.Approve);
        var totalCost = runsInRange.Sum(run => run.CostUsd);
        var finished = completedCount + blockedCount + cancelledCount;

        return new MetricStatSummary(
            created,
            completedCount,
            blockedCount,
            cancelledCount,
            reviewerApproved,
            runsInRange.Count,
            totalCost,
            completedCount == 0 ? null : totalCost / completedCount,
            created == 0 ? null : completedCount * 100d / created,
            finished == 0 ? null : completedCount * 100d / finished,
            MetricsStatistics.Average(taskDurations),
            MetricsStatistics.Median(taskDurations),
            MetricsStatistics.Average(agentWorkPerTask),
            MetricsStatistics.Average(waits),
            waits.Length == 0 ? null : waits.Max(),
            MetricsStatistics.Average(runDurations),
            reviewers == 0 ? null : rejected * 100d / reviewers,
            runsInRange.Count == 0 ? null : retryRuns * 100d / runsInRange.Count);
    }

    private static MetricRoleRow BuildRoleRow(
        MetricsRoleOption role,
        int agentCount,
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyList<RunRow> runsInRange,
        IReadOnlyDictionary<Guid, RunTiming> timings,
        MetricsPeriodRange range,
        DateTimeOffset observedEnd,
        TimeSpan observedDuration)
    {
        var roleRuns = allRuns.Where(run => run.RoleId == role.Id).ToArray();
        var roleRunsInRange = runsInRange.Where(run => run.RoleId == role.Id).ToArray();
        var roleTasks = tasks.Where(task => task.RoleId == role.Id).ToArray();
        var completed = roleTasks.Count(task => task.CompletedAt >= range.StartUtc && task.CompletedAt < range.EndUtc);
        // Queue depth uses the normal agent budget, never the monotonic claim sequence: an
        // infrastructure retry may raise Attempts above MaxAttempts while the task is still
        // claimable.
        var queueDepth = roleTasks.Count(task =>
            task.Status == WorkItemStatus.Ready && task.AgentAttempts < task.MaxAttempts);

        // Busy time is clipped to the elapsed part of the range. An open run ends at "now", so a
        // Today/This week/This month preset does not count the rest of the future period as busy.
        var busy = roleRuns.Aggregate(
            TimeSpan.Zero,
            (total, run) => total + MetricsStatistics.Overlap(run.StartedAt, run.EndedAt, range.StartUtc, observedEnd));
        var capacity = agentCount > 0 && observedDuration > TimeSpan.Zero
            ? TimeSpan.FromTicks(observedDuration.Ticks * agentCount)
            : TimeSpan.Zero;
        var idle = capacity > busy ? capacity - busy : TimeSpan.Zero;

        var waits = roleRunsInRange
            .Select(run => timings.GetValueOrDefault(run.Id).QueueWait)
            .ToArray();
        var capacityWaits = roleRunsInRange
            .Select(run => timings.GetValueOrDefault(run.Id).CapacityWait)
            .ToArray();

        // A task "waited because the role was at capacity" only when some part of its wait
        // overlapped a fully occupied role. Retry backoff and a free-agent queue do not count.
        var capacityWaitTasks = roleRunsInRange
            .Where(run => timings.GetValueOrDefault(run.Id).CapacityWait > TimeSpan.Zero)
            .Select(run => run.TaskId)
            .Distinct()
            .Count();

        var cost = roleRunsInRange.Sum(run => run.CostUsd);
        var runDurations = roleRunsInRange
            .Where(run => run.EndedAt is not null)
            .Select(run => run.EndedAt!.Value - run.StartedAt)
            .Where(duration => duration >= TimeSpan.Zero)
            .ToArray();

        return new MetricRoleRow(
            role.Id,
            role.Name,
            agentCount,
            queueDepth,
            capacityWaitTasks,
            MetricsStatistics.Average(waits),
            waits.Length == 0 ? null : waits.Max(),
            busy,
            idle,
            MetricsStatistics.UtilizationPercent(busy, agentCount, observedDuration),
            completed,
            roleRunsInRange.Length,
            cost,
            completed == 0 ? null : cost / completed,
            MetricsStatistics.Average(runDurations),
            MetricsStatistics.Average(capacityWaits));
    }

    private static HiringRecommendation BuildHiringEvidence(
        MetricsRoleOption role,
        int agentCount,
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyDictionary<Guid, RunTiming> timings,
        MetricsPeriodRange range,
        DateTimeOffset lookbackStart,
        DateOnly lookbackFirstDay,
        DateOnly localToday,
        int lookbackDays,
        DateTimeOffset now,
        decimal projectSpent,
        decimal projectBudget,
        HiringThresholds thresholds,
        TimeZoneInfo timeZone,
        MetricRoleRow roleRow)
    {
        var roleTasks = tasks.Where(task => task.RoleId == role.Id).ToArray();
        var roleRuns = allRuns.Where(run => run.RoleId == role.Id).ToArray();
        var lookbackRuns = roleRuns.Where(run => run.StartedAt >= lookbackStart && run.StartedAt <= now).ToArray();
        var completed = roleTasks.Count(task => task.CompletedAt >= lookbackStart && task.CompletedAt <= now);
        var lookbackDuration = now - lookbackStart;
        var busy = roleRuns.Aggregate(
            TimeSpan.Zero,
            (total, run) => total + MetricsStatistics.Overlap(run.StartedAt, run.EndedAt, lookbackStart, now));
        var utilization = MetricsStatistics.UtilizationPercent(busy, agentCount, lookbackDuration);

        var waits = lookbackRuns
            .Select(run => timings.GetValueOrDefault(run.Id).QueueWait)
            .ToArray();
        var averageWait = MetricsStatistics.Average(waits) ?? TimeSpan.Zero;
        var maxWait = waits.Length == 0 ? TimeSpan.Zero : waits.Max();

        // Capacity evidence only: the slice of each wait in which every agent of the role was
        // busy. Retry backoff between attempts is explicitly not a capacity signal.
        var capacityWaits = lookbackRuns
            .Select(run => timings.GetValueOrDefault(run.Id).CapacityWait)
            .ToArray();
        var averageCapacityWait = MetricsStatistics.Average(capacityWaits) ?? TimeSpan.Zero;
        var capacityWaitRuns = lookbackRuns.Count(run =>
            timings.GetValueOrDefault(run.Id).CapacityWait > TimeSpan.Zero);

        var buckets = MetricsBuckets.Build(
            new MetricsPeriodRange(
                MetricsPeriodPreset.Custom,
                lookbackStart,
                now,
                lookbackFirstDay,
                localToday.AddDays(1),
                timeZone.Id),
            maxDailyBuckets: 400);

        var overloadedDays = 0;
        foreach (var bucket in buckets)
        {
            // The current day is measured only to now. A full 24-hour denominator would hide an
            // overload that is already visible in the elapsed part of the day.
            var dayEnd = bucket.EndUtc < now ? bucket.EndUtc : now;
            var dayWindow = dayEnd > bucket.StartUtc ? dayEnd - bucket.StartUtc : TimeSpan.Zero;
            var dayRuns = lookbackRuns
                .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < dayEnd)
                .ToArray();
            if (dayRuns.Length == 0)
            {
                continue;
            }

            var dayBusy = lookbackRuns.Aggregate(
                TimeSpan.Zero,
                (total, run) => total + MetricsStatistics.Overlap(run.StartedAt, run.EndedAt, bucket.StartUtc, dayEnd));
            var dayUtilization = MetricsStatistics.UtilizationPercent(
                dayBusy,
                agentCount,
                dayWindow);
            var dayAverageCapacityWait = MetricsStatistics.Average(
                dayRuns.Select(run => timings.GetValueOrDefault(run.Id).CapacityWait).ToArray());

            var utilizationOver = dayUtilization is { } percent &&
                                  percent >= thresholds.UtilizationThresholdPercent;
            var waitOver = dayAverageCapacityWait is { } wait &&
                           wait.TotalMinutes >= thresholds.QueueWaitThresholdMinutes;

            if (utilizationOver || waitOver)
            {
                overloadedDays++;
            }
        }

        var cost = lookbackRuns.Sum(run => run.CostUsd);
        // Cost per *completed* task is undefined when nothing completed in the lookback. Falling
        // back to cost ÷ runs would report a per-run number under a per-completion label, so the
        // card shows "—" instead.
        decimal? averageCostPerCompleted = completed > 0 ? cost / completed : null;

        var evidence = new RoleHiringEvidence(
            role.Id,
            role.Name,
            agentCount,
            completed,
            lookbackRuns.Length,
            roleRow.QueueDepth,
            utilization,
            averageWait,
            maxWait,
            overloadedDays,
            lookbackDays,
            averageCostPerCompleted,
            cost,
            lookbackDuration,
            range.Duration,
            roleRow.Cost,
            projectBudget,
            projectSpent,
            averageCapacityWait,
            capacityWaitRuns);

        return HiringRecommendationCalculator.Evaluate(evidence, thresholds);
    }

    private static int CountReadyAt(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyDictionary<Guid, TaskTransitionRow[]> transitionsByTask,
        DateTimeOffset at)
    {
        var count = 0;
        foreach (var task in tasks)
        {
            if (task.CreatedAt >= at)
            {
                continue;
            }

            transitionsByTask.TryGetValue(task.Id, out var transitions);
            var status = StatusAt(task, transitions, at);
            if (status == WorkItemStatus.Ready)
            {
                count++;
            }
        }

        return count;
    }

    private static WorkItemStatus? StatusAt(
        TaskRow task,
        TaskTransitionRow[]? transitions,
        DateTimeOffset at)
    {
        if (at <= task.CreatedAt)
        {
            return null;
        }

        if (transitions is not null)
        {
            for (var index = transitions.Length - 1; index >= 0; index--)
            {
                if (transitions[index].At > at)
                {
                    continue;
                }

                if (Enum.TryParse<WorkItemStatus>(transitions[index].To, ignoreCase: true, out var parsed))
                {
                    return parsed;
                }
            }
        }

        // No transition evidence: a currently queued row is treated as queued for the trend; any
        // other current state is not back-projected into the queue.
        return task.Status is WorkItemStatus.Ready or WorkItemStatus.Backlog
            ? task.Status
            : WorkItemStatus.Backlog;
    }

    private static string? BuildEmptyReason(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<RunRow> runs,
        int agentCount,
        Guid? roleFilter,
        IReadOnlyList<MetricsRoleOption> roles)
    {
        if (roleFilter is { } id)
        {
            var roleName = roles.FirstOrDefault(role => role.Id == id)?.Name ?? "this role";
            return tasks.Count == 0 && runs.Count == 0
                ? $"No persisted tasks or runs for {roleName} yet. Select another role or wait for work."
                : null;
        }

        return tasks.Count == 0 && runs.Count == 0 && agentCount == 0
            ? "No work has been recorded for this project yet. Metrics appear after tasks and runs are persisted."
            : null;
    }

    private static IReadOnlyList<string> BuildNotes() =>
    [
        "Task duration is CompletedAt minus CreatedAt: a task that sat in Backlog is measured from creation, not from the moment it became Ready.",
        "Queue wait is the run start minus the later of the last persisted Ready transition and the previous run's end, so retry backoff is included. Capacity wait is only the part of that interval in which every agent of the role was already busy; the two are shown separately.",
        "Blocked and cancelled counts come from persisted task.transitioned events, scoped to the selected project and role (a role filter never shows another role's failures); a legacy blocked row without an event falls back to its latest run end inside the range.",
        "Review rejection is (reject + error verdicts) ÷ verdicts in range. Retry rate is the share of runs started in range with Attempt > 1; it counts actual re-runs, not review verdicts.",
        "Utilization clips run time to the elapsed part of the range (start → now, never a future range end) and divides it by the role's agent capacity over the same elapsed window. An open run ends at now. Busy time is actual run time, not wall-clock time from task start to Done.",
        "Cost is the persisted Run.CostUsd plus Run.ReviewCostUsd of runs started in the range. Cost per completed task uses completed tasks in the same range.",
        "Trend charts stop at the last bucket that has started, and the current bucket is measured to now. Future buckets are omitted because they have not been observed; no value is back-projected into them.",
        "A queue-wait bucket with no run start is a gap, not a zero: the chart breaks the line and the screen-reader table names the bucket “No runs started”, because an average over zero runs is undefined.",
        "Cost per completed task is shown only when at least one task completed in the window. With runs but no completions the page shows “—”, never cost ÷ runs under a per-completion label.",
        "Queue depth at a past point is reconstructed from created times and persisted task transitions; rows without transition evidence use their current queued state as a documented approximation."
    ];

    private sealed record TaskRow(
        Guid Id,
        Guid? RoleId,
        WorkItemStatus Status,
        DateTimeOffset CreatedAt,
        DateTimeOffset AvailableAt,
        DateTimeOffset? CompletedAt,
        int Attempts,
        int AgentAttempts,
        int MaxAttempts);

    private sealed record RunRow(
        Guid Id,
        Guid TaskId,
        Guid RoleId,
        string RoleName,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        decimal CostUsd,
        RunStatus Status,
        int Attempt);

    private sealed record TaskTransitionRow(
        Guid TaskId,
        DateTimeOffset At,
        string From,
        string To,
        string? StopReason);

    private readonly record struct RunTiming(TimeSpan QueueWait, TimeSpan CapacityWait);
}
