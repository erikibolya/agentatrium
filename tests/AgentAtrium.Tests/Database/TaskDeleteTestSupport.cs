using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

internal sealed record SeededTaskDelete(
    Project Project,
    Role Role,
    AgentInstance Agent,
    TaskItem Task);

internal static class TaskDeleteTestSupport
{
    public static async Task<SeededTaskDelete> SeedTaskAsync(
        AtriumDbContext db,
        string projectName,
        string title,
        string? repoPath = null,
        Guid? projectId = null,
        Action<TaskItem>? configureTask = null,
        Action<Project>? configureProject = null,
        bool save = true)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Id = projectId ?? Guid.NewGuid(),
            Name = projectName + "-" + suffix,
            RepoPath = repoPath ?? Path.Combine(Path.GetTempPath(), "agentatrium-task-delete", suffix),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        configureProject?.Invoke(project);

        var role = new Role
        {
            Name = "role-" + suffix,
            AgentName = "agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Agent " + suffix[..6],
            Initials = "AG",
            Color = "#38bdf8",
            DeskIndex = 0,
            State = AgentState.Idle
        };

        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Title = title,
            Description = "task description",
            AcceptanceCriteria = "task acceptance",
            Status = WorkItemStatus.Ready,
            Priority = 2,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        configureTask?.Invoke(task);

        if (save)
        {
            db.AddRange(project, role, agent, task);
            await db.SaveChangesAsync();
        }

        return new SeededTaskDelete(project, role, agent, task);
    }

    public static TaskDeleteService CreateService(
        IDbContextFactory<AtriumDbContext> factory,
        TimeProvider clock,
        IWorktreeService? worktrees = null,
        IProjectAccess? access = null,
        IGoalStatusReconciler? goalStatus = null) =>
        new(
            factory,
            worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            clock,
            NullLogger<TaskDeleteService>.Instance,
            access ?? new AdminProjectAccess(),
            goalStatus);

    public static async Task<TaskItem?> ReadTaskAsync(
        AtriumDbContext db,
        Guid taskId) =>
        await db.TaskItems.AsNoTracking().SingleOrDefaultAsync(task => task.Id == taskId);
}

internal sealed class AdminProjectAccess : IProjectAccess
{
    public Task<ProjectAccessDecision> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ProjectAccessDecision.AllowedAccess(projectId, isAdmin: true, canReview: true));

    public Task<ProjectAccessDecision> CheckRunAsync(
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(Guid.NewGuid());

    public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<Guid>?>(null);
}

internal sealed class NonAdminProjectAccess : IProjectAccess
{
    public Task<ProjectAccessDecision> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(capability is ProjectCapability.Read or ProjectCapability.SubmitTask
            ? ProjectAccessDecision.AllowedAccess(projectId, isAdmin: false, canReview: false)
            : ProjectAccessDecision.Denied(ProjectAccessError.AdminRequired, projectId));

    public Task<ProjectAccessDecision> CheckRunAsync(
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(Guid.NewGuid());

    public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<Guid>?>(null);
}
