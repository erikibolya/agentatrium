using System.Globalization;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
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
    TimeProvider time) : IMetricsService
{
    private const string TransitionedEventType = "task.transitioned";

    public async Task<MetricsDashboard?> GetAsync(
        MetricsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var now = time.GetUtcNow();
        var settings = await settingsStore.GetAsync(cancellationToken);
        var thresholds = settings.ToThresholds();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var projectRows = await db.Projects
            .AsNoTracking()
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

        var roles = await db.Roles
            .AsNoTracking()
            .OrderBy(role => role.Name)
            .Select(role => new MetricsRoleOption(role.Id, role.Name))
            .ToListAsync(cancellationToken);

        var agentRows = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == project.Id)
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
                run.CostUsd,
                run.Status))
            .ToListAsync(cancellationToken);

        var transitions = await LoadTransitionsAsync(
            db,
            project.Id,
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
            .SumAsync(run => (decimal?)run.CostUsd, cancellationToken) ?? 0m;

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

        var queueWaits = BuildQueueWaits(tasks, runsByTask, transitionsByTask);
        var runsInRange = runs
            .Where(run => run.StartedAt >= range.StartUtc && run.StartedAt < range.EndUtc)
            .ToArray();

        var summary = BuildSummary(
            tasks,
            completedInRange,
            runs,
            runsInRange,
            queueWaits,
            transitions,
            reviews,
            range);

        var buckets = MetricsBuckets.Build(range);
        var completedTrend = buckets
            .Select(bucket => new MetricChartPoint(
                bucket.Label,
                completedInRange.Count(task => task.CompletedAt >= bucket.StartUtc && task.CompletedAt < bucket.EndUtc),
                MetricsDisplay.Number(completedInRange.Count(task => task.CompletedAt >= bucket.StartUtc && task.CompletedAt < bucket.EndUtc))))
            .ToArray();

        var queueDepthTrend = buckets
            .Select(bucket => new MetricChartPoint(
                bucket.Label,
                CountReadyAt(tasks, transitionsByTask, bucket.EndUtc),
                CountReadyAt(tasks, transitionsByTask, bucket.EndUtc).ToString(CultureInfo.InvariantCulture)))
            .ToArray();

        var queueWaitTrend = buckets
            .Select(bucket =>
            {
                var bucketWaits = runsInRange
                    .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucket.EndUtc)
                    .Select(run => queueWaits.GetValueOrDefault(run.Id))
                    .ToArray();
                var average = bucketWaits.Length == 0 ? 0d : bucketWaits.Average(wait => wait.TotalMinutes);
                return new MetricChartPoint(
                    bucket.Label,
                    average,
                    bucketWaits.Length == 0 ? "—" : MetricsStatistics.FormatDuration(TimeSpan.FromMinutes(average)));
            })
            .ToArray();

        var costTrend = buckets
            .Select(bucket => new MetricChartPoint(
                bucket.Label,
                (double)runsInRange
                    .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucket.EndUtc)
                    .Sum(run => run.CostUsd),
                MetricsDisplay.Cost(runsInRange
                    .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucket.EndUtc)
                    .Sum(run => run.CostUsd))))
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
                queueWaits,
                range,
                now,
                thresholds))
            .ToArray();

        var hiring = relevantRoles
            .Select(role => BuildHiringEvidence(
                role,
                agentCounts.GetValueOrDefault(role.Id),
                tasks,
                runs,
                queueWaits,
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

    public Task<MetricsSettingsResult> SaveSettingsAsync(
        MetricsSettingsUpdate update,
        CancellationToken cancellationToken = default) =>
        settingsStore.SaveAsync(update, cancellationToken);

    private static async Task<IReadOnlyList<TaskTransitionRow>> LoadTransitionsAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var rows = await db.RunEvents
            .AsNoTracking()
            .Where(runEvent => runEvent.Type == TransitionedEventType &&
                               runEvent.Run.Task.ProjectId == projectId &&
                               runEvent.CreatedAt >= from &&
                               runEvent.CreatedAt < to)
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

    private static Dictionary<Guid, TimeSpan> BuildQueueWaits(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyDictionary<Guid, RunRow[]> runsByTask,
        IReadOnlyDictionary<Guid, TaskTransitionRow[]> transitionsByTask)
    {
        var taskById = tasks.ToDictionary(task => task.Id);
        var waits = new Dictionary<Guid, TimeSpan>();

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

                    var previousStop = previous.EndedAt ?? previous.StartedAt;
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

                waits[run.Id] = run.StartedAt - entry;
            }
        }

        return waits;
    }

    private static MetricStatSummary BuildSummary(
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<TaskRow> completed,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyList<RunRow> runsInRange,
        IReadOnlyDictionary<Guid, TimeSpan> queueWaits,
        IReadOnlyList<TaskTransitionRow> transitions,
        IReadOnlyList<ReviewVerdict> reviews,
        MetricsPeriodRange range)
    {
        // Transitions are loaded from the lookback window for queue-depth reconstruction and
        // queue waits, but the throughput cards must count only events inside the selected range.
        // An old Blocked/Cancelled event must not appear in today's card just because the lookback
        // reaches further back.
        var inRangeTransitions = transitions
            .Where(transition => transition.At >= range.StartUtc && transition.At < range.EndUtc)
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

        var waits = runsInRange.Select(run => queueWaits.GetValueOrDefault(run.Id)).ToArray();
        var reviewers = reviews.Count;
        var rejected = reviews.Count(verdict => verdict is ReviewVerdict.Reject or ReviewVerdict.Error);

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
            reviewers == 0 ? null : rejected * 100d / reviewers);
    }

    private static MetricRoleRow BuildRoleRow(
        MetricsRoleOption role,
        int agentCount,
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyList<RunRow> runsInRange,
        IReadOnlyDictionary<Guid, TimeSpan> queueWaits,
        MetricsPeriodRange range,
        DateTimeOffset now,
        HiringThresholds thresholds)
    {
        var roleRuns = allRuns.Where(run => run.RoleId == role.Id).ToArray();
        var roleRunsInRange = runsInRange.Where(run => run.RoleId == role.Id).ToArray();
        var roleTasks = tasks.Where(task => task.RoleId == role.Id).ToArray();
        var completed = roleTasks.Count(task => task.CompletedAt >= range.StartUtc && task.CompletedAt < range.EndUtc);
        var queueDepth = roleTasks.Count(task =>
            task.Status == WorkItemStatus.Ready && task.Attempts < task.MaxAttempts);

        var busy = roleRuns.Aggregate(
            TimeSpan.Zero,
            (total, run) => total + MetricsStatistics.Overlap(run.StartedAt, run.EndedAt, range.StartUtc, range.EndUtc));
        var capacity = agentCount > 0
            ? TimeSpan.FromTicks(range.Duration.Ticks * agentCount)
            : TimeSpan.Zero;
        var idle = capacity > busy ? capacity - busy : TimeSpan.Zero;

        var waits = roleRunsInRange
            .Select(run => queueWaits.GetValueOrDefault(run.Id))
            .ToArray();

        var capacityWaitTasks = new HashSet<Guid>();
        foreach (var run in roleRunsInRange)
        {
            var wait = queueWaits.GetValueOrDefault(run.Id);
            if (wait.TotalMinutes < thresholds.QueueWaitThresholdMinutes || agentCount <= 0)
            {
                continue;
            }

            var concurrent = roleRuns.Count(other =>
                other.Id != run.Id &&
                other.StartedAt < run.StartedAt &&
                (other.EndedAt ?? now) > run.StartedAt);
            if (concurrent >= agentCount)
            {
                capacityWaitTasks.Add(run.TaskId);
            }
        }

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
            capacityWaitTasks.Count,
            MetricsStatistics.Average(waits),
            waits.Length == 0 ? null : waits.Max(),
            busy,
            idle,
            MetricsStatistics.UtilizationPercent(busy, agentCount, range.Duration),
            completed,
            roleRunsInRange.Length,
            cost,
            completed == 0 ? null : cost / completed,
            MetricsStatistics.Average(runDurations));
    }

    private static HiringRecommendation BuildHiringEvidence(
        MetricsRoleOption role,
        int agentCount,
        IReadOnlyList<TaskRow> tasks,
        IReadOnlyList<RunRow> allRuns,
        IReadOnlyDictionary<Guid, TimeSpan> queueWaits,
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
            .Select(run => queueWaits.GetValueOrDefault(run.Id))
            .ToArray();
        var averageWait = MetricsStatistics.Average(waits) ?? TimeSpan.Zero;
        var maxWait = waits.Length == 0 ? TimeSpan.Zero : waits.Max();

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
            var dayRuns = lookbackRuns
                .Where(run => run.StartedAt >= bucket.StartUtc && run.StartedAt < bucket.EndUtc)
                .ToArray();
            if (dayRuns.Length == 0)
            {
                continue;
            }

            var dayBusy = lookbackRuns.Aggregate(
                TimeSpan.Zero,
                (total, run) => total + MetricsStatistics.Overlap(run.StartedAt, run.EndedAt, bucket.StartUtc, bucket.EndUtc));
            var dayUtilization = MetricsStatistics.UtilizationPercent(
                dayBusy,
                agentCount,
                bucket.EndUtc - bucket.StartUtc);
            var dayAverageWait = MetricsStatistics.Average(
                dayRuns.Select(run => queueWaits.GetValueOrDefault(run.Id)).ToArray());

            var utilizationOver = dayUtilization is { } percent &&
                                  percent >= thresholds.UtilizationThresholdPercent;
            var waitOver = dayAverageWait is { } wait &&
                           wait.TotalMinutes >= thresholds.QueueWaitThresholdMinutes;

            if (utilizationOver || waitOver)
            {
                overloadedDays++;
            }
        }

        var cost = lookbackRuns.Sum(run => run.CostUsd);
        var averageCostPerCompleted = completed > 0
            ? cost / completed
            : lookbackRuns.Length > 0
                ? cost / lookbackRuns.Length
                : 0m;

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
            projectSpent);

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
        "Queue wait is the run start minus the later of the last persisted Ready transition and the previous run's end. Retry backoff is included and is not separated from capacity wait.",
        "Blocked and cancelled counts come from persisted task.transitioned events; a legacy row without an event is not counted.",
        "Utilization clips run time to the selected range and divides it by the role's agent capacity (agents × range length). Busy time is actual run time, not wall-clock time from task start to Done.",
        "Cost is the persisted Run.CostUsd of runs started in the range. Cost per completed task uses completed tasks in the same range.",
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
        int MaxAttempts);

    private sealed record RunRow(
        Guid Id,
        Guid TaskId,
        Guid RoleId,
        string RoleName,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        decimal CostUsd,
        RunStatus Status);

    private sealed record TaskTransitionRow(
        Guid TaskId,
        DateTimeOffset At,
        string From,
        string To,
        string? StopReason);
}
