using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The queue read model. It derives each Ready task's wait state from the same persisted columns the
/// claim predicate uses, while <see cref="ITaskQueue.CountReadyAsync"/> supplies the authoritative
/// claimable count and next-ready time. It never claims, releases or blocks a task.
/// </summary>
public sealed class QueueQueryService(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    TimeProvider time)
{
    public async Task<QueueStatusRead> GetAsync(
        Guid projectId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var (pageSize, _) = ReadPaging.Normalize(limit, 0);
        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .Where(candidate => candidate.Id == projectId)
            .Select(candidate => new { candidate.Name, candidate.ArchivedAt })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            throw new AtriumReadException($"Project '{projectId}' was not found.");
        }

        // The claim predicate excludes archived projects, so the read model must too: an archived
        // project has no claimable row even when a persisted task is still Ready.
        var archived = project.ArchivedAt is not null;

        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId)
            .Select(task => new QueueRow
            {
                Id = task.Id,
                Title = task.Title,
                Status = task.Status,
                Priority = task.Priority,
                Role = task.Role != null ? task.Role.Name : "Unassigned",
                WorkScope = task.WorkScope,
                AgentAttempts = task.AgentAttempts,
                MaxAttempts = task.MaxAttempts,
                AvailableAt = task.AvailableAt,
                StartedAt = task.StartedAt,
                CreatedAt = task.CreatedAt,
                StopReason = task.StopReason,
                StopDetail = task.StopDetail,
                DependsOnTaskIds = task.DependsOnTaskIds,
                LatestRunId = task.Runs
                    .OrderByDescending(run => run.Attempt)
                    .ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => (Guid?)run.Id)
                    .FirstOrDefault(),
                LatestRunStatus = task.Runs
                    .OrderByDescending(run => run.Attempt)
                    .ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => (RunStatus?)run.Status)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var byId = tasks.ToDictionary(task => task.Id);
        var readyCount = await queue.CountReadyAsync(projectId, cancellationToken);
        var nextReadyAt = await queue.GetNextReadyAtAsync(projectId, cancellationToken);

        var claimable = new List<QueueTaskRead>();
        var archivedWaits = new List<QueueTaskRead>();
        var backoff = new List<QueueTaskRead>();
        var dependencyWaits = new List<QueueTaskRead>();
        var scopeWaits = new List<QueueTaskRead>();
        var attemptsExhausted = new List<QueueTaskRead>();
        var blocked = new List<QueueTaskRead>();
        var review = new List<QueueTaskRead>();
        var active = new List<QueueTaskRead>();

        foreach (var task in tasks.OrderBy(row => row.Priority).ThenBy(row => row.CreatedAt).ThenBy(row => row.Id))
        {
            switch (task.Status)
            {
                case WorkItemStatus.Blocked:
                    blocked.Add(ToQueueTask(task, byId, false, null));
                    break;

                case WorkItemStatus.Review:
                    review.Add(ToQueueTask(task, byId, false, null));
                    break;

                case WorkItemStatus.Running:
                    active.Add(ToQueueTask(task, byId, false, null));
                    break;

                case WorkItemStatus.Ready:
                {
                    var wait = WaitReason(task, byId, tasks, now);
                    if (wait is null && archived)
                    {
                        archivedWaits.Add(ToQueueTask(
                            task,
                            byId,
                            false,
                            new QueueWait(
                                QueueWaitKind.Archived,
                                "The project is archived; the queue will not claim it.")));
                    }
                    else if (wait is null)
                    {
                        claimable.Add(ToQueueTask(task, byId, true, null));
                    }
                    else
                    {
                        var queued = ToQueueTask(task, byId, false, wait);
                        switch (wait.Kind)
                        {
                            case QueueWaitKind.Backoff:
                                backoff.Add(queued);
                                break;
                            case QueueWaitKind.Dependency:
                                dependencyWaits.Add(queued);
                                break;
                            case QueueWaitKind.Scope:
                                scopeWaits.Add(queued);
                                break;
                            case QueueWaitKind.Attempts:
                                attemptsExhausted.Add(queued);
                                break;
                        }
                    }

                    break;
                }
            }
        }

        return new QueueStatusRead(
            projectId,
            project.Name,
            now,
            archived,
            readyCount,
            nextReadyAt,
            claimable.Count,
            archivedWaits.Count,
            backoff.Count,
            dependencyWaits.Count,
            scopeWaits.Count,
            attemptsExhausted.Count,
            blocked.Count,
            review.Count,
            active.Count,
            claimable.Take(pageSize).ToArray(),
            archivedWaits.Take(pageSize).ToArray(),
            backoff.Take(pageSize).ToArray(),
            dependencyWaits.Take(pageSize).ToArray(),
            scopeWaits.Take(pageSize).ToArray(),
            attemptsExhausted.Take(pageSize).ToArray(),
            blocked.Take(pageSize).ToArray(),
            review.Take(pageSize).ToArray(),
            active.Take(pageSize).ToArray());
    }

    private static QueueTaskRead ToQueueTask(
        QueueRow task,
        IReadOnlyDictionary<Guid, QueueRow> byId,
        bool claimable,
        QueueWait? wait) =>
        new(
            task.Id,
            task.Title,
            task.Status.ToString(),
            task.Priority,
            task.Role,
            task.WorkScope,
            task.AgentAttempts,
            task.MaxAttempts,
            task.AvailableAt,
            task.StartedAt,
            claimable,
            wait?.Message,
            task.StopReason?.ToString(),
            McpRedaction.Text(task.StopDetail),
            task.LatestRunId,
            task.LatestRunStatus?.ToString(),
            Dependencies(task.DependsOnTaskIds, byId));

    private static IReadOnlyList<TaskRefRead> Dependencies(
        IReadOnlyList<Guid> ids,
        IReadOnlyDictionary<Guid, QueueRow> byId) =>
        ids.Select(id => byId.TryGetValue(id, out var dependency)
            ? new TaskRefRead(dependency.Id, dependency.Title, dependency.Status.ToString())
            : new TaskRefRead(id, "[missing task]", "Missing")).ToArray();

    private static QueueWait? WaitReason(
        QueueRow task,
        IReadOnlyDictionary<Guid, QueueRow> byId,
        IReadOnlyList<QueueRow> allTasks,
        DateTimeOffset now)
    {
        if (task.AgentAttempts >= task.MaxAttempts)
        {
            return new QueueWait(
                QueueWaitKind.Attempts,
                $"Agent attempts exhausted ({task.AgentAttempts}/{task.MaxAttempts}); the queue will not claim it.");
        }

        var unfinished = Dependencies(task.DependsOnTaskIds, byId)
            .Where(dependency => dependency.Status != WorkItemStatus.Done.ToString())
            .ToArray();
        if (unfinished.Length > 0)
        {
            return new QueueWait(
                QueueWaitKind.Dependency,
                $"Waiting for dependencies: {string.Join(", ", unfinished.Select(dependency => $"{dependency.Title} ({dependency.Status})"))}.");
        }

        if (task.AvailableAt > now)
        {
            return new QueueWait(
                QueueWaitKind.Backoff,
                $"Retry backoff until {task.AvailableAt.ToUniversalTime():O}.");
        }

        if (task.WorkScope is { } scope)
        {
            var earlier = allTasks
                .Where(candidate =>
                    candidate.WorkScope == scope &&
                    candidate.Id != task.Id &&
                    Earlier(candidate, task) &&
                    candidate.Status is WorkItemStatus.Ready
                        or WorkItemStatus.Running
                        or WorkItemStatus.Review)
                .OrderBy(candidate => candidate.CreatedAt)
                .ThenBy(candidate => candidate.Id)
                .FirstOrDefault();

            if (earlier is not null)
            {
                return new QueueWait(
                    QueueWaitKind.Scope,
                    $"Waiting for earlier work in scope '{scope}': {earlier.Title} ({earlier.Status}).");
            }
        }

        return null;
    }

    private static bool Earlier(QueueRow candidate, QueueRow task) =>
        candidate.CreatedAt < task.CreatedAt ||
        (candidate.CreatedAt == task.CreatedAt && candidate.Id.CompareTo(task.Id) < 0);

    private enum QueueWaitKind
    {
        Backoff,
        Dependency,
        Scope,
        Attempts,
        Archived
    }

    private sealed record QueueWait(QueueWaitKind Kind, string Message);

    private sealed class QueueRow
    {
        public Guid Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public WorkItemStatus Status { get; init; }
        public int Priority { get; init; }
        public string Role { get; init; } = "Unassigned";
        public string? WorkScope { get; init; }
        public int AgentAttempts { get; init; }
        public int MaxAttempts { get; init; }
        public DateTimeOffset AvailableAt { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public TaskStopReason? StopReason { get; init; }
        public string? StopDetail { get; init; }
        public List<Guid> DependsOnTaskIds { get; init; } = [];
        public Guid? LatestRunId { get; init; }
        public RunStatus? LatestRunStatus { get; init; }
    }
}
