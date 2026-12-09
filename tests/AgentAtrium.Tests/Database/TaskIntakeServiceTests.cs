using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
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

            // A local intake never reaches the worker command queue.
            Assert.Empty(await verify.WorkerCommands.AsNoTracking().ToListAsync());
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WithAProjectDefaultAndADifferentOrchestratorWorker_WritesToTheOrchestratorWorker()
    {
        var temp = NewTempRepo();
        try
        {
            var clock = TimeProvider.System;
            var factory = Database.CreateFactory();
            var registry = new WorkerRegistryService(factory, clock);
            var defaultWorkerId = await CreateOnlineWorkerAsync(registry, "default-pc");
            var orchestratorWorkerId = await CreateOnlineWorkerAsync(registry, "orchestrator-pc");
            var projectId = await SeedIntakeProjectAsync(temp, defaultWorkerId, (orchestratorWorkerId, 0));

            var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
            var service = new TaskIntakeService(factory, commands, clock);
            var bytes = new byte[] { 4, 5, 6 };
            var intake = service.CreateAsync(
                projectId,
                "Read the receipt",
                [new IntakeAttachment("receipt.png", "image/png", bytes)]);

            var writes = await DriveWorkerCommandsAsync(commands, intake, defaultWorkerId, orchestratorWorkerId);
            var result = await intake;

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(IntakeFailure.None, result.Failure);

            await using var verify = Database.CreateDbContext();
            var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
            var relative = $".atrium/intake/{goal.Id:N}/receipt.png";

            // The FileWrite went to the orchestrator's checkout, never the project default.
            var write = Assert.Single(writes);
            Assert.Equal(orchestratorWorkerId, write.WorkerId);
            Assert.Equal(bytes, write.Bytes);
            Assert.EndsWith(relative.Replace('/', Path.DirectorySeparatorChar), write.Path);
            Assert.False(await verify.WorkerCommands.AsNoTracking().AnyAsync(row => row.WorkerId == defaultWorkerId));

            var command = await verify.WorkerCommands.AsNoTracking().SingleAsync();
            Assert.Equal(orchestratorWorkerId, command.WorkerId);
            Assert.Equal(WorkerCommandKinds.FileWrite, command.Kind);
            Assert.Equal(WorkerCommandStatus.Completed, command.Status);

            Assert.Contains(relative, goal.Description);
            Assert.False(Directory.Exists(Path.Combine(temp, ".atrium")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WithoutAProjectDefault_UsesTheOrchestratorWorker()
    {
        var temp = NewTempRepo();
        try
        {
            var clock = TimeProvider.System;
            var factory = Database.CreateFactory();
            var registry = new WorkerRegistryService(factory, clock);
            var orchestratorWorkerId = await CreateOnlineWorkerAsync(registry, "orchestrator-pc");
            var projectId = await SeedIntakeProjectAsync(temp, defaultWorkerId: null, (orchestratorWorkerId, 0));

            var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
            var service = new TaskIntakeService(factory, commands, clock);
            var intake = service.CreateAsync(
                projectId,
                "Read the receipt",
                [new IntakeAttachment("receipt.png", "image/png", [7, 8])]);

            var writes = await DriveWorkerCommandsAsync(commands, intake, orchestratorWorkerId);
            var result = await intake;

            Assert.True(result.Succeeded, result.Error);
            var write = Assert.Single(writes);
            Assert.Equal(orchestratorWorkerId, write.WorkerId);
            Assert.False(Directory.Exists(Path.Combine(temp, ".atrium")));

            await using var verify = Database.CreateDbContext();
            var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
            Assert.Contains($".atrium/intake/{goal.Id:N}/receipt.png", goal.Description);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WithAnOfflineOrchestratorWorker_FailsTypedInsteadOfWritingToTheDefault()
    {
        var temp = NewTempRepo();
        try
        {
            var clock = TimeProvider.System;
            var factory = Database.CreateFactory();
            var registry = new WorkerRegistryService(factory, clock);
            var defaultWorkerId = await CreateOnlineWorkerAsync(registry, "default-pc");

            // Created but never heartbeat: the orchestrator's own worker is offline.
            var offline = await registry.CreateAsync("offline-orchestrator-pc");
            Assert.True(offline.Succeeded, offline.Error);
            var projectId = await SeedIntakeProjectAsync(temp, defaultWorkerId, (offline.Worker!.Id, 0));

            var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
            var service = new TaskIntakeService(factory, commands, clock);

            var result = await service.CreateAsync(
                projectId,
                "Read the receipt",
                [new IntakeAttachment("receipt.png", "image/png", [1])]);

            Assert.False(result.Succeeded);
            Assert.Equal(IntakeFailure.WorkerUnavailable, result.Failure);
            Assert.NotNull(result.Error);
            Assert.Contains("orchestrator", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("offline-orchestrator-pc", result.Error);

            await using var verify = Database.CreateDbContext();
            Assert.Empty(await verify.TaskItems.AsNoTracking().ToListAsync());
            Assert.Empty(await verify.WorkerCommands.AsNoTracking().ToListAsync());
            Assert.False(Directory.Exists(Path.Combine(temp, ".atrium")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WithOrchestratorsOnTwoWorkers_WritesTheFileToEveryPossibleCheckout()
    {
        var temp = NewTempRepo();
        try
        {
            var clock = TimeProvider.System;
            var factory = Database.CreateFactory();
            var registry = new WorkerRegistryService(factory, clock);
            var firstWorkerId = await CreateOnlineWorkerAsync(registry, "orchestrator-a");
            var secondWorkerId = await CreateOnlineWorkerAsync(registry, "orchestrator-b");
            var projectId = await SeedIntakeProjectAsync(
                temp,
                defaultWorkerId: null,
                (firstWorkerId, 0),
                (secondWorkerId, 1));

            var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
            var service = new TaskIntakeService(factory, commands, clock);
            var intake = service.CreateAsync(
                projectId,
                "Read the receipt",
                [new IntakeAttachment("receipt.png", "image/png", [9])]);

            var writes = await DriveWorkerCommandsAsync(commands, intake, firstWorkerId, secondWorkerId);
            var result = await intake;

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(2, writes.Count);
            Assert.Equal(
                new[] { firstWorkerId, secondWorkerId }.OrderBy(id => id),
                writes.Select(write => write.WorkerId).OrderBy(id => id));

            await using var verify = Database.CreateDbContext();
            var goal = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
            var relative = $".atrium/intake/{goal.Id:N}/receipt.png";
            Assert.All(writes, write =>
                Assert.EndsWith(relative.Replace('/', Path.DirectorySeparatorChar), write.Path));
            Assert.Equal(
                1,
                goal.Description.Split('\n').Count(line => line.EndsWith("- " + relative, StringComparison.Ordinal)));
            Assert.False(Directory.Exists(Path.Combine(temp, ".atrium")));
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
        Assert.Equal(IntakeFailure.OrchestratorMissing, result.Failure);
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static string NewTempRepo()
    {
        var path = Path.Combine(Path.GetTempPath(), "atrium-intake-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<Guid> CreateOnlineWorkerAsync(WorkerRegistryService registry, string name)
    {
        var created = await registry.CreateAsync(name);
        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(name, "Windows", "0.1.0", [])));
        return created.Worker!.Id;
    }

    private async Task<Guid> SeedIntakeProjectAsync(
        string repoPath,
        Guid? defaultWorkerId,
        params (Guid? WorkerId, int DeskIndex)[] orchestrators)
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject("intake-worker-" + Guid.NewGuid().ToString("N"));
        project.RepoPath = repoPath;
        project.DefaultWorkerId = defaultWorkerId;

        var role = new Role
        {
            Name = "Orchestrator",
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Decompose goals.",
            PermissionsJson = "{}"
        };
        db.AddRange(project, role);

        foreach (var (workerId, deskIndex) in orchestrators)
        {
            db.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                WorkerId = workerId,
                DisplayName = "Aria " + (deskIndex + 1),
                Initials = "A" + (deskIndex + 1),
                Color = "#38bdf8",
                DeskIndex = deskIndex
            });
        }

        await db.SaveChangesAsync();
        return project.Id;
    }

    /// <summary>
    /// Plays the worker half of the reverse-RPC while the intake waiter blocks: claim every
    /// FileWrite the service enqueues for the given workers and complete it.
    /// </summary>
    private static async Task<IReadOnlyList<CapturedFileWrite>> DriveWorkerCommandsAsync(
        WorkerCommandService commands,
        Task<IntakeResult> intake,
        params Guid[] workerIds)
    {
        var writes = new List<CapturedFileWrite>();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (!intake.IsCompleted)
        {
            Assert.True(
                DateTimeOffset.UtcNow < deadline,
                "The intake did not finish and no worker command was claimable in time.");

            var claimed = false;
            foreach (var workerId in workerIds)
            {
                var view = await commands.NextAsync(workerId);
                if (view is null)
                {
                    continue;
                }

                claimed = true;
                Assert.Equal(WorkerCommandKinds.FileWrite, view.Kind);
                var payload = JsonSerializer.Deserialize<WorkerFileWriteRequest>(view.PayloadJson, JsonOptions);
                Assert.NotNull(payload);
                writes.Add(new CapturedFileWrite(
                    workerId,
                    payload!.Path,
                    Convert.FromBase64String(payload.Base64)));

                var completion = await commands.CompleteAsync(
                    workerId,
                    view.Id,
                    new WorkerCommandResultRequest(true, "{}", null));
                Assert.NotNull(completion);
                Assert.Equal(WorkerCommandCompletionOutcome.Applied, completion!.Outcome);
            }

            if (!claimed)
            {
                await Task.Delay(20);
            }
        }

        // Re-throw an intake exception here so the test fails at the source.
        await intake;
        return writes;
    }

    private sealed record CapturedFileWrite(Guid WorkerId, string Path, byte[] Bytes);

}
