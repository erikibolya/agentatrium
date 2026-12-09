using System.Net;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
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
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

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
                    new OpenCodeCreatedSession("ses_remote", @"Z:\mapped", "Milo · test"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null)));

        var session = await create;
        Assert.Equal("ses_remote", session.Id);
        Assert.Equal("/server/worktree", session.Directory);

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

        // The kind is remembered per session, so the rest of the review commands stay on the
        // reserved lane even though only create-session carries the caller's explicit kind.
        var setAgent = router.SetAgentAsync("ses_review", "reviewer", null);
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
