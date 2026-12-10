using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The platform-triggered worker update: an idle worker accepts one queued command, a busy worker
/// is refused with a typed reason, and the heartbeat after the restart is what proves the commit.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerUpdateServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The clock <see cref="CreateEnvironmentAsync"/> gave every service in the test.</summary>
    private ManualTimeProvider _clock = new(Now);
    private const string ExpectedCommit = "new1234";

    [Fact]
    public async Task Update_WhenIdle_QueuesTheCommandAndTheNewHeartbeatMakesItCurrent()
    {
        var (registry, commands, updates, workerId, token) = await CreateEnvironmentAsync("old1234");

        // A normal target repository assigned to the worker must not become the update source; the
        // worker resolves its own AgentAtrium checkout.
        await SeedAssignedProjectAsync(workerId, "/workspace/TargetRepo");

        var decision = await updates.RequestAsync(workerId);

        Assert.True(decision.Accepted, decision.Message);
        Assert.Equal(ExpectedCommit, decision.ExpectedCommit);
        Assert.Null(decision.SourcePath);
        Assert.NotNull(decision.CommandId);

        await using (var db = Database.CreateDbContext())
        {
            var command = await db.WorkerCommands.AsNoTracking()
                .SingleAsync(row => row.Id == decision.CommandId);
            Assert.Equal(WorkerCommandKinds.WorkerUpdate, command.Kind);
            Assert.Equal(WorkerCommandStatus.Pending, command.Status);
            Assert.DoesNotContain("/workspace/TargetRepo", command.PayloadJson, StringComparison.Ordinal);
            Assert.Contains(ExpectedCommit, command.PayloadJson, StringComparison.Ordinal);
        }

        // The worker claims and answers the command, then restarts and reports the new build.
        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);
        Assert.Equal(
            WorkerCommandCompletionOutcome.Applied,
            (await commands.CompleteAsync(
                workerId,
                claimed!.Id,
                new WorkerCommandResultRequest(
                    true,
                    """{"status":"scheduled","commit":"new1234"}""",
                    null)))?.Outcome);

        Assert.NotNull(await registry.HeartbeatAsync(
            token,
            new WorkerHeartbeatRequest("PC", "Windows", "1.0.0", [], BuildCommit: ExpectedCommit)));

        var worker = Assert.Single(await registry.GetAllAsync());
        Assert.Equal(ExpectedCommit, worker.BuildCommit);
        Assert.Equal(nameof(WorkerBuildState.Current), worker.BuildState);
        Assert.False(worker.IsStaleWorker);
    }

    [Fact]
    public async Task Update_WhileARunIsActive_IsRefusedWithTheTypedRunReason()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        var graph = await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                WorkerId = workerId,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var decision = await updates.RequestAsync(workerId);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.RunsActive), decision.Refusal);
        Assert.Contains("active run", decision.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoUpdateQueuedAsync();
    }

    [Fact]
    public async Task Update_WhileATaskIsClaimedButNotYetRunning_IsRefusedWithTheTypedRunReason()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        var graph = await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        // The queue sets TaskItems.Status = Running and ClaimedAgentId in the claim transaction;
        // the Run row and the first bridge command only appear afterwards. This window must count
        // as busy, otherwise an update queued here would restart the worker mid-claim.
        // The queue runs on wall time here; the test's manual clock is for the update service.
        // Keep the worker online on the queue's clock so this test still exercises the
        // claimed-but-not-yet-running window rather than the new presence gate.
        await using (var presence = Database.CreateDbContext())
        {
            var worker = await presence.Workers.SingleAsync(row => row.Id == workerId);
            worker.LastSeenAt = DateTimeOffset.UtcNow;
            await presence.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        Assert.NotNull(await queue.TryClaimAsync(
            graph.Project.Id,
            "test-owner",
            TimeSpan.FromMinutes(5)));

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(WorkItemStatus.Running, (await db.TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == graph.Task.Id)).Status);
            Assert.False(await db.Runs.AnyAsync(row => row.TaskId == graph.Task.Id));
        }

        var decision = await updates.RequestAsync(workerId);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.RunsActive), decision.Refusal);
        Assert.Contains("claimed task", decision.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoUpdateQueuedAsync();
    }

    [Fact]
    public async Task Update_WhenTwoRequestsRace_OnlyOneCommandIsQueued()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        var decisions = await Task.WhenAll(
            updates.RequestAsync(workerId),
            updates.RequestAsync(workerId));

        Assert.Equal(1, decisions.Count(decision => decision.Accepted));
        Assert.All(
            decisions.Where(decision => !decision.Accepted),
            decision => Assert.Equal(
                nameof(WorkerUpdateRefusal.UpdateAlreadyQueued),
                decision.Refusal));

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            1,
            await db.WorkerCommands.CountAsync(
                row => row.Kind == WorkerCommandKinds.WorkerUpdate));
    }

    [Fact]
    public async Task Database_RejectsASecondActiveUpdateForTheSameWorker()
    {
        var (_, _, _, workerId, _) = await CreateEnvironmentAsync("old1234");

        await using var db = Database.CreateDbContext();
        db.WorkerCommands.Add(new WorkerCommand
        {
            WorkerId = workerId,
            Kind = WorkerCommandKinds.WorkerUpdate,
            PayloadJson = "{}",
            Status = WorkerCommandStatus.Pending,
            CreatedAt = Now
        });
        await db.SaveChangesAsync();

        // The partial unique index is the real guard against two concurrent requests that both
        // pass the read-side check.
        db.WorkerCommands.Add(new WorkerCommand
        {
            WorkerId = workerId,
            Kind = WorkerCommandKinds.WorkerUpdate,
            PayloadJson = "{}",
            Status = WorkerCommandStatus.Pending,
            CreatedAt = Now
        });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(
            "23505",
            Assert.IsType<Npgsql.PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Update_WhileAReviewerSessionIsActive_IsRefusedWithTheTypedReviewerReason()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.Add(new WorkerCommand
            {
                WorkerId = workerId,
                Kind = WorkerCommandKinds.OpenCodeWait,
                PayloadJson = """{"sessionId":"ses_review","reviewer":true}""",
                Status = WorkerCommandStatus.Running,
                CreatedAt = Now,
                StartedAt = Now,
                LeaseUntil = Now.AddMinutes(10)
            });
            await db.SaveChangesAsync();
        }

        var decision = await updates.RequestAsync(workerId);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.ReviewerSessionActive), decision.Refusal);
        Assert.Contains("reviewer", decision.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoUpdateQueuedAsync();
    }

    [Fact]
    public async Task Update_WhenOneIsAlreadyQueued_IsRefusedInsteadOfQueueingASecond()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.Add(new WorkerCommand
            {
                WorkerId = workerId,
                Kind = WorkerCommandKinds.WorkerUpdate,
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var decision = await updates.RequestAsync(workerId);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.UpdateAlreadyQueued), decision.Refusal);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            1,
            await verify.WorkerCommands.CountAsync(row => row.Kind == WorkerCommandKinds.WorkerUpdate));
    }

    [Fact]
    public async Task Update_ForAnOfflineWorker_IsRefused()
    {
        var clock = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var identity = new FixedBuildIdentity(ExpectedCommit);
        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var updates = new WorkerUpdateService(commands, clock, identity);
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var created = await registry.CreateAsync("offline-pc");
        Assert.True(created.Succeeded);

        var decision = await updates.RequestAsync(created.Worker!.Id);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.WorkerOffline), decision.Refusal);
        await AssertNoUpdateQueuedAsync();
    }

    [Fact]
    public async Task Update_ForASlowHeartbeatWorker_UsesItsOwnOnlineWindow()
    {
        var clock = new ManualTimeProvider(Now);
        _clock = clock;
        var factory = Database.CreateFactory();
        var identity = new FixedBuildIdentity(ExpectedCommit);
        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var updates = new WorkerUpdateService(commands, clock, identity);
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var created = await registry.CreateAsync("slow-pc");
        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "old1234",
                HeartbeatSeconds: 300,
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate])));

        // 200 s of silence is inside this worker's derived window (3 x 300 s) but outside the fixed
        // 180 s default. The refusal must use the same window every other bridge enqueue uses.
        clock.Advance(TimeSpan.FromSeconds(200));

        var decision = await updates.RequestAsync(created.Worker!.Id);

        Assert.True(decision.Accepted, decision.Message);
    }

    [Fact]
    public async Task Update_WhenTheWorkerCannotResolveItsSource_IsRefusedWithTheTypedUnsupportedReason()
    {
        var (_, _, updates, workerId, _) = await CreateEnvironmentAsync(
            "old1234",
            [WorkerCapabilities.Worker]);

        var decision = await updates.RequestAsync(workerId);

        Assert.False(decision.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.UpdateUnsupported), decision.Refusal);
        Assert.Contains("worker.update capability", decision.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoUpdateQueuedAsync();
    }

    [Fact]
    public async Task BridgeCommands_AreRefusedWhileAnUpdateIsPending()
    {
        var (registry, commands, updates, workerId, token) =
            await CreateEnvironmentAsync("old1234");

        var decision = await updates.RequestAsync(workerId);
        Assert.True(decision.Accepted, decision.Message);

        // The update will restart the worker. A session enqueued after the idle check would be
        // killed mid-publish, so the queue must refuse it with a typed exception.
        var refused = await Assert.ThrowsAsync<WorkerUpdateInProgressException>(() =>
            commands.EnqueueAsync(
                workerId,
                WorkerCommandKinds.OpenCodePrompt,
                new { sessionId = "ses_after_check", reviewer = true }));
        Assert.Contains("updating itself", refused.Message, StringComparison.OrdinalIgnoreCase);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.WorkerCommands.AnyAsync(
                row => row.Kind == WorkerCommandKinds.OpenCodePrompt));
        }

        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);
        Assert.Equal(
            WorkerCommandCompletionOutcome.Applied,
            (await commands.CompleteAsync(
                workerId,
                claimed!.Id,
                new WorkerCommandResultRequest(true, """{"status":"scheduled"}""", null)))?.Outcome);

        // Scheduling the update is not the end: the worker has not restarted yet, so a command
        // enqueued now could be claimed by the process the applier is about to stop.
        await Assert.ThrowsAsync<WorkerUpdateInProgressException>(() =>
            commands.EnqueueAsync(
                workerId,
                WorkerCommandKinds.OpenCodePrompt,
                new { sessionId = "ses_before_restart" }));

        // A second update in the same window would start a second applier beside the first.
        var retry = await updates.RequestAsync(workerId);
        Assert.False(retry.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.UpdateAlreadyQueued), retry.Refusal);

        // The restarted worker's heartbeat proves the new process is up; the bridge accepts work again.
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await registry.HeartbeatAsync(
            token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: ExpectedCommit)));
        var accepted = await commands.EnqueueAsync(
            workerId,
            WorkerCommandKinds.OpenCodePrompt,
            new { sessionId = "ses_after_update" });
        Assert.NotEqual(Guid.Empty, accepted);
    }

    [Fact]
    public async Task Update_BlocksNewClaimsUntilTheWorkerFinishes()
    {
        // The claim predicate compares the update's completion with its own clock, so the queue
        // must run on the same manual clock as the update service.
        var clock = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var identity = new FixedBuildIdentity(ExpectedCommit);
        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var updates = new WorkerUpdateService(commands, clock, identity);
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded, created.Error);
        var token = created.Token!;
        var workerId = created.Worker!.Id;
        Assert.NotNull(await registry.HeartbeatAsync(
            token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "old1234",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate])));

        var graph = await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");
        await using (var seed = Database.CreateDbContext())
        {
            // The queue compares the task's availability with the manual clock, not the wall clock.
            var task = await seed.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.AvailableAt = Now.AddMinutes(-1);
            await seed.SaveChangesAsync();
        }

        var decision = await updates.RequestAsync(workerId);

        Assert.True(decision.Accepted, decision.Message);

        await using (var db = Database.CreateDbContext())
        {
            var command = await db.WorkerCommands.AsNoTracking().SingleAsync();
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == graph.Agent.Id);
            Assert.Equal(workerId, command.WorkerId);
            Assert.Equal(WorkerCommandStatus.Pending, command.Status);
            Assert.Equal(workerId, agent.WorkerId);
        }

        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        Assert.Null(await queue.TryClaimAsync(
            graph.Project.Id,
            "test-owner",
            TimeSpan.FromMinutes(5)));

        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);
        Assert.Equal(
            WorkerCommandCompletionOutcome.Applied,
            (await commands.CompleteAsync(
                workerId,
                claimed!.Id,
                new WorkerCommandResultRequest(true, """{"status":"scheduled"}""", null)))?.Outcome);

        // A completed update still guards the worker: the applier may not have swapped the build
        // yet, so claiming a task now would reserve it for a process that is about to be stopped.
        Assert.Null(await queue.TryClaimAsync(
            graph.Project.Id,
            "test-owner",
            TimeSpan.FromMinutes(5)));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await registry.HeartbeatAsync(
            token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: ExpectedCommit)));

        // The heartbeat after the restart proves the new process is up; the worker is claimable again.
        Assert.NotNull(await queue.TryClaimAsync(
            graph.Project.Id,
            "test-owner",
            TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Update_RacingACommandWithTheLock_OnlyOneOfThemIsAdmitted()
    {
        var (_, commands, updates, workerId, _) = await CreateEnvironmentAsync("old1234");
        await SeedAssignedProjectAsync(workerId, "/workspace/AgentAtrium");

        // The idle check reads runs and commands, then inserts. A bridge enqueue in that window
        // would be admitted and its session killed by the restart. Both paths take the per-worker
        // guard, so exactly one of the two wins: either the update sees the command and refuses
        // with the typed run reason, or the command sees the pending update and is refused.
        var updateTask = updates.RequestAsync(workerId);
        var commandTask = Record.ExceptionAsync(() => commands.EnqueueAsync(
            workerId,
            WorkerCommandKinds.OpenCodePrompt,
            new { sessionId = "ses_racing_the_update" }));
        var decision = await updateTask;
        var commandError = await commandTask;

        if (decision.Accepted)
        {
            Assert.IsType<WorkerUpdateInProgressException>(commandError);
        }
        else
        {
            Assert.Null(commandError);
            Assert.Equal(nameof(WorkerUpdateRefusal.RunsActive), decision.Refusal);
        }

        await using var db = Database.CreateDbContext();
        var updatesQueued = await db.WorkerCommands.CountAsync(
            row => row.Kind == WorkerCommandKinds.WorkerUpdate);
        var promptsQueued = await db.WorkerCommands.CountAsync(
            row => row.Kind == WorkerCommandKinds.OpenCodePrompt);
        Assert.Equal(1, updatesQueued + promptsQueued);
    }

    private async Task<(WorkerRegistryService Registry, WorkerCommandService Commands, WorkerUpdateService Updates, Guid WorkerId, string Token)>
        CreateEnvironmentAsync(string workerCommit, IReadOnlyList<string>? capabilities = null)
    {
        var clock = new ManualTimeProvider(Now);
        _clock = clock;
        var factory = Database.CreateFactory();
        var identity = new FixedBuildIdentity(ExpectedCommit);
        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var updates = new WorkerUpdateService(commands, clock, identity);
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: workerCommit,
                Capabilities: capabilities ?? [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate])));
        return (registry, commands, updates, created.Worker!.Id, created.Token!);
    }

    private async Task<TaskGraph> SeedAssignedProjectAsync(Guid workerId, string repoPath)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Project.DefaultWorkerId = workerId;
        graph.Project.RepoPath = repoPath;
        graph.Agent.WorkerId = workerId;
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task AssertNoUpdateQueuedAsync()
    {
        await using var db = Database.CreateDbContext();
        Assert.False(await db.WorkerCommands.AnyAsync(row => row.Kind == WorkerCommandKinds.WorkerUpdate));
    }
}
