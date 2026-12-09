using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using AgentAtrium.Web.Localization;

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

    /// <summary>Optional per-task budget. Null disables the cap; zero allows no spend.</summary>
    public decimal? BudgetUsd { get; set; }

    /// <summary>
    /// Opt-in Design Studio intake. When set, the submission opens a design study with a Backlog
    /// design task instead of a Ready implementation task; the admin must approve the brief first.
    /// </summary>
    public bool VisualChange { get; set; }
}

/// <summary>The persisted result of a task create request.</summary>
public sealed record TaskCreateResult(bool Succeeded, Guid? TaskId, string? Error)
{
    public static TaskCreateResult Created(Guid taskId) => new(true, taskId, null);
    public static TaskCreateResult Failed(string error) => new(false, null, error);
}

/// <summary>
/// One persisted task as the member-facing HTTP surface returns it. The project and the creator
/// are read back from the row, never from the request, so a forged form field cannot reassign them.
/// </summary>
public sealed record TaskReadResult(
    Guid Id,
    Guid ProjectId,
    Guid? RoleId,
    string Title,
    string Description,
    string AcceptanceCriteria,
    WorkItemStatus Status,
    int Priority,
    int MaxAttempts,
    decimal? BudgetUsd,
    Guid? CreatedByAccountId,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt,
    TaskKind Kind = TaskKind.Implementation,
    Guid? SourceDesignStudyId = null);

/// <summary>Why a board priority change did or did not persist.</summary>
public enum TaskPriorityOutcome
{
    /// <summary>The new priority was written.</summary>
    Updated,

    /// <summary>The requested priority is outside the 1–5 scale.</summary>
    Invalid,

    /// <summary>No task with that id exists in the project.</summary>
    NotFound,

    /// <summary>The task is Done or Cancelled, so it is no longer editable from the board.</summary>
    Terminal
}

/// <summary>
/// One priority update. <see cref="CurrentPriority"/> is the value still persisted when the change
/// was rejected, so the board can put the row back without a second read.
/// </summary>
public sealed record TaskPriorityResult(
    TaskPriorityOutcome Outcome,
    int? CurrentPriority,
    string? Error)
{
    public bool Succeeded => Outcome == TaskPriorityOutcome.Updated;

    public static TaskPriorityResult Updated(int priority) =>
        new(TaskPriorityOutcome.Updated, priority, null);

    public static TaskPriorityResult Invalid() =>
        new(TaskPriorityOutcome.Invalid, null, UiText.Messages.PriorityRange);

    public static TaskPriorityResult NotFound() =>
        new(TaskPriorityOutcome.NotFound, null, UiText.Messages.TaskGone);

    public static TaskPriorityResult Terminal(int currentPriority) =>
        new(TaskPriorityOutcome.Terminal, currentPriority,
            UiText.Messages.TaskTerminalPriority);
}

/// <summary>
/// Creates and edits tasks for the board. Priority edits keep the queue's 1–5 scale and never
/// touch a terminal task, because the queue and the board both show the persisted value.
/// </summary>
public interface ITaskService
{
    Task<TaskFormOptions> GetFormAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<TaskCreateResult> CreateAsync(
        Guid projectId,
        TaskCreateInput input,
        CancellationToken cancellationToken = default);

    Task<TaskReadResult?> GetAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default);

    Task<TaskPriorityResult> UpdatePriorityAsync(
        Guid projectId,
        Guid taskId,
        int priority,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TaskService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null,
    IDesignService? designs = null) : ITaskService
{
    public async Task<TaskFormOptions> GetFormAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return new TaskFormOptions([]);
        }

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

        if (!await access.AllowsAsync(projectId, ProjectCapability.SubmitTask, cancellationToken))
        {
            // Do not reveal whether the forged project id exists. A member outside the project
            // sees the same answer as an unknown project.
            return TaskCreateResult.Failed(UiText.Messages.ProjectGone);
        }

        var title = input.Title.Trim();
        var description = input.Description.Trim();
        var acceptance = input.AcceptanceCriteria.Trim();

        if (title.Length is 0 or > 200)
        {
            return TaskCreateResult.Failed(UiText.Messages.TaskTitleInvalid);
        }

        if (description.Length is 0 or > 4000)
        {
            return TaskCreateResult.Failed(UiText.Messages.TaskDescriptionInvalid);
        }

        if (acceptance.Length is 0 or > 2000)
        {
            return TaskCreateResult.Failed(UiText.Messages.TaskAcceptanceInvalid);
        }

        if (input.Priority is < 1 or > 5)
        {
            return TaskCreateResult.Failed(UiText.Messages.PriorityRange);
        }

        if (input.MaxAttempts is < 1 or > 10)
        {
            return TaskCreateResult.Failed(UiText.Messages.TaskMaxAttemptsInvalid);
        }

        if (input.BudgetUsd is < 0m)
        {
            return TaskCreateResult.Failed(
                UiText.Messages.BudgetNotNegative);
        }

        // A visual change is a design study, not an implementation task. The selected role is
        // deliberately ignored: the study runs as the project's Designer, and the task stays in
        // Backlog until an administrator approves the brief.
        if (input.VisualChange)
        {
            if (designs is null)
            {
                return TaskCreateResult.Failed(UiText.Design.LoadFailed);
            }

            var study = await designs.CreateAsync(
                projectId,
                new DesignCreateInput
                {
                    Title = title,
                    Brief = description,
                    AcceptanceCriteria = acceptance,
                    Priority = input.Priority,
                    BudgetUsd = input.BudgetUsd
                },
                cancellationToken: cancellationToken);

            return study.Succeeded && study.Study is { } created
                ? TaskCreateResult.Created(created.TaskId)
                : TaskCreateResult.Failed(study.Message ?? UiText.Design.SaveFailed);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (!await db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, cancellationToken))
        {
            return TaskCreateResult.Failed(UiText.Messages.ProjectGone);
        }

        var role = await db.Roles.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return TaskCreateResult.Failed(UiText.Messages.RoleGone);
        }

        var activeAt = DateTimeOffset.UtcNow;
        var hasAgent = await db.Agents.AsNoTracking().AnyAsync(
            agent => agent.ProjectId == projectId
                && agent.RoleId == role.Id
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > activeAt)
                && (agent.TemporaryBoostId == null
                    || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active),
            cancellationToken);
        if (!hasAgent)
        {
            return TaskCreateResult.Failed(
                UiText.Messages.RoleMissingAgent);
        }

        // The project comes from the caller's active project, and the creator is the authenticated
        // account. Neither is accepted from the form body; the server writes both for audit.
        var creatorId = access is null ? null : await access.GetAccountIdAsync(cancellationToken);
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
            BudgetUsd = input.BudgetUsd,
            OwnerAccountId = creatorId,
            CreatedByAccountId = creatorId,
            CreatedAt = now,
            AvailableAt = now
        };

        db.TaskItems.Add(task);
        await db.SaveChangesAsync(cancellationToken);

        return TaskCreateResult.Created(task.Id);
    }

    public async Task<TaskReadResult?> GetAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            // A non-member gets the same answer as an unknown project.
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId && task.ProjectId == projectId)
            .Select(task => new TaskReadResult(
                task.Id,
                task.ProjectId,
                task.RoleId,
                task.Title,
                task.Description,
                task.AcceptanceCriteria,
                task.Status,
                task.Priority,
                task.MaxAttempts,
                task.BudgetUsd,
                task.CreatedByAccountId,
                task.CreatedAt,
                task.AvailableAt,
                task.Kind,
                task.SourceDesignStudyId))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<TaskPriorityResult> UpdatePriorityAsync(
        Guid projectId,
        Guid taskId,
        int priority,
        CancellationToken cancellationToken = default)
    {
        if (priority is < 1 or > 5)
        {
            return TaskPriorityResult.Invalid();
        }

        if (!await access.AllowsAsync(projectId, ProjectCapability.SubmitTask, cancellationToken))
        {
            return TaskPriorityResult.NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // The project id is part of the lookup: a board row can only change its own project's task.
        var task = await db.TaskItems.SingleOrDefaultAsync(
            candidate => candidate.Id == taskId && candidate.ProjectId == projectId,
            cancellationToken);

        if (task is null)
        {
            return TaskPriorityResult.NotFound();
        }

        if (task.Status is WorkItemStatus.Done or WorkItemStatus.Cancelled)
        {
            return TaskPriorityResult.Terminal(task.Priority);
        }

        if (task.Priority != priority)
        {
            task.Priority = priority;
            await db.SaveChangesAsync(cancellationToken);
        }

        return TaskPriorityResult.Updated(task.Priority);
    }
}
