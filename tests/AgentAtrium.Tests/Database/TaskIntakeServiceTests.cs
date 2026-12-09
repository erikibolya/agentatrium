using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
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
                new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory())),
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
    public async Task CreateAsync_InCzech_PersistsTheCzechGoalAcceptanceCriteria()
    {
        Guid projectId;
        await using (var db = Database.CreateDbContext())
        {
            var project = TestData.NewProject("intake-czech-" + Guid.NewGuid().ToString("N"));
            var role = new Role
            {
                Name = "Orchestrator",
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "Decompose goals.",
                PermissionsJson = "{}"
            };
            db.AddRange(project, role, new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = "Aria",
                Initials = "AR",
                Color = "#38bdf8",
                DeskIndex = 0
            });
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        var service = new TaskIntakeService(
            Database.CreateFactory(),
            new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory())),
            TimeProvider.System);

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        IntakeResult result;
        try
        {
            var czech = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentCulture = czech;
            System.Globalization.CultureInfo.CurrentUICulture = czech;

            result = await service.CreateAsync(
                projectId,
                "Přidej filtr podle priority",
                []);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }

        Assert.True(result.Succeeded, result.Error);

        await using var verify = Database.CreateDbContext();
        var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
        Assert.Equal("Přidej filtr podle priority", goal.Title);
        Assert.Equal(
            "Plán orchestrátora pokrývá požadavek a vytváří jeden nebo více proveditelných úkolů.",
            goal.AcceptanceCriteria);
    }

    [Fact]
    public async Task CreateAsync_InCzech_WritesTheCzechAttachmentHeading()
    {
        var temp = Path.Combine(Path.GetTempPath(), "atrium-intake-cs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Guid projectId;

        try
        {
            await using (var db = Database.CreateDbContext())
            {
                var project = TestData.NewProject("intake-cs-" + Guid.NewGuid().ToString("N"));
                project.RepoPath = temp;
                var role = new Role
                {
                    Name = "Orchestrator",
                    AgentName = "build",
                    Model = "fake/fake-model",
                    SystemPrompt = "Decompose goals.",
                    PermissionsJson = "{}"
                };
                db.AddRange(project, role, new AgentInstance
                {
                    Project = project,
                    Role = role,
                    DisplayName = "Aria",
                    Initials = "AR",
                    Color = "#38bdf8",
                    DeskIndex = 0
                });
                await db.SaveChangesAsync();
                projectId = project.Id;
            }

            var service = new TaskIntakeService(
                Database.CreateFactory(),
                new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory())),
                TimeProvider.System);

            var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            IntakeResult result;
            try
            {
                var czech = System.Globalization.CultureInfo.GetCultureInfo("cs");
                System.Globalization.CultureInfo.CurrentCulture = czech;
                System.Globalization.CultureInfo.CurrentUICulture = czech;

                result = await service.CreateAsync(
                    projectId,
                    "Přidej filtr podle priority",
                    [new IntakeAttachment("snímek.png", "image/png", [1, 2, 3])]);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previousCulture;
                System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
            }

            Assert.True(result.Succeeded, result.Error);

            await using var verify = Database.CreateDbContext();
            var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
            Assert.Contains("Přílohy (vzhledem k repozitáři):", goal.Description);
            Assert.DoesNotContain("Attachments (relative to the repository):", goal.Description);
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
            new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory())),
            TimeProvider.System);

        var result = await service.CreateAsync(projectId, "Do something", []);

        Assert.False(result.Succeeded);
        Assert.Contains("Orchestrator", result.Error);
    }

    [Fact]
    public async Task CreateAsync_VisualChangeOpensABacklogDesignStudyWithoutAnOrchestrator()
    {
        Guid projectId;
        await using (var db = Database.CreateDbContext())
        {
            var project = TestData.NewProject("intake-design-" + Guid.NewGuid().ToString("N"));
            var designer = new Role
            {
                Name = "Designer",
                AgentName = "designer",
                Model = "fake/fake-model",
                SystemPrompt = "Design.",
                PermissionsJson = "{}"
            };
            db.AddRange(project, designer, new AgentInstance
            {
                Project = project,
                Role = designer,
                DisplayName = "Nova",
                Initials = "NO",
                Color = "#f472b6",
                DeskIndex = 0
            });
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        var designs = new DesignService(Database.CreateFactory(), TimeProvider.System);
        var service = new TaskIntakeService(
            Database.CreateFactory(),
            new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory())),
            TimeProvider.System,
            designs: designs);

        var result = await service.CreateAsync(
            projectId,
            "Make the board denser and keep the queue readable.",
            [],
            visualChange: true);

        Assert.True(result.Succeeded, result.Error);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
        Assert.Equal(TaskKind.DesignStudy, task.Kind);
        Assert.Equal(WorkItemStatus.Backlog, task.Status);

        var study = await verify.DesignStudies.AsNoTracking().SingleAsync(row => row.TaskId == task.Id);
        Assert.Equal(DesignStudyStatus.Draft, study.Status);
        Assert.Contains("denser", study.Brief);
    }
}
