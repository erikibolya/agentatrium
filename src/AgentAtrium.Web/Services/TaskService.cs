using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>One role that can own a new task in the selected project.</summary>
public sealed record TaskRoleOption(Guid RoleId, string RoleName, string AgentName);

/// <summary>Options for the board's new-task panel.</summary>
public sealed record TaskFormOptions(IReadOnlyList<TaskRoleOption> Roles);

/// <summary>Editable task fields; the component binds this object directly.</summary>
public sealed class TaskCreateInput
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AcceptanceCriteria { get; set; } = string.Empty;
    public Guid RoleId { get; set; }
    public int Priority { get; set; } = 2;
    public int MaxAttempts { get; set; } = 3;
}

/// <summary>The persisted result of a task create request.</summary>
public sealed record TaskCreateResult(bool Succeeded, Guid? TaskId, string? Error)
{
    public static TaskCreateResult Created(Guid taskId) => new(true, taskId, null);
    public static TaskCreateResult Failed(string error) => new(false, null, error);
}

/// <summary>Creates Ready tasks for the board from the UI, with the same validation the queue needs.</summary>
public interface ITaskService
{
    Task<TaskFormOptions> GetFormAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<TaskCreateResult> CreateAsync(
        Guid projectId,
        TaskCreateInput input,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TaskService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time) : ITaskService
{
    public async Task<TaskFormOptions> GetFormAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId)
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => new
            {
                agent.RoleId,
                RoleName = agent.Role.Name,
                AgentName = agent.DisplayName
            })
            .ToListAsync(cancellationToken);

        var roles = rows
            .GroupBy(row => row.RoleId)
            .Select(group => new TaskRoleOption(
                group.Key,
                group.First().RoleName,
                group.First().AgentName))
            .ToList();

        return new TaskFormOptions(roles);
    }

    public async Task<TaskCreateResult> CreateAsync(
        Guid projectId,
        TaskCreateInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var title = input.Title.Trim();
        var description = input.Description.Trim();
        var acceptance = input.AcceptanceCriteria.Trim();

        if (title.Length is 0 or > 200)
        {
            return TaskCreateResult.Failed("Title is required and must be at most 200 characters.");
        }

        if (description.Length is 0 or > 4000)
        {
            return TaskCreateResult.Failed("Description is required and must be at most 4000 characters.");
        }

        if (acceptance.Length is 0 or > 2000)
        {
            return TaskCreateResult.Failed("Acceptance criteria are required and must be at most 2000 characters.");
        }

        if (input.Priority is < 1 or > 5)
        {
            return TaskCreateResult.Failed("Priority must be between 1 (highest) and 5.");
        }

        if (input.MaxAttempts is < 1 or > 10)
        {
            return TaskCreateResult.Failed("Max attempts must be between 1 and 10.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (!await db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, cancellationToken))
        {
            return TaskCreateResult.Failed("The project no longer exists.");
        }

        var role = await db.Roles.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return TaskCreateResult.Failed("The selected role does not exist.");
        }

        var hasAgent = await db.Agents.AsNoTracking().AnyAsync(
            agent => agent.ProjectId == projectId && agent.RoleId == role.Id,
            cancellationToken);
        if (!hasAgent)
        {
            return TaskCreateResult.Failed(
                "The selected role has no agent in this project. Add an agent for the role first.");
        }

        var now = time.GetUtcNow();
        var task = new TaskItem
        {
            ProjectId = projectId,
            RoleId = role.Id,
            Title = title,
            Description = description,
            AcceptanceCriteria = acceptance,
            Status = WorkItemStatus.Ready,
            Priority = input.Priority,
            Attempts = 0,
            MaxAttempts = input.MaxAttempts,
            CreatedAt = now,
            AvailableAt = now
        };

        db.TaskItems.Add(task);
        await db.SaveChangesAsync(cancellationToken);

        return TaskCreateResult.Created(task.Id);
    }
}
