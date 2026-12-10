using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Filters for the read-only task list. An unknown enum value is a typed read error.</summary>
public sealed record TaskListQuery(
    Guid? ProjectId = null,
    string? Status = null,
    int? Priority = null,
    string? Role = null,
    Guid? ParentTaskId = null,
    string? Search = null,
    bool IncludeDone = true,
    int Limit = ReadPaging.DefaultLimit,
    int Offset = 0);

/// <summary>
/// The canonical task read model for external clients. It is deliberately separate from
/// <see cref="TaskService"/> (which creates and reprioritises tasks): every query here is
/// no-tracking and has no write path.
/// </summary>
public sealed class TaskQueryService(IDbContextFactory<AtriumDbContext> factory)
{
    private static readonly string[] TransitionTypes =
    [
        "task.transitioned",
        "task.retried",
        "task.cancelled",
        "task.delegated",
        "task.reassigned",
        "review.pending"
    ];

    public async Task<PageResult<TaskSummaryRead>> ListAsync(
        TaskListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (limit, offset) = ReadPaging.Normalize(query.Limit, query.Offset);
        var status = ParseStatus(query.Status);
        var priority = ValidatePriority(query.Priority);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var tasks = db.TaskItems.AsNoTracking();

        if (query.ProjectId is { } projectId)
        {
            tasks = tasks.Where(task => task.ProjectId == projectId);
        }

        if (status is { } selectedStatus)
        {
            tasks = tasks.Where(task => task.Status == selectedStatus);
        }
        else if (!query.IncludeDone)
        {
            tasks = tasks.Where(task =>
                task.Status != WorkItemStatus.Done &&
                task.Status != WorkItemStatus.Cancelled);
        }

        if (priority is { } selectedPriority)
        {
            tasks = tasks.Where(task => task.Priority == selectedPriority);
        }

        if (!string.IsNullOrWhiteSpace(query.Role))
        {
            var role = query.Role.Trim();
            tasks = tasks.Where(task =>
                task.Role != null && EF.Functions.ILike(task.Role.Name, role));
        }

        if (query.ParentTaskId is { } parentTaskId)
        {
            tasks = tasks.Where(task => task.ParentTaskId == parentTaskId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            foreach (var term in SearchTerms(query.Search))
            {
                var pattern = $"%{EscapeLike(term)}%";
                tasks = tasks.Where(task =>
                    EF.Functions.ILike(task.Title, pattern) ||
                    EF.Functions.ILike(task.Description, pattern) ||
                    EF.Functions.ILike(task.AcceptanceCriteria, pattern) ||
                    (task.Role != null && EF.Functions.ILike(task.Role.Name, pattern)) ||
                    (task.ParentTask != null && EF.Functions.ILike(task.ParentTask.Title, pattern)));
            }
        }

        var total = await tasks.CountAsync(cancellationToken);

        var rows = await tasks
            .OrderBy(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .Skip(offset)
            .Take(limit)
            .Select(task => new
            {
                task.Id,
                task.ProjectId,
                ProjectName = task.Project.Name,
                task.Title,
                Role = task.Role != null ? task.Role.Name : "Unassigned",
                task.Status,
                task.Priority,
                task.ParentTaskId,
                ParentTitle = task.ParentTask != null ? task.ParentTask.Title : null,
                task.WorkScope,
                task.CreatedAt,
                task.StartedAt,
                task.CompletedAt,
                task.StopReason,
                task.StopDetail,
                task.Kind,
                task.SourceDesignStudyId,
                DesignStudyId = task.DesignStudy != null
                    ? task.DesignStudy.Id
                    : task.SourceDesignStudyId,
                DesignStudyTitle = task.DesignStudy != null
                    ? task.DesignStudy.Title
                    : (task.SourceDesignStudy != null ? task.SourceDesignStudy.Title : null),
                DesignStudyStatus = task.DesignStudy != null
                    ? task.DesignStudy.Status
                    : (task.SourceDesignStudy != null ? task.SourceDesignStudy.Status : (DesignStudyStatus?)null),
                LatestRun = task.Runs
                    .OrderByDescending(run => run.Attempt)
                    .ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => new { run.Id, run.Status })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return new PageResult<TaskSummaryRead>([], total, limit, offset);
        }

        var pageIds = rows.Select(row => row.Id).ToArray();
        var childStats = await db.TaskItems
            .AsNoTracking()
            .Where(task =>
                task.ParentTaskId != null &&
                pageIds.Contains(task.ParentTaskId.Value) &&
                task.Status != WorkItemStatus.Cancelled)
            .GroupBy(task => task.ParentTaskId!.Value)
            .Select(group => new
            {
                ParentId = group.Key,
                Total = group.Count(),
                Done = group.Count(child => child.Status == WorkItemStatus.Done),
                Running = group.Count(child => child.Status == WorkItemStatus.Running)
            })
            .ToDictionaryAsync(
                row => row.ParentId,
                row => (row.Total, row.Done, row.Running),
                cancellationToken);

        var items = rows.Select(row =>
        {
            childStats.TryGetValue(row.Id, out var children);
            return new TaskSummaryRead(
                row.Id,
                row.ProjectId,
                row.ProjectName,
                row.Title,
                row.Role,
                row.Status.ToString(),
                row.Priority,
                row.ParentTaskId,
                row.ParentTitle,
                row.WorkScope,
                children.Total,
                children.Done,
                children.Running,
                row.CreatedAt,
                row.StartedAt,
                row.CompletedAt,
                row.StopReason?.ToString(),
                McpRedaction.Text(row.StopDetail),
                row.LatestRun?.Id,
                row.LatestRun?.Status.ToString(),
                row.Kind.ToString(),
                row.SourceDesignStudyId,
                row.DesignStudyId,
                row.DesignStudyTitle,
                row.DesignStudyStatus?.ToString());
        }).ToArray();

        return new PageResult<TaskSummaryRead>(items, total, limit, offset);
    }

    public async Task<TaskDetailRead> GetAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var task = await db.TaskItems
            .AsNoTracking()
            .Include(item => item.Project)
            .Include(item => item.Role)
            .Include(item => item.ParentTask)
            .Include(item => item.DesignStudy)
            .Include(item => item.SourceDesignStudy)
            .SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken);

        if (task is null)
        {
            throw new AtriumReadException($"Task '{taskId}' was not found.");
        }

        var projectTasks = await db.TaskItems
            .AsNoTracking()
            .Where(item => item.ProjectId == task.ProjectId)
            .Select(item => new
            {
                item.Id,
                item.Title,
                item.Status,
                item.DependsOnTaskIds
            })
            .ToListAsync(cancellationToken);

        var byId = projectTasks.ToDictionary(item => item.Id);
        var dependsOn = task.DependsOnTaskIds
            .Select(id => byId.TryGetValue(id, out var dependency)
                ? new TaskRefRead(dependency.Id, dependency.Title, dependency.Status.ToString())
                : new TaskRefRead(id, "[missing task]", "Missing"))
            .ToArray();

        var dependents = projectTasks
            .Where(item => item.DependsOnTaskIds.Contains(taskId))
            .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(item => new TaskRefRead(item.Id, item.Title, item.Status.ToString()))
            .ToArray();

        var runs = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(20)
            .Select(run => new
            {
                run.Id,
                run.TaskId,
                run.AgentInstanceId,
                run.Agent.DisplayName,
                run.Agent.Initials,
                run.Attempt,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.CostUsd,
                run.ReviewCostUsd,
                run.Tokens,
                run.FailureReason,
                run.CommitSha,
                run.BranchName,
                run.VerifyExitCode
            })
            .ToListAsync(cancellationToken);

        return new TaskDetailRead(
            task.Id,
            task.ProjectId,
            task.Project.Name,
            task.Title,
            task.Description,
            task.AcceptanceCriteria,
            task.Role?.Name ?? "Unassigned",
            task.Status.ToString(),
            task.Priority,
            task.ParentTaskId,
            task.ParentTask?.Title,
            task.WorkScope,
            task.CreatedAt,
            task.AvailableAt,
            task.StartedAt,
            task.CompletedAt,
            task.Attempts,
            task.AgentAttempts,
            task.MaxAttempts,
            task.InfrastructureAttempts,
            task.StopReason?.ToString(),
            McpRedaction.Text(task.StopDetail),
            dependsOn,
            dependents,
            runs.Select(run => new RunSummaryRead(
                run.Id,
                run.TaskId,
                task.Title,
                task.ProjectId,
                task.Project.Name,
                run.AgentInstanceId,
                run.DisplayName,
                run.Initials,
                run.Attempt,
                run.Status.ToString(),
                run.StartedAt,
                run.EndedAt,
                run.EndedAt is { } ended ? (ended - run.StartedAt).TotalSeconds : null,
                run.CostUsd + run.ReviewCostUsd,
                run.Tokens,
                McpRedaction.Text(run.FailureReason),
                run.CommitSha,
                run.BranchName,
                run.VerifyExitCode)).ToArray(),
            task.Kind.ToString(),
            task.SourceDesignStudyId,
            task.DesignStudy?.Id ?? task.SourceDesignStudyId,
            task.DesignStudy?.Title ?? task.SourceDesignStudy?.Title,
            task.DesignStudy?.Status.ToString() ?? task.SourceDesignStudy?.Status.ToString());
    }

    public async Task<PageResult<TaskTransitionRead>> ListTransitionsAsync(
        Guid? projectId,
        DateTimeOffset? since,
        int limit,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var (normalizedLimit, normalizedOffset) = ReadPaging.Normalize(limit, offset);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var query =
            from runEvent in db.RunEvents.AsNoTracking()
            join run in db.Runs.AsNoTracking() on runEvent.RunId equals run.Id
            join task in db.TaskItems.AsNoTracking() on run.TaskId equals task.Id
            where TransitionTypes.Contains(runEvent.Type)
            select new
            {
                runEvent.Id,
                runEvent.RunId,
                run.TaskId,
                task.Title,
                task.ProjectId,
                runEvent.Type,
                runEvent.PayloadJson,
                runEvent.CreatedAt
            };

        if (projectId is { } selectedProject)
        {
            query = query.Where(row => row.ProjectId == selectedProject);
        }

        if (since is { } from)
        {
            query = query.Where(row => row.CreatedAt >= from);
        }

        var total = await query.CountAsync(cancellationToken);

        var rows = await query
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Skip(normalizedOffset)
            .Take(normalizedLimit)
            .ToListAsync(cancellationToken);

        var items = rows.Select(row =>
        {
            var payload = ParseTransitionPayload(row.PayloadJson);
            return new TaskTransitionRead(
                row.Id,
                row.RunId,
                row.TaskId,
                row.Title,
                row.ProjectId,
                row.Type,
                payload.From,
                payload.To,
                payload.Actor,
                payload.Reason,
                McpRedaction.Text(payload.Detail),
                payload.Attempt,
                row.CreatedAt);
        }).ToArray();

        return new PageResult<TaskTransitionRead>(
            items,
            total,
            normalizedLimit,
            normalizedOffset);
    }

    private static WorkItemStatus? ParseStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Enum.TryParse<WorkItemStatus>(value.Trim(), ignoreCase: true, out var status) &&
            Enum.IsDefined(status))
        {
            return status;
        }

        throw new AtriumReadException(
            $"Unknown task status '{value}'. Valid values: {string.Join(", ", Enum.GetNames<WorkItemStatus>())}.");
    }

    private static int? ValidatePriority(int? priority)
    {
        if (priority is not { } value)
        {
            return null;
        }

        if (value is < 1 or > 5)
        {
            throw new AtriumReadException("priority must be between 1 (highest) and 5.");
        }

        return value;
    }

    private static IReadOnlyList<string> SearchTerms(string search) =>
        search.Trim()
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Take(8)
            .ToArray();

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static (string? From, string? To, string? Actor, string? Reason, string? Detail, int? Attempt)
        ParseTransitionPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return (null, null, null, null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, null, null, null);
            }

            return (
                StringProperty(root, "from"),
                StringProperty(root, "to"),
                StringProperty(root, "actor"),
                StringProperty(root, "reason"),
                StringProperty(root, "detail"),
                IntProperty(root, "attempt"));
        }
        catch (JsonException)
        {
            return (null, null, null, null, null, null);
        }
    }

    private static string? StringProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? IntProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;
}
