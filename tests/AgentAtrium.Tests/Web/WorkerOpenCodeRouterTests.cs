using System.Net;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>The server-side router sends OpenCode calls to the run's assigned worker.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerOpenCodeRouterTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateSessionAndSetAgent_RouteThroughTheWorkerCommandQueue()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "0.1.0",
                [],
                PathMappings: [new WorkerPathMapping("/server", @"Z:\")])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/server/worktree",
            BranchName = "atrium/test",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance,
            Options.Create(new SupervisorOptions { OpenCodeCommandTimeoutSeconds = 42 }));

        var create = router.CreateSessionAsync("/server/worktree", "Milo · test");
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);
        using (var payload = JsonDocument.Parse(createCommand.PayloadJson))
        {
            Assert.Equal("/server/worktree", payload.RootElement.GetProperty("directory").GetString());
            Assert.Equal(
                42000,
                payload.RootElement.GetProperty("timeoutMilliseconds").GetInt32());
        }

        // The persisted absolute deadline travels with the claim, so the worker can cap its own
        // execution below the server's waiter instead of starting a long kind deadline late.
        Assert.NotNull(createCommand.ExpiresAt);
        Assert.True(createCommand.ExpiresAt.Value > DateTimeOffset.UtcNow);
        var workerDeadline = WorkerCommandTimeouts.ForCommand(
            createCommand.Kind,
            createCommand.PayloadJson);
        Assert.Equal(TimeSpan.FromSeconds(42), workerDeadline);
        Assert.True(createCommand.ExpiresAt.Value - DateTimeOffset.UtcNow > workerDeadline);

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_remote", @"Z:\worktree", "Milo · test"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));

        var session = await create;
        Assert.Equal("ses_remote", session.Id);

        // The worker reports its mapped local directory. It is the requested checkout, so the
        // router records the server path and the run/review guard compares equal real paths.
        Assert.Equal("/server/worktree", session.Directory);
        Assert.True(WorktreePathComparer.AreEquivalent("/server/worktree", session.Directory));

        var setAgent = router.SetAgentAsync("ses_remote", "build", null);
        var agentCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeSetAgent, agentCommand.Kind);
        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            agentCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await setAgent;
    }

    [Fact]
    public async Task InterruptRecoveredRun_SendsTheInterruptToTheRunsWorker()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(
            Database.CreateFactory(),
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("recovery-interrupt-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance,
            Options.Create(new SupervisorOptions { OpenCodeCommandTimeoutSeconds = 42 }));

        var session = new RecoveredRunSession(
            Guid.NewGuid(),
            "ses_orphaned_builder",
            created.Worker!.Id);

        var interrupt = router.InterruptAsync(session);

        var command = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeInterrupt, command.Kind);
        using (var payload = JsonDocument.Parse(command.PayloadJson))
        {
            Assert.Equal("ses_orphaned_builder", payload.RootElement.GetProperty("sessionId").GetString());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            command.Id,
            new WorkerCommandResultRequest(true, "null", null)));

        var result = await interrupt;
        Assert.True(result.Succeeded);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task CreateSession_WorkerReportsADifferentDirectory_ReturnsTheMappedActualForTheGuardToReject()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("wrong-directory-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "0.1.0",
                [],
                PathMappings: [new WorkerPathMapping("/server", @"Z:\")])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/server/worktree",
            BranchName = "atrium/wrong-directory",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = router.CreateSessionAsync("/server/worktree", "Milo · wrong directory");
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_wrong_directory", @"Z:\other-worktree", "Milo"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));

        var session = await create;

        // The worker really created the session in another checkout. The router returns its actual
        // directory in server terms; the run/review guard uses this exact comparison and rejects.
        Assert.Equal("ses_wrong_directory", session.Id);
        Assert.Equal("/server/other-worktree", session.Directory);
        Assert.False(WorktreePathComparer.AreEquivalent("/server/worktree", session.Directory));

        // Durable ownership is still recorded for the worker (W5), so the rejected session can be
        // interrupted and resumed by its real owner.
        await using var verify = Database.CreateDbContext();
        var owner = await verify.OpenCodeSessionOwners
            .AsNoTracking()
            .SingleAsync(row => row.SessionId == "ses_wrong_directory");
        Assert.Equal(created.Worker.Id, owner.WorkerId);
        Assert.Equal(OpenCodeSessionKind.Run, owner.Kind);
    }

    [Fact]
    public async Task CreateSession_WorkerOmitsTheDirectory_LegacyResponseKeepsTheRequestedPath()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("legacy-session-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "0.1.0",
                [],
                PathMappings: [new WorkerPathMapping("/server", @"Z:\")])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/server/legacy-worktree",
            BranchName = "atrium/legacy",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = router.CreateSessionAsync("/server/legacy-worktree", "Milo · legacy");
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new { id = "ses_legacy", title = "Milo" },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));

        var session = await create;

        // A legacy worker does not report the actual directory. The documented fallback keeps the
        // requested server path, which is the only evidence available.
        Assert.Equal("ses_legacy", session.Id);
        Assert.Equal("/server/legacy-worktree", session.Directory);
        Assert.True(WorktreePathComparer.AreEquivalent("/server/legacy-worktree", session.Directory));
    }

    [Fact]
    public async Task CreateSession_MatchesAWindowsLocalRootCaseInsensitivelyWithW14MappingRules()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("case-mapped-session-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "0.1.0",
                [],
                PathMappings: [new WorkerPathMapping("/mnt/user", @"Z:\")])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/MNT/User/Worktree",
            BranchName = "atrium/case",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = router.CreateSessionAsync("/MNT/User/Worktree", "Milo · case");
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_case", @"z:\worktree", "Milo"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));

        var session = await create;

        // W14 makes a Windows local root match its server prefix case-insensitively and the local
        // path case-insensitive too. The actual directory is the requested checkout, so it passes.
        Assert.Equal("/MNT/User/Worktree", session.Directory);
        Assert.True(WorktreePathComparer.AreEquivalent("/MNT/User/Worktree", session.Directory));
    }

    [Fact]
    public async Task ReviewSession_IsMarkedForTheReservedReviewerLane()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("review-lane-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            WorktreePath = "/server/review-worktree",
            BranchName = "atrium/review",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = router.CreateSessionAsync(
            "/server/review-worktree",
            "Review: a completed run",
            OpenCodeSessionKind.Review);
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);
        using (var payload = JsonDocument.Parse(createCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("reviewer").GetBoolean());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_review", "/server/review-worktree", "Review"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));
        await create;

        // A fresh router has an empty in-memory map; the durable owner row still carries the
        // review kind, so the next command stays on the reserved reviewer lane.
        var restarted = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);
        var setAgent = restarted.SetAgentAsync("ses_review", "reviewer", null);
        var agentCommand = await NextAsync(commands, created.Worker.Id);
        using (var payload = JsonDocument.Parse(agentCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("reviewer").GetBoolean());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            agentCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await setAgent;
    }

    [Fact]
    public async Task ChatSession_IsMarkedForTheChatLane_AndNeverTheReviewerLane()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("chat-lane-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Failed,
            Attempt = 1,
            WorktreePath = "/server/chat-worktree",
            BranchName = "atrium/chat",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = router.CreateSessionAsync(
            "/server/chat-worktree",
            "Remediation: a blocked run",
            OpenCodeSessionKind.Chat);
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);
        using (var payload = JsonDocument.Parse(createCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("chat").GetBoolean());
            Assert.False(payload.RootElement.GetProperty("reviewer").GetBoolean());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_chat", "/server/chat-worktree", "Remediation"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));
        await create;

        // The session kind is remembered, so a later prompt stays on the chat lane and never
        // occupies the reviewer's reserved lane.
        var prompt = router.PromptAsync("ses_chat", "Explain the failure.");
        var promptCommand = await NextAsync(commands, created.Worker.Id);
        using (var payload = JsonDocument.Parse(promptCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("chat").GetBoolean());
            Assert.False(payload.RootElement.TryGetProperty("reviewer", out _));
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            promptCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await prompt;
    }

    [Fact]
    public async Task WorkerChatSession_KeepsItsWorkerAndChatLane_AfterARouterRestart()
    {
        await using var server = await AgentAtrium.Tests.Fixtures.FakeOpenCodeServer.StartAsync(
            AgentAtrium.Tests.Fixtures.FakeOpenCodeMode.Succeed);
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("chat-restart-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Failed,
            Attempt = 1,
            WorktreePath = "/server/restart-chat-worktree",
            BranchName = "atrium/restart-chat",
            WorkerId = created.Worker!.Id,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var first = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance);

        var create = first.CreateSessionAsync(
            "/server/restart-chat-worktree",
            "Remediation: a blocked run",
            OpenCodeSessionKind.Chat);
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);
        using (var payload = JsonDocument.Parse(createCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("chat").GetBoolean());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_restart_chat", "/server/restart-chat-worktree", "Remediation"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));
        await create;

        // A second router over the same database represents an app restart: the in-memory map is
        // empty, so only the durable owner row can keep the session on its worker and chat lane.
        var restarted = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance);

        var prompt = restarted.PromptAsync("ses_restart_chat", "Explain the failure.");
        var promptCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodePrompt, promptCommand.Kind);
        using (var payload = JsonDocument.Parse(promptCommand.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("chat").GetBoolean());
            Assert.False(payload.RootElement.TryGetProperty("reviewer", out _));
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            promptCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await prompt;

        await using var verify = Database.CreateDbContext();
        var owner = await verify.OpenCodeSessionOwners
            .AsNoTracking()
            .SingleAsync(row => row.SessionId == "ses_restart_chat");
        Assert.Equal(created.Worker.Id, owner.WorkerId);
        Assert.Equal(OpenCodeSessionKind.Chat, owner.Kind);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task RunSessionOwnership_IsAdoptedAndSurvivesARouterRestart()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("adopted-session-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/server/adopted-worktree",
            BranchName = "atrium/adopted",
            WorkerId = created.Worker!.Id,
            OpenCodeSessionId = "ses_adopted_run",
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var first = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        // The session predates the owner table and only the Run row knows its worker. The router
        // adopts it, then a restarted router must still reach the worker from the durable row.
        var adoptedPrompt = first.PromptAsync("ses_adopted_run", "Continue.");
        var adoptedCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodePrompt, adoptedCommand.Kind);
        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            adoptedCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await adoptedPrompt;

        await using (var verify = Database.CreateDbContext())
        {
            var owner = await verify.OpenCodeSessionOwners
                .AsNoTracking()
                .SingleAsync(row => row.SessionId == "ses_adopted_run");
            Assert.Equal(created.Worker.Id, owner.WorkerId);
            Assert.Equal(OpenCodeSessionKind.Run, owner.Kind);
        }

        var restarted = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);
        var restartedPrompt = restarted.PromptAsync("ses_adopted_run", "Continue again.");
        var restartedCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodePrompt, restartedCommand.Kind);
        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            restartedCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await restartedPrompt;
    }

    [Fact]
    public async Task CreateSession_ForANoRunProjectCheckoutChat_UsesTheProjectDefaultWorker()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("project-checkout-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Project.RepoPath = "/server/project-checkout";
        graph.Project.DefaultWorkerId = created.Worker!.Id;
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance);

        // A task without a run creates its chat in the project checkout. With no Run row to
        // identify the worker, only the project's durable default worker may route it.
        var create = router.CreateSessionAsync(
            "/server/project-checkout",
            "Remediation: no run yet",
            OpenCodeSessionKind.Chat);
        var createCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodeCreateSession, createCommand.Kind);
        using (var payload = JsonDocument.Parse(createCommand.PayloadJson))
        {
            Assert.Equal("/server/project-checkout", payload.RootElement.GetProperty("directory").GetString());
            Assert.True(payload.RootElement.GetProperty("chat").GetBoolean());
        }

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            createCommand.Id,
            new WorkerCommandResultRequest(
                true,
                JsonSerializer.Serialize(
                    new OpenCodeCreatedSession("ses_project_chat", "/server/project-checkout", "Remediation"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));
        var session = await create;
        Assert.Equal("ses_project_chat", session.Id);

        await using var verify = Database.CreateDbContext();
        var owner = await verify.OpenCodeSessionOwners
            .AsNoTracking()
            .SingleAsync(row => row.SessionId == "ses_project_chat");
        Assert.Equal(created.Worker.Id, owner.WorkerId);
        Assert.Equal(OpenCodeSessionKind.Chat, owner.Kind);
    }

    [Fact]
    public async Task LocalSession_StaysLocal_AfterARouterRestart()
    {
        await using var server = await AgentAtrium.Tests.Fixtures.FakeOpenCodeServer.StartAsync(
            AgentAtrium.Tests.Fixtures.FakeOpenCodeMode.Succeed);
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("unused-local-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        var first = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance);

        var session = await first.CreateSessionAsync(
            "/server/local-chat-worktree",
            "Local remediation",
            OpenCodeSessionKind.Chat);
        Assert.Single(server.Sessions);

        var restarted = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance);

        // The local owner row is evidence for "local", so the restarted router must not send the
        // chat to a worker that merely exists in the registry.
        await restarted.PromptAsync(session.Id, "Explain the failure.");

        Assert.Contains(
            server.Requests,
            request => request.Path.EndsWith("/prompt", StringComparison.Ordinal));
        Assert.Null(await commands.NextAsync(created.Worker.Id));
    }

    [Fact]
    public async Task PromptCommand_KeepsTheWorkerDeadlineInsideTheServerWaiter()
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("prompt-deadline-worker");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = "/server/prompt-worktree",
            BranchName = "atrium/prompt",
            WorkerId = created.Worker!.Id,
            OpenCodeSessionId = "ses_prompt",
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(),
            NullLogger<OpenCodeRunApi>.Instance,
            Options.Create(new SupervisorOptions { OpenCodeCommandTimeoutSeconds = 60 }));

        var prompt = router.PromptAsync("ses_prompt", "Explain the failure.");
        var promptCommand = await NextAsync(commands, created.Worker.Id);
        Assert.Equal(WorkerCommandKinds.OpenCodePrompt, promptCommand.Kind);

        // The old five-minute floor made the worker outlive this 60-second server deadline by
        // almost three minutes. The worker deadline must stay inside the server's waiter and the
        // absolute ExpiresAt must be shipped so the worker can cap an execution that starts late.
        var serverTimeout = TimeSpan.FromSeconds(60) + WorkerCommandTimeouts.OpenCodeCommandGrace;
        var workerDeadline = WorkerCommandTimeouts.ForCommand(
            promptCommand.Kind,
            promptCommand.PayloadJson);
        Assert.True(
            workerDeadline <= serverTimeout,
            $"The worker deadline {workerDeadline} exceeded the server waiter {serverTimeout}.");
        Assert.NotNull(promptCommand.ExpiresAt);
        var remainingServerTime = promptCommand.ExpiresAt.Value - DateTimeOffset.UtcNow;
        Assert.True(
            workerDeadline < remainingServerTime,
            $"The worker must give up before the server: worker {workerDeadline}, server {remainingServerTime}.");

        Assert.NotNull(await commands.CompleteAsync(
            created.Worker.Id,
            promptCommand.Id,
            new WorkerCommandResultRequest(true, "null", null)));
        await prompt;
    }

    [Fact]
    public async Task CreateSession_WithoutAWorker_FallsBackToTheLocalOpenCode()
    {
        await using var server = await AgentAtrium.Tests.Fixtures.FakeOpenCodeServer.StartAsync(
            AgentAtrium.Tests.Fixtures.FakeOpenCodeMode.Succeed);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new StubHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance);

        var session = await router.CreateSessionAsync("/server/local-worktree", "local session");

        Assert.False(string.IsNullOrWhiteSpace(session.Id));
        Assert.Single(server.Sessions);
        Assert.False(string.IsNullOrWhiteSpace(server.Sessions[0].Id));
    }

    private static async Task<WorkerCommandView> NextAsync(
        WorkerCommandService commands,
        Guid workerId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var command = await commands.NextAsync(workerId);
            if (command is not null)
            {
                return command;
            }

            await Task.Delay(20);
        }

        throw new Xunit.Sdk.XunitException("The worker command was not claimable.");
    }

    private sealed class StubHttpClientFactory(Uri? baseAddress = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new()
        {
            BaseAddress = baseAddress ?? new Uri("http://127.0.0.1:4096/")
        };
    }
}
