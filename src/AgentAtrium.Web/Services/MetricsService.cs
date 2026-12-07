using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Persisted operational metrics for the read-only MCP surface. The service computes from task, run
/// and agent rows; it never starts a run, changes a queue row or writes a metric table. Formulas and
/// limitations are documented in <c>docs/MCP.md</c>.
/// </summary>
public sealed class MetricsService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    SupervisorSettingsStore? settings = null)
{
    private const double TargetUtilization = 0.7;
    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    public async Task<MetricsRead> GetAsync(
        Guid? projectId,
        int windowDays,
        int targetDays,
        CancellationToken cancellationToken = default)
    {
        if (windowDays is < 1 or > 365)
        {
            throw new AtriumReadException("windowDays must be between 1 and 365.");
        }

        if (targetDays is < 1 or > 365)
        {
            throw new AtriumReadException("targetDays must be between 1 and 365.");
        }

        var end = time.GetUtcNow();
        var start = end.AddDays(-windowDays);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        string? projectName = null;
        if (projectId is { } selectedProject)
        {
            projectName = await db.Projects
                .AsNoTracking()
                .Where(project => project.Id == selectedProject)
                .Select(project => project.Name)
                .SingleOrDefaultAsync(cancellationToken);

            if (projectName is null)
            {
                throw new AtriumReadException($"Project '{selectedProject}' was not found.");
            }
        }

        var tasksQuery = db.TaskItems.AsNoTracking();
        var runsQuery = db.Runs.AsNoTracking();
        var agentsQuery = db.Agents.AsNoTracking();

        if (projectId is { } filteredProject)
        {
            tasksQuery = tasksQuery.Where(task => task.ProjectId == filteredProject);
            runsQuery = runsQuery.Where(run => run.Task.ProjectId == filteredProject);
            agentsQuery = agentsQuery.Where(agent => agent.ProjectId == filteredProject);
        }

        var tasks = await tasksQuery
            .Select(task => new
            {
                task.Id,
                task.Status,
                task.CreatedAt,
                task.StartedAt,
                task.CompletedAt
            })
            .ToListAsync(cancellationToken);

        var runs = await runsQuery
            .Select(run => new
            {
                run.Id,
                run.TaskId,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.CostUsd,
                run.Tokens
            })
            .ToListAsync(cancellationToken);

        var firstRunByTask = runs
            .GroupBy(run => run.TaskId)
            .ToDictionary(group => group.Key, group => group.Min(run => run.StartedAt));

        var agentCount = await agentsQuery.CountAsync(cancellationToken);
        var maxConcurrentRuns = settings is null
            ? SupervisorConcurrencyLimits.Default
            : (await settings.GetAsync(cancellationToken)).MaxConcurrentRuns;

        var tasksCreated = tasks.Count(task => task.CreatedAt >= start && task.CreatedAt <= end);
        var completedTasks = tasks
            .Where(task =>
                task.Status == WorkItemStatus.Done &&
                task.CompletedAt is { } completed &&
                completed >= start &&
                completed <= end)
            .ToArray();

        var runsInWindow = runs
            .Where(run => run.StartedAt >= start && run.StartedAt <= end)
            .ToArray();

        var runsSucceeded = runsInWindow.Count(run => run.Status == RunStatus.Succeeded);
        var runsFailed = runsInWindow.Count(run =>
            run.Status is RunStatus.Failed or RunStatus.TimedOut or RunStatus.Cancelled);

        var queueWaitSeconds = tasks
            .Where(task => firstRunByTask.TryGetValue(task.Id, out var first) &&
                           first >= start &&
                           first <= end)
            .Select(task => (firstRunByTask[task.Id] - task.CreatedAt).TotalSeconds)
            .Where(seconds => seconds >= 0)
            .ToArray();

        var taskWorkSeconds = completedTasks
            .Where(task => task.StartedAt is not null)
            .Select(task => (task.CompletedAt!.Value - task.StartedAt!.Value).TotalSeconds)
            .Where(seconds => seconds >= 0)
            .ToArray();

        var taskCycleSeconds = completedTasks
            .Select(task => (task.CompletedAt!.Value - task.CreatedAt).TotalSeconds)
            .Where(seconds => seconds >= 0)
            .ToArray();

        var runDurationSeconds = runsInWindow
            .Where(run => run.EndedAt is not null && TerminalRunStatuses.Contains(run.Status))
            .Select(run => (run.EndedAt!.Value - run.StartedAt).TotalSeconds)
            .Where(seconds => seconds >= 0)
            .ToArray();

        var activeRuns = runs
            .Where(run => ActiveRunStatuses.Contains(run.Status))
            .ToArray();

        var runSecondsInWindow = runsInWindow
            .Where(run => run.Status != RunStatus.Starting)
            .Select(run => OverlapSeconds(run.StartedAt, run.EndedAt ?? end, start, end))
            .Sum();

        var windowSeconds = windowDays * 86400d;
        var utilization = agentCount == 0
            ? 0d
            : runSecondsInWindow / (agentCount * windowSeconds);

        var openTasks = tasks.Count(task =>
            task.Status is not WorkItemStatus.Done and not WorkItemStatus.Cancelled);

        var completedPerDay = completedTasks.Length / (double)windowDays;
        var averageTaskWorkSeconds = taskWorkSeconds.Length > 0
            ? taskWorkSeconds.Average()
            : runDurationSeconds.Length > 0
                ? runDurationSeconds.Average()
                : 0d;

        var capacityPerAgentPerDay = averageTaskWorkSeconds > 0
            ? 86400d / averageTaskWorkSeconds * TargetUtilization
            : 0d;

        var projectedAgents = capacityPerAgentPerDay > 0 && targetDays > 0
            ? (int?)Math.Ceiling(openTasks / (capacityPerAgentPerDay * targetDays))
            : null;

        var projectedDays = capacityPerAgentPerDay > 0 && agentCount > 0
            ? openTasks / (capacityPerAgentPerDay * agentCount)
            : (double?)null;

        return new MetricsRead(
            projectId,
            projectName,
            windowDays,
            start,
            end,
            end,
            new MetricsThroughputRead(
                tasksCreated,
                completedTasks.Length,
                runsInWindow.Length,
                runsSucceeded,
                runsFailed,
                tasksCreated == 0 ? 0d : completedTasks.Length / (double)tasksCreated),
            ToDuration(queueWaitSeconds),
            ToDuration(taskWorkSeconds),
            ToDuration(taskCycleSeconds),
            ToDuration(runDurationSeconds),
            new MetricsUtilizationRead(
                agentCount,
                activeRuns.Length,
                runSecondsInWindow,
                windowSeconds,
                utilization,
                maxConcurrentRuns),
            new MetricsHiringRead(
                openTasks,
                completedPerDay,
                capacityPerAgentPerDay,
                projectedAgents,
                projectedDays,
                targetDays),
            runsInWindow.Sum(run => run.CostUsd),
            runsInWindow.Sum(run => run.Tokens));
    }

    private static double OverlapSeconds(
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd)
    {
        var start = startedAt > windowStart ? startedAt : windowStart;
        var end = endedAt < windowEnd ? endedAt : windowEnd;
        return end > start ? (end - start).TotalSeconds : 0d;
    }

    private static MetricsDurationRead ToDuration(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return new MetricsDurationRead(0, null, null, null, null);
        }

        var sorted = values.OrderBy(value => value).ToArray();
        return new MetricsDurationRead(
            sorted.Length,
            sorted.Average(),
            Percentile(sorted, 0.50),
            Percentile(sorted, 0.95),
            sorted[^1]);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var rank = percentile * (sorted.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
    }
}
