using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>The board's new-task panel writes a Ready task that the supervisor can claim.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateAsync_PersistsAReadyTaskWithTheChosenRoleAndPriority()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid programmerRoleId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            programmerRoleId = await db.Roles
                .Where(role => role.Name == "Programmer")
                .Select(role => role.Id)
                .SingleAsync();
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var form = await service.GetFormAsync(projectId);
        Assert.Contains(form.Roles, role => role.RoleId == programmerRoleId && role.AgentName == "Milo");

        var result = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Add a verified health endpoint",
            Description = "Expose /healthz and return 200.",
            AcceptanceCriteria = "The endpoint returns 200 and the verify command passes.",
            RoleId = programmerRoleId,
            Priority = 2,
            MaxAttempts = 4
        });

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.TaskId);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
        Assert.Equal(projectId, task.ProjectId);
        Assert.Equal(programmerRoleId, task.RoleId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(2, task.Priority);
        Assert.Equal(0, task.Attempts);
        Assert.Equal(4, task.MaxAttempts);
        Assert.NotEqual(default, task.AvailableAt);
        Assert.Equal("Add a verified health endpoint", task.Title);
    }

    [Fact]
    public async Task CreateAsync_RejectsBlankFieldsAndARoleWithoutAnAgent()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid orphanRoleId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            var role = new Role
            {
                Name = $"orphan-{Guid.NewGuid():N}",
                AgentName = "orphan",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            orphanRoleId = role.Id;
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var blank = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = " ",
            Description = "x",
            AcceptanceCriteria = "x",
            RoleId = orphanRoleId
        });
        Assert.False(blank.Succeeded);

        var orphan = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "No agent",
            Description = "x",
            AcceptanceCriteria = "x",
            RoleId = orphanRoleId
        });
        Assert.False(orphan.Succeeded);
        Assert.Contains("no agent", orphan.Error, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(task => task.Title == "No agent"));
    }
}
