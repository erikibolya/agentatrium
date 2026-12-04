using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;

namespace AgentAtrium.Tests.Database;

internal static class TestData
{
    public static Project NewProject(string name) => new()
    {
        Name = name,
        RepoPath = "/tmp/agentatrium-tests",
        DefaultBranch = "dev",
        CreatedAt = DateTimeOffset.UtcNow
    };

    /// <summary>Creates (but does not save) a task on <paramref name="project"/> for queue tests.</summary>
    public static TaskItem NewTask(
        Project project,
        string title,
        int priority = 3,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? availableAt = null,
        WorkItemStatus status = WorkItemStatus.Ready,
        int attempts = 0,
        int maxAttempts = 3,
        IEnumerable<Guid>? dependsOn = null,
        string? workScope = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new TaskItem
        {
            Project = project,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = status,
            Priority = priority,
            Attempts = attempts,
            AgentAttempts = attempts,
            MaxAttempts = maxAttempts,
            CreatedAt = createdAt ?? now,
            AvailableAt = availableAt ?? now.AddMinutes(-1),
            DependsOnTaskIds = dependsOn?.ToList() ?? [],
            WorkScope = workScope
        };
    }

    /// <summary>
    /// Persists the smallest graph a run needs — project, role, agent instance and a Ready task —
    /// and returns it for the test to attach runs or loop assertions to.
    /// </summary>
    public static async Task<TaskGraph> SeedTaskGraphAsync(
        AtriumDbContext db,
        CancellationToken cancellationToken = default)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"test-project-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };

        var role = new Role
        {
            Name = $"test-role-{suffix}",
            AgentName = "test-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Test Agent",
            Initials = "TA",
            Color = "#ffffff",
            DeskIndex = 0
        };

        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Title = $"test-task-{suffix}",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Ready
        };

        db.AddRange(project, role, agent, task);
        await db.SaveChangesAsync(cancellationToken);

        return new TaskGraph(project, role, agent, task);
    }
}

internal sealed record TaskGraph(Project Project, Role Role, AgentInstance Agent, TaskItem Task);
