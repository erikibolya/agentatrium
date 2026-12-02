using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>One chat message becomes one goal assigned directly to the Orchestrator.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskIntakeServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateAsync_PersistsAnOrchestratorGoalAndStoresTheAttachment()
    {
        var temp = Path.Combine(Path.GetTempPath(), "atrium-intake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Guid projectId;
        Guid roleId;

        try
        {
            await using (var db = Database.CreateDbContext())
            {
                var project = TestData.NewProject("intake-" + Guid.NewGuid().ToString("N"));
                project.RepoPath = temp;
                var role = new Role
                {
                    Name = "Orchestrator",
                    AgentName = "build",
                    Model = "fake/fake-model",
                    SystemPrompt = "Decompose goals.",
                    PermissionsJson = "{}"
                };
                var agent = new AgentInstance
                {
                    Project = project,
                    Role = role,
                    DisplayName = "Aria",
                    Initials = "AR",
                    Color = "#38bdf8",
                    DeskIndex = 0
                };
                db.AddRange(project, role, agent);
                await db.SaveChangesAsync();
                projectId = project.Id;
                roleId = role.Id;
            }

            var service = new TaskIntakeService(
                Database.CreateFactory(),
                new WorkerCommandService(Database.CreateFactory(), TimeProvider.System),
                TimeProvider.System);
            var bytes = new byte[] { 1, 2, 3, 4 };

            var result = await service.CreateAsync(
                projectId,
                "Fix the top menu\nIt jumps between tabs.",
                [new IntakeAttachment("shot.png", "image/png", bytes)]);

            Assert.True(result.Succeeded, result.Error);
            Assert.NotNull(result.TaskId);

            await using var verify = Database.CreateDbContext();
            var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
            Assert.Equal(projectId, goal.ProjectId);
            Assert.Equal(roleId, goal.RoleId);
            Assert.Equal(WorkItemStatus.Ready, goal.Status);
            Assert.Equal("Fix the top menu", goal.Title);
            Assert.Contains("It jumps between tabs.", goal.Description);
            Assert.Contains($".atrium/intake/{goal.Id:N}/shot.png", goal.Description);

            var stored = Path.Combine(temp, ".atrium", "intake", goal.Id.ToString("N"), "shot.png");
            Assert.True(File.Exists(stored));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(stored));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WithoutAnOrchestratorAgent_IsRejected()
    {
        Guid projectId;
        await using (var db = Database.CreateDbContext())
        {
            var project = TestData.NewProject("intake-no-orchestrator-" + Guid.NewGuid().ToString("N"));
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        var service = new TaskIntakeService(
            Database.CreateFactory(),
            new WorkerCommandService(Database.CreateFactory(), TimeProvider.System),
            TimeProvider.System);

        var result = await service.CreateAsync(projectId, "Do something", []);

        Assert.False(result.Succeeded);
        Assert.Contains("Orchestrator", result.Error);
    }
}
