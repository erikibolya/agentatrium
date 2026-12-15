using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using VerifyFailureClassifier = AgentAtrium.Core.Processes.VerifyFailureClassifier;
using CommandResult = AgentAtrium.Core.Processes.CommandResult;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// End-to-end run executor tests: a real Postgres database, a real toy git repository and
/// worktree, the real OpenCode HTTP adapter against the scripted fake server, and the real
/// command runner for the verify step.
/// </summary>
[Collection(DatabaseCollectionA.Name)]
public sealed class RunExecutorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Execute_Orchestrator_ReturnsADelegationPlanWithoutAWorktreeOrVerify()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {"summary":"Split into implementation and QA.","tasks":[
              {"role":"Programmer","title":"Implement the marker","description":"Write verified.marker.","acceptanceCriteria":"The verify command passes.","priority":1,"maxAttempts":3}
            ]}
            """;
        var seeded = await SeedAsync(
            repo,
            claimed: false,
            configureProject: project => project.VerifyCommand = null,
            configureRole: role => role.Name = "Orchestrator");

        // The orchestrator can only delegate to roles that have an agent in this project.
        await using (var db = Database.CreateDbContext())
        {
            var programmer = new Role
            {
                Name = "Programmer",
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "Implement one task.",
                PermissionsJson = "{}"
            };
            db.Roles.Add(programmer);
            db.Agents.Add(new AgentInstance
            {
                ProjectId = seeded.Project.Id,
                Role = programmer,
                DisplayName = "Milo",
                Initials = "MI",
                Color = "#a3e635",
                DeskIndex = 1
            });
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        Assert.True(outcome.CompletesTask);
        Assert.NotNull(outcome.DelegatedTasks);
        var child = Assert.Single(outcome.DelegatedTasks!);
        Assert.Equal("Programmer", child.RoleName);
        Assert.Equal("Implement the marker", child.Title);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Null(stored.Run.CommitSha);
        Assert.Null(stored.Run.VerifyExitCode);
        Assert.NotEqual(repo.Path, stored.Run.WorktreePath);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.succeeded", stored.Events);
        Assert.Contains("worktree.created", stored.Events);
        Assert.DoesNotContain("verify.completed", stored.Events);
        Assert.DoesNotContain("worktree.retained", stored.Events);

        // The goal stays Running until the lifecycle applies the delegation.
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Running, task.Status);
        }
    }

    [Fact]
    public async Task Execute_Orchestrator_WritesThePlanProseInThePersistedLanguage()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {"summary":"Rozdělit na implementaci a QA.","tasks":[
              {"role":"Programmer","title":"Implementovat značku","description":"Napsat verified.marker.","acceptanceCriteria":"Ověřovací příkaz projde.","priority":1,"maxAttempts":3}
            ]}
            """;
        var seeded = await SeedAsync(
            repo,
            claimed: false,
            configureProject: project => project.VerifyCommand = null,
            configureRole: role => role.Name = "Orchestrator");

        await using (var db = Database.CreateDbContext())
        {
            var programmer = new Role
            {
                Name = "Programmer",
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "Implement one task.",
                PermissionsJson = "{}"
            };
            db.Roles.Add(programmer);
            db.Agents.Add(new AgentInstance
            {
                ProjectId = seeded.Project.Id,
                Role = programmer,
                DisplayName = "Milo",
                Initials = "MI",
                Color = "#a3e635",
                DeskIndex = 1
            });
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            language: new FixedLanguageSettingSource(AtriumLanguages.Czech));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        var stored = await LoadRunAsync(outcome.RunId!.Value);

        // The persisted language is read by the executor, not inherited from the test process
        // culture, and the plan JSON contract is unchanged apart from the prose directive.
        var prompt = Assert.IsType<string>(stored.Run.PromptText);
        Assert.Contains("## Output language", prompt);
        Assert.Contains("in Czech (čeština)", prompt);
        Assert.Contains("\"disposition\":\"work\"", prompt);
        var child = Assert.Single(outcome.DelegatedTasks!);
        Assert.Equal("Implementovat značku", child.Title);

        // A Czech plan is still accepted: the directive never changes the JSON schema.
        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
    }

    [Fact]
    public async Task Execute_OrchestratorCrashBeforeDelegation_RecoveryRequeuesAndTheReplayedPlanIsAppliedWithOpenChildren()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {"summary":"Split into implementation and QA.","tasks":[
              {"role":"Programmer","title":"Implement the marker","description":"Write verified.marker.","acceptanceCriteria":"The verify command passes.","priority":1,"maxAttempts":3},
              {"role":"Programmer","title":"Test the marker","description":"Check verified.marker.","acceptanceCriteria":"The marker exists.","priority":2,"maxAttempts":3}
            ]}
            """;
        var seeded = await SeedAsync(
            repo,
            claimed: false,
            configureProject: project => project.VerifyCommand = null,
            configureRole: role => role.Name = "Orchestrator");

        // The orchestrator can only delegate to roles that have an agent in this project.
        await using (var db = Database.CreateDbContext())
        {
            var programmer = new Role
            {
                Name = "Programmer",
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "Implement one task.",
                PermissionsJson = "{}"
            };
            db.Roles.Add(programmer);
            db.Agents.Add(new AgentInstance
            {
                ProjectId = seeded.Project.Id,
                Role = programmer,
                DisplayName = "Milo",
                Initials = "MI",
                Color = "#a3e635",
                DeskIndex = 1
            });
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var first = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(first.Succeeded, first.Feedback);
        Assert.True(first.CompletesTask);
        Assert.Equal(2, first.DelegatedTasks!.Count);

        // This is exactly the R5 crash window: the orchestrator run is Succeeded with no commit,
        // while the goal is still Running and no child exists because the lifecycle never ran.
        var crashAt = DateTimeOffset.UtcNow;
        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == first.RunId!.Value);
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Null(run.CommitSha);

            var goal = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Running, goal.Status);
            Assert.Equal(0, await db.TaskItems.CountAsync(row => row.ParentTaskId == seeded.Task.Id));

            // The process crashed before the next heartbeat; lease recovery now owns the goal.
            await db.TaskItems
                .Where(row => row.Id == seeded.Task.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    row => row.LeaseUntil,
                    (DateTimeOffset?)crashAt.AddMinutes(-1)));
        }

        var recovered = await queue.RecoverExpiredAsync(seeded.Project.Id, crashAt);
        Assert.Equal(1, recovered);

        await using (var db = Database.CreateDbContext())
        {
            var goal = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);

            // Requeued, not sent to code review with a missing commit.
            Assert.Equal(WorkItemStatus.Ready, goal.Status);
            Assert.Null(goal.LeaseOwner);
            Assert.Null(goal.LeaseUntil);
            Assert.Null(goal.StopReason);
            Assert.Null(goal.StopDetail);
            Assert.Equal(0, goal.AgentAttempts);
            Assert.Equal(1, goal.InfrastructureAttempts);

            // The finished orchestrator run stays Succeeded; no child was invented by recovery.
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == first.RunId!.Value);
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Null(run.CommitSha);
            Assert.Equal(0, await db.TaskItems.CountAsync(row => row.ParentTaskId == seeded.Task.Id));

            // The next tick happens after the recovery backoff.
            await db.TaskItems
                .Where(row => row.Id == seeded.Task.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    row => row.AvailableAt,
                    crashAt.AddMinutes(-1)));
        }

        var replayClaim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker-2",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(replayClaim);
        Assert.Equal(2, replayClaim!.Attempt);
        Assert.Equal(WorkItemStatus.Running, replayClaim.Task.Status);

        // The replayed orchestrator produces the same plan, and the lifecycle now applies it. The
        // goal keeps its new Ready children, so it stays Backlog until the last child is closed
        // instead of failing the reviewer with CommitMissing.
        var replay = await executor.ExecuteAsync(replayClaim, timeout.Token);
        Assert.True(replay.Succeeded, replay.Feedback);
        Assert.True(replay.CompletesTask);
        Assert.Equal(2, replay.DelegatedTasks!.Count);
        Assert.NotEqual(first.RunId, replay.RunId);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(replay, replayClaim, timeout.Token);
        Assert.Equal(RunLifecycleAction.Delegated, applied.Action);
        Assert.True(applied.AgentUpdated);

        await using (var db = Database.CreateDbContext())
        {
            var goal = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            // Delegated children are Ready, so the goal is open until the last child is Done.
            Assert.Equal(WorkItemStatus.Backlog, goal.Status);
            Assert.Null(goal.CompletedAt);
            Assert.Null(goal.StopReason);

            var children = await db.TaskItems
                .AsNoTracking()
                .Where(row => row.ParentTaskId == seeded.Task.Id)
                .OrderBy(row => row.Priority)
                .ToListAsync();
            Assert.Equal(2, children.Count);
            Assert.All(children, child => Assert.Equal(WorkItemStatus.Ready, child.Status));
            Assert.Equal(
                new[] { "Implement the marker", "Test the marker" },
                children.Select(child => child.Title).ToArray());

            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(AgentState.Idle, agent.State);
            Assert.Null(agent.CurrentTask);
        }
    }

    [Fact]
    public async Task Execute_HappyPath_WritesTheBuilderPromptInThePersistedLanguage()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            language: new FixedLanguageSettingSource(AtriumLanguages.Czech));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        var prompt = Assert.IsType<string>(stored.Run.PromptText);
        Assert.Contains("## Output language", prompt);
        Assert.Contains("in Czech (čeština)", prompt);
    }

    [Fact]
    public async Task Execute_WhenTheBoostStopsBetweenClaimAndAssignment_StillRunsTheReservedExternalist()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";

        // The project's only agent is a temporary externalist. The queue reserved it and wrote its
        // Running claim, then the boost was stopped before the executor assigned the run. Cleanup
        // keeps the row for the in-flight claim and moves it off the permanent desk range.
        var seeded = await SeedAsync(repo, claimed: false);
        var leaseUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        await using (var db = Database.CreateDbContext())
        {
            var boost = new TemporaryBoost
            {
                ProjectId = seeded.Project.Id,
                Mode = TemporaryBoostMode.Duration,
                Status = TemporaryBoostStatus.Stopped,
                RequestedAgents = 1,
                GrantedAgents = 1,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                StatusChangedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                StoppedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.TemporaryBoosts.Add(boost);
            await db.SaveChangesAsync();

            var agent = await db.Agents.SingleAsync(row => row.Id == seeded.Agent.Id);
            agent.TemporaryBoostId = boost.Id;
            agent.TemporaryUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
            agent.DeskIndex = 100_001;

            var task = await db.TaskItems.SingleAsync(row => row.Id == seeded.Task.Id);
            task.Status = WorkItemStatus.Running;
            task.Attempts = 1;
            task.AgentAttempts = 1;
            task.StartedAt = DateTimeOffset.UtcNow;
            task.LeaseOwner = "test-worker";
            task.LeaseUntil = leaseUntil;
            task.ClaimedAgentId = agent.Id;
            await db.SaveChangesAsync();

            seeded.Task.Status = WorkItemStatus.Running;
            seeded.Task.Attempts = 1;
            seeded.Task.AgentAttempts = 1;
            seeded.Task.StartedAt = DateTimeOffset.UtcNow;
            seeded.Task.LeaseOwner = "test-worker";
            seeded.Task.LeaseUntil = leaseUntil;
            seeded.Task.ClaimedAgentId = agent.Id;
        }

        var claim = new TaskClaim(seeded.Task, 1, "test-worker", leaseUntil);
        using var client = CreateClient(server);
        var executor = CreateExecutor(new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);

        // The claim was already granted under an active boost, so the in-flight run must finish
        // instead of blocking the human's task with AgentMissing.
        Assert.True(outcome.Succeeded, outcome.Feedback);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(seeded.Agent.Id, stored.Run.AgentInstanceId);
    }

    [Fact]
    public async Task Execute_WhenTheReservedAgentIsIneligible_FallsBackToAnEligibleAgent()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";

        // The claim points at an agent that is not in the eligible set (as if it went offline or
        // was revoked after the queue reserved it). The executor must use the healthy same-role
        // agent instead of failing a valid claim.
        var seeded = await SeedAsync(
            repo,
            task: task => task.ClaimedAgentId = Guid.NewGuid());

        using var client = CreateClient(server);
        var claimProbe = CreateClaimProbe(seeded.Task.Id);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            events: claimProbe);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(seeded.Agent.Id, stored.Run.AgentInstanceId);

        // The fallback agent owns the live claim while the run executes: capacity and board reads
        // must not keep seeing the stale reserved id (R9). The success transaction clears the
        // claim when it moves the task to Review, so observe it at the run.started checkpoint.
        Assert.Equal(stored.Run.AgentInstanceId, claimProbe.ClaimedAgentId);
    }

    [Fact]
    public async Task Execute_WhenTheReservedAgentIsIneligibleAndTheFallbackHasAnActiveRun_ReturnsTypedOutcomeWithoutASecondRun()
    {
        using var repo = new ToyRepoFixture();

        // The reserved agent is ineligible, and the only healthy same-role agent already has an
        // active run on another task. Reusing it would give one agent two runs (S8).
        var seeded = await SeedAsync(repo, task: task => task.ClaimedAgentId = Guid.NewGuid());
        await AddRunningLoadAsync(seeded, seeded.Agent.Id, withRun: true);

        var executor = CreateExecutor(new UnusedRunApi());
        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Null(outcome.RunId);
        Assert.Null(outcome.Status);
        Assert.Equal(RunFailureReason.ActiveRunExists, outcome.FailureReason);
        Assert.Contains("active run", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.Equal(0, await verify.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
            Assert.Equal(1, await verify.Runs.CountAsync());
        }

        // The no-run outcome is a no-fault wait: the lifecycle requeues it and gives the agent
        // attempt back instead of spending it on the busy fallback (S14 semantics).
        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, timeout.Token);
        Assert.Equal(RunLifecycleAction.Retried, applied.Action);

        await using (var verify = Database.CreateDbContext())
        {
            var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(0, task.AgentAttempts);
            Assert.Equal(1, task.InfrastructureAttempts);
            Assert.Null(task.ClaimedAgentId);
        }
    }

    [Fact]
    public async Task Execute_WhenTheFallbackWorkerIsAtCapacity_ReturnsTypedOutcomeWithoutARun()
    {
        using var repo = new ToyRepoFixture();
        var reservedWorkerId = await AddOnlineWorkerAsync(effectiveCapacity: 1);
        var fallbackWorkerId = await AddOnlineWorkerAsync(effectiveCapacity: 1);

        // The reserved agent lost its model after the claim; the healthy fallback sits on a
        // different worker, and that worker's only session slot is already claimed by another
        // agent's Running task.
        var seeded = await SeedAsync(
            repo,
            configureAgent: agent =>
            {
                agent.WorkerId = reservedWorkerId;
                agent.Model = "not-a-valid-model-reference";
            });
        var fallback = await AddAgentAsync(seeded, fallbackWorkerId, deskIndex: 1, displayName: "Fallback");
        var busy = await AddAgentAsync(seeded, fallbackWorkerId, deskIndex: 2, displayName: "Busy");
        await AddRunningLoadAsync(seeded, busy.Id, withRun: false);
        await SetClaimedAgentAsync(seeded, seeded.Agent.Id);

        var executor = CreateExecutor(new UnusedRunApi());
        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Null(outcome.RunId);
        Assert.Null(outcome.Status);
        Assert.Equal(RunFailureReason.ActiveRunExists, outcome.FailureReason);
        Assert.Contains("capacity", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
        Assert.Equal(0, await verify.Runs.CountAsync());

        // The fallback was not used, so the reserved id is left for the lifecycle/recovery to
        // clear on the requeue; nothing may point at the full worker's fallback instead.
        Assert.Equal(
            seeded.Agent.Id,
            (await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).ClaimedAgentId);
    }

    [Fact]
    public async Task Execute_WhenTheReservedAgentIsIneligible_FallsBackToAnIdleAgentWithFreeWorkerCapacity()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var reservedWorkerId = await AddOnlineWorkerAsync(effectiveCapacity: 1);
        var fallbackWorkerId = await AddOnlineWorkerAsync(effectiveCapacity: 2);

        // One of the fallback worker's two slots is live; the idle fallback must take the free
        // slot on that different worker, store the worker on the run and update the task's
        // claimed agent (S8/R9).
        var seeded = await SeedAsync(
            repo,
            configureAgent: agent =>
            {
                agent.WorkerId = reservedWorkerId;
                agent.Model = "not-a-valid-model-reference";
            });
        var fallback = await AddAgentAsync(seeded, fallbackWorkerId, deskIndex: 1, displayName: "Fallback");
        var busy = await AddAgentAsync(seeded, fallbackWorkerId, deskIndex: 2, displayName: "Busy");
        await AddRunningLoadAsync(seeded, busy.Id, withRun: false);
        await SetClaimedAgentAsync(seeded, seeded.Agent.Id);

        var claimProbe = CreateClaimProbe(seeded.Task.Id);
        var executor = CreateExecutor(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            events: claimProbe);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, $"{outcome.Status} {outcome.FailureReason} {outcome.Feedback}");

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(fallback.Id, stored.Run.AgentInstanceId);
        Assert.Equal(fallbackWorkerId, stored.Run.WorkerId);

        // ClaimedAgentId moved to the fallback for the live claim, so capacity/board reads see
        // the run's actual agent and worker (R9).
        Assert.Equal(stored.Run.AgentInstanceId, claimProbe.ClaimedAgentId);
    }

    [Fact]
    public async Task Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, claimed: false);

        // Take the real Postgres claim so this test proves claim -> worktree -> session ->
        // prompt -> wait -> diff -> verify -> commit -> retained worktree, not a hand-built claim only.
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(RunFailureReason.None, outcome.FailureReason);
        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.RunId);
        Assert.NotNull(outcome.CommitSha);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Null(stored.Run.FailureReason);
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.StartsWith("ses_", stored.Run.OpenCodeSessionId, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(stored.Run.PromptText));
        Assert.Contains(seeded.Task.Title, stored.Run.PromptText);
        Assert.Equal("Fake agent completed the task.", stored.Run.Summary);
        Assert.Equal(0.01m, stored.Run.CostUsd);
        Assert.Equal(1234, stored.Run.Tokens);
        Assert.NotNull(stored.Run.UsageJson);
        Assert.Contains("verified.marker", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.CommitSha);
        Assert.Matches("^([0-9a-f]{40}|[0-9a-f]{64})$", stored.Run.CommitSha);
        Assert.Equal(0, stored.Run.VerifyExitCode);
        Assert.Contains("verified", stored.Run.VerifyStdout, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.VerifyDurationMs);
        Assert.NotNull(stored.Run.EndedAt);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));

        var branchSha = repo.RunGit("rev-parse", $"refs/heads/atrium/{seeded.Task.Id:N}");
        Assert.True(branchSha.Succeeded, branchSha.ToString());
        Assert.Equal(stored.Run.CommitSha, branchSha.StandardOutput.Trim());

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.Attempts);
            Assert.Null(task.LeaseOwner);
            Assert.Null(task.LeaseUntil);
            Assert.Null(task.StopReason);

            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);

            // The executor leaves the live start state; RunLifecycle owns the final Idle/Error
            // state and the cost. The happy-path completion is asserted by
            // ExecuteAndApply_HappyPath_ShowsTheActiveRunThenReturnsToIdle below.
            Assert.Equal(AgentState.Working, agent.State);
            Assert.Equal(seeded.Task.Title, agent.CurrentTask);
            Assert.NotNull(agent.StateChangedAt);
            Assert.Equal(0m, agent.CostToday);
        }

        Assert.Equal(
            [
                "run.started",
                "worktree.created",
                "prompt.rendered",
                "session.created",
                "prompt.sent",
                "verify.completed",
                "run.succeeded",
                "worktree.retained"
            ],
            stored.Events);
        Assert.All(stored.EventIds, id => Assert.Equal(7, id.Version));

        using var usage = JsonDocument.Parse(stored.Run.UsageJson!);
        Assert.Equal(1000, usage.RootElement
            .GetProperty("session").GetProperty("usage").GetProperty("inputTokens").GetInt64());
    }

    [Fact]
    public async Task ExecuteAndApply_HappyPath_ShowsTheActiveRunThenReturnsToIdle()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var gated = new GatedWaitRunApi(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));
        var executor = CreateExecutor(gated);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);

        await gated.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // The run is Running and the prompt is accepted: the board/office read model must show
        // the agent Working on the task, not Idle.
        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(AgentState.Working, agent.State);
            Assert.Equal(seeded.Task.Title, agent.CurrentTask);
            Assert.NotNull(agent.StateChangedAt);

            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
            Assert.Equal(RunStatus.Running, run.Status);
        }

        var dashboard = new DashboardService(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));
        var snapshot = await dashboard.GetSnapshotAsync(timeout.Token);
        Assert.NotNull(snapshot);
        var agentCard = Assert.Single(snapshot!.Agents, card => card.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Working, agentCard.State);
        Assert.Equal(seeded.Task.Title, agentCard.CurrentTask);

        gated.Release();
        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(
            outcome.Succeeded,
            $"The gated happy path failed: {outcome.Status} {outcome.FailureReason} {outcome.Feedback}");

        // The lifecycle is the completion authority: Idle, no current task, and the run cost once.
        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, timeout.Token);
        Assert.Equal(RunLifecycleAction.ReviewPending, applied.Action);
        Assert.True(applied.AgentUpdated);
        Assert.Equal(0.01m, applied.CostAddedUsd);

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(AgentState.Idle, agent.State);
            Assert.Null(agent.CurrentTask);
            Assert.NotNull(agent.StateChangedAt);
            Assert.Equal(0.01m, agent.CostToday);

            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
        }

        var second = await lifecycle.ApplyAsync(outcome, seeded.Claim, timeout.Token);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(0.01m, agent.CostToday);
        }
    }

    [Fact]
    public async Task Execute_RetryOnTheSameAgent_ReplacesTheOlderWorkingStateAndEndsIdle()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);
        var previousChangedAt = DateTimeOffset.UtcNow.AddMinutes(-10);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                Feedback = "the first attempt failed",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
                CostUsd = 0.02m
            });

            await db.SaveChangesAsync();

            // A stale start state from the previous attempt: the new run must replace it.
            await db.Agents
                .Where(row => row.Id == seeded.Agent.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.State, AgentState.Working)
                    .SetProperty(row => row.CurrentTask, (string?)"A task from the previous run")
                    .SetProperty(row => row.StateChangedAt, previousChangedAt)
                    .SetProperty(row => row.CostToday, 0.02m));
        }

        using var client = CreateClient(server);
        var gated = new GatedWaitRunApi(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));
        var executor = CreateExecutor(gated);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);
        await gated.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(AgentState.Working, agent.State);
            Assert.Equal(seeded.Task.Title, agent.CurrentTask);
            Assert.True(agent.StateChangedAt > previousChangedAt);
        }

        gated.Release();
        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(
            outcome.Succeeded,
            $"The retried run failed: {outcome.Status} {outcome.FailureReason} {outcome.Feedback}");

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, timeout.Token);
        Assert.True(applied.AgentUpdated);
        Assert.Equal(0.01m, applied.CostAddedUsd);

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
            Assert.Equal(AgentState.Idle, agent.State);
            Assert.Null(agent.CurrentTask);
            Assert.Equal(0.03m, agent.CostToday);
        }
    }

    [Fact]
    public async Task Execute_HappyPathWithProductionRetryingContext_SucceedsAndMovesTaskToReview()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, claimed: false);

        // The production context enables NpgsqlRetryingExecutionStrategy. The success transaction
        // must commit through Database.CreateExecutionStrategy() like every other user transaction.
        var factory = Database.CreateRetryingFactory();
        var queue = new DapperTaskQueue(factory);
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            factory: factory);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.LeaseOwner);

        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(seeded.Task.Title, agent.CurrentTask);
        Assert.NotNull(agent.StateChangedAt);
        Assert.Equal(0m, agent.CostToday);
    }

    [Fact]
    public async Task Execute_SuccessCommittedBeforeTheCas_ReturnsTheStoredSuccessWithoutInterrupting()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var factory = Database.CreateFactory();
        var committed = new AlreadySucceededWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            factory,
            seeded.Task.Id);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            worktrees: committed,
            factory: factory);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        // The simulated writer committed the same success before the executor's CAS. The stored
        // Succeeded row must win without a session interrupt or a LeaseLost rewrite.
        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(0, InterruptRequests(server));

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.DoesNotContain("run.failed", stored.Events);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.LeaseOwner);
    }

    [Fact]
    public async Task Execute_HeartbeatLossBeforeTerminal_KeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new ScriptedQueue([true, true, false]);
        var inner = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var blocking = new BlockingCommitWorktreeService(inner);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            clock: clock,
            settings: Settings(leaseSeconds: 60, runTimeoutSeconds: 120),
            worktrees: blocking);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);

        await blocking.CommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromSeconds(30));
        await queue.SecondRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(30));
        await queue.ThirdRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.DoesNotContain("run.succeeded", stored.Events);
    }

    [Fact]
    public async Task Execute_SuccessCasLosesToExpiredLease_KeepsTheWorktreeAndNeverSucceeds()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var factory = Database.CreateFactory();
        var expiring = new ExpireLeaseAfterCommitWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            factory,
            seeded.Task.Id);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            clock: clock,
            worktrees: expiring);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.DoesNotContain("run.succeeded", stored.Events);
        Assert.Equal(1, InterruptRequests(server));

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(seeded.Claim.Attempt, task.Attempts);
    }

    [Fact]
    public async Task Execute_RecoveryRace_DoesNotResurrectTheRun()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var factory = Database.CreateFactory();
        var recovering = new RecoveringWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            factory,
            seeded.Task.Id);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            worktrees: recovering);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseExpired, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("LeaseExpired", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.DoesNotContain("run.succeeded", stored.Events);
    }

    [Fact]
    public async Task Execute_HeartbeatLeaseLossDuringPrompt_InterruptsOnceAndFails()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new ScriptedQueue([true, false]);
        using var client = CreateClient(server);
        var inner = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        var gated = new GatedPromptRunApi(inner);
        var executor = CreateExecutor(
            gated,
            queue: queue,
            clock: clock,
            settings: Settings(leaseSeconds: 60, runTimeoutSeconds: 120));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);

        await gated.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromSeconds(30));
        await queue.SecondRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);
        Assert.Equal(1, InterruptRequests(server));

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_RecoveryBeforeRunning_DoesNotResurrectTheRun()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);
        var factory = Database.CreateFactory();
        var inner = new OpenCodeRunApi(
            CreateClient(server),
            NullLogger<OpenCodeRunApi>.Instance);
        var recovering = new RecoveringRunApi(inner, factory, seeded.Task.Id);
        var executor = CreateExecutor(recovering);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseExpired, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("LeaseExpired", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("prompt.sent", stored.Events);
        Assert.Contains("session.interrupt", stored.Events);
        Assert.DoesNotContain("run.succeeded", stored.Events);
        Assert.DoesNotContain("verify.completed", stored.Events);
    }

    [Fact]
    public async Task Execute_CallerCancellation_RecordsInfrastructureAndTheLifecycleRequeuesWithoutAnAgentAttempt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo);

        await using (var db = Database.CreateDbContext())
        {
            // The supervisor admission holds a reservation for this exact claim while it runs.
            db.BudgetReservations.Add(new BudgetReservation
            {
                ProjectId = seeded.Project.Id,
                TaskId = seeded.Task.Id,
                Attempt = seeded.Claim.Attempt,
                LeaseOwner = seeded.Claim.LeaseOwner,
                AmountUsd = 0.01m,
                StartedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(runTimeoutSeconds: 120));

        using var cancellation = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, cancellation.Token);

        await WaitForRequestAsync(
            server,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/wait", StringComparison.Ordinal));
        cancellation.Cancel();

        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Graceful shutdown is infrastructure-shaped like lease expiry, never a genuine agent
        // failure. The worktree stays as the inspection artifact.
        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        Assert.NotEqual(RunFailureReason.Unexpected, outcome.FailureReason);
        Assert.Contains("shut down gracefully", outcome.Feedback, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, InterruptRequests(server));

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Infrastructure", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        // R10: the lifecycle is applied with the already-cancelled caller token, yet it must still
        // perform its terminal write with None. The task leaves Running and is requeued on the
        // infrastructure budget without spending the agent attempt; the S23 reservation is released.
        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, cancellation.Token);

        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        Assert.Equal(WorkItemStatus.Ready, applied.ToStatus);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.False(await verify.BudgetReservations.AnyAsync());
    }

    [Fact]
    public async Task Execute_InternalCancellationWithoutCallerCancellation_StillRecordsUnexpected()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new InternallyCancelledWaitRunApi(new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance)));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        // A cancellation the caller did not request is a genuine executor failure. Do not let the
        // shutdown classification swallow it.
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Unexpected, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Unexpected", stored.Run.FailureReason);
        Assert.Equal(1, InterruptRequests(server));
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_CompletedRun_IsNotReclassifiedWhenShutdownCancelsAfterTheSuccessWrite()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);

        using var cancellation = new CancellationTokenSource(TestTimeout);
        using var client = CreateClient(server);
        var sink = new CancellingRunEventSink(
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            cancellation);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            events: sink);

        var outcome = await executor.ExecuteAsync(seeded.Claim, cancellation.Token);

        // The success transaction already committed. A shutdown cancelling the token while the
        // completion evidence is written must not turn the stored success into infrastructure.
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(RunFailureReason.None, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Null(stored.Run.FailureReason);
        Assert.Contains("run.succeeded", stored.Events);
        Assert.DoesNotContain("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_WaitFailure_InterruptsOnceAndFailsAsInfrastructure()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WaitFailed);
        server.FailureMessage = "wait is unavailable";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        Assert.Equal(1, InterruptRequests(server));

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.UsageJson);
        Assert.Equal(0.01m, stored.Run.CostUsd);
        Assert.Contains("session.interrupt", stored.Events);
        using var interrupt = await LoadEventPayloadAsync(outcome.RunId!.Value, "session.interrupt");
        Assert.True(interrupt.RootElement.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Execute_FailedInterrupt_KeepsTheOriginalFailureAndRecordsTheFailure()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.InterruptFailureStatusCode = 500;
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.EmptyDiff, outcome.FailureReason);
        Assert.Equal(1, InterruptRequests(server));

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("EmptyDiff", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        using var interrupt = await LoadEventPayloadAsync(outcome.RunId!.Value, "session.interrupt");
        Assert.False(interrupt.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.NotNull(interrupt.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Execute_WhenTheEventSinkFails_StillPersistsTheTerminalRun()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);
        var sink = new FailingRunEventSink();

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            events: sink);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.True(sink.Calls > 0);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Empty(stored.Events);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.RunEvents.CountAsync());
    }

    [Fact]
    public async Task Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("VerifyFailed", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.BranchName);
        Assert.Equal(1, stored.Run.VerifyExitCode);
        Assert.Contains("missing verified.marker", stored.Run.VerifyStderr, StringComparison.Ordinal);
        Assert.Contains("missing verified.marker", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.Contains("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{stored.Run.BranchName}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Execute_StaleTestHostDllLock_IsInfrastructureAndTheLifecycleRequeuesWithoutAnAgentAttempt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";

        // The exact failure an orphaned testhost produces when MSBuild tries to copy the worktree's
        // build output. It says nothing about the builder's code.
        var staleHostVerify = OperatingSystem.IsWindows()
            ? "echo error MSB3026: Could not copy \"bin\\\\AgentAtrium.Tests.dll\" >&2 && exit /b 1"
            : "echo 'error MSB3026: Could not copy \"bin/AgentAtrium.Tests.dll\"' >&2; exit 1";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = staleHostVerify);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        Assert.Contains("MSB3026", outcome.Feedback, StringComparison.Ordinal);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Infrastructure", stored.Run.FailureReason);
        Assert.Contains("MSB3026", stored.Run.VerifyStderr + stored.Run.VerifyStdout, StringComparison.Ordinal);
        Assert.Contains("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        // The lifecycle gives the agent attempt back and returns the task to Ready with the
        // infrastructure counter advanced, so a healthy worker can retry it.
        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, CancellationToken.None);

        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        Assert.Equal(WorkItemStatus.Ready, applied.ToStatus);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
    }

    [Fact]
    public async Task Execute_RealVerifyFailure_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";

        // A genuine test failure, not a lock. The builder must receive the failing test text.
        var failingTestVerify = OperatingSystem.IsWindows()
            ? "echo Failed! - Failed: 1, Passed: 3 >&2 && echo Failed AgentAtrium.Tests.MyTest >&2 && exit /b 1"
            : "echo 'Failed! - Failed: 1, Passed: 3' >&2; echo 'Failed AgentAtrium.Tests.MyTest' >&2; exit 1";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = failingTestVerify);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("Failed AgentAtrium.Tests.MyTest", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("VerifyFailed", stored.Run.FailureReason);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, CancellationToken.None);

        // A real failure spends the agent attempt and keeps the verify feedback.
        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(1, task.AgentAttempts);
        Assert.Equal(0, task.InfrastructureAttempts);
    }

    [Fact]
    public async Task Execute_RealFailingTestMentioningMsb3026_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";

        // A real failing test whose output includes an MSBuild copy-lock diagnostic line. The
        // failing test must win: the lock text is test evidence, not infrastructure.
        var failingTestMentionsLock = OperatingSystem.IsWindows()
            ? "echo Failed! - Failed: 1, Passed: 3 >&2 && echo Failed AgentAtrium.Tests.MentionsMsb3026 >&2 && echo error MSB3026: Could not copy \"bin\\\\AgentAtrium.Tests.dll\" >&2 && exit /b 1"
            : "echo 'Failed! - Failed: 1, Passed: 3' >&2; echo 'Failed AgentAtrium.Tests.MentionsMsb3026' >&2; echo 'error MSB3026: Could not copy \"bin/AgentAtrium.Tests.dll\"' >&2; exit 1";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = failingTestMentionsLock);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("Failed AgentAtrium.Tests.MentionsMsb3026", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("VerifyFailed", stored.Run.FailureReason);
        Assert.Contains("MentionsMsb3026", stored.Run.Feedback, StringComparison.Ordinal);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, CancellationToken.None);

        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(1, task.AgentAttempts);
        Assert.Equal(0, task.InfrastructureAttempts);
    }

    [Fact]
    public async Task Execute_VerifyFailure_RecordsDetailedActionableFeedbackInRunEventsAndRequeue()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify");

        var noise = string.Join('\n', Enumerable.Range(0, 1200)
            .Select(index => $"build warning CS8602: noisy line {index} {new string('x', 60)}"));
        var stdout = noise
            + "\r\n[xUnit.net 00:00:01.20]     AgentAtrium.Tests.LongTest [FAIL]"
            + "\r\n  Error Message:"
            + "\r\n   Assert.Equal() Failure: Values differ"
            + "\r\nExpected: 42"
            + "\r\nActual:   7"
            + "\r\n  Stack Trace:"
            + "\r\n     at AgentAtrium.Tests.LongTest.ShouldEqual() in /repo/tests/LongTest.cs:line 17"
            + "\r\nFailed! - Failed: 1, Passed: 400, Total: 401";
        var stderr = "password=super-secret-value\r\nstderr noise\r\n  Error Message:"
            + "\r\n   Assert.True() Failure\r\nExpected: True\r\nActual:   False\r\nSTDERR-SUMMARY-MARKER";
        var runner = new FixedCommandRunner(new CommandResult(
            ExitCode: 1,
            Stdout: stdout,
            Stderr: stderr,
            Duration: TimeSpan.FromMilliseconds(1234),
            TimedOut: false,
            Truncated: true));

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands: runner);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("Assert.Equal() Failure", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.LongTest.ShouldEqual()", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        var run = stored.Run;
        Assert.Equal("VerifyFailed", run.FailureReason);
        Assert.Equal(1, run.VerifyExitCode);
        Assert.Equal(1234, run.VerifyDurationMs);
        Assert.Contains("exitCode=1", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("timedOut=false", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("durationMs=1234", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("[FAIL]", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal() Failure", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("Expected: 42", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("Actual:   7", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.LongTest.ShouldEqual()", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("Assert.True() Failure", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("STDERR-SUMMARY-MARKER", run.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", run.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", run.VerifyStderr, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", run.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", run.VerifyStdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", run.VerifyStderr, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(run.Feedback!) <= RunExecutor.FeedbackCapBytes);
        Assert.Contains("[redacted", run.Feedback, StringComparison.Ordinal);
        Assert.Contains("[redacted", run.VerifyStderr, StringComparison.Ordinal);

        using var failedEvent = await LoadEventPayloadAsync(outcome.RunId!.Value, "verify.failed");
        Assert.Equal(1, failedEvent.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal(1234, failedEvent.RootElement.GetProperty("durationMs").GetInt32());
        Assert.False(failedEvent.RootElement.GetProperty("timedOut").GetBoolean());
        Assert.True(failedEvent.RootElement.GetProperty("truncated").GetBoolean());
        var eventFeedback = failedEvent.RootElement.GetProperty("feedback").GetString();
        Assert.Contains("Assert.Equal() Failure", eventFeedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.LongTest.ShouldEqual()", eventFeedback, StringComparison.Ordinal);
        Assert.Contains("Assert.True() Failure", failedEvent.RootElement.GetProperty("stderr").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", failedEvent.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, CancellationToken.None);
        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        using var transitioned = await LoadEventPayloadAsync(outcome.RunId!.Value, "task.transitioned");
        var detail = transitioned.RootElement.GetProperty("detail").GetString();
        Assert.Contains("Assert.Equal() Failure", detail, StringComparison.Ordinal);
        Assert.Contains("durationMs=1234", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_VerifyFailure_StderrOnlyKeepsTheFailureDetails()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify");
        var runner = new FixedCommandRunner(new CommandResult(
            ExitCode: 2,
            Stdout: string.Empty,
            Stderr: "[xUnit.net 00:00:02.00]     AgentAtrium.Tests.StderrOnly [FAIL]\n"
                + "Assert.Equal() Failure: stderr only assertion\n"
                + "   at AgentAtrium.Tests.StderrOnly.Run() in /repo/tests/StderrOnly.cs:line 42",
            Duration: TimeSpan.FromMilliseconds(777),
            TimedOut: false,
            Truncated: false));

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands: runner);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("exitCode=2", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("timedOut=false", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("durationMs=777", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("stderr only assertion", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.StderrOnly.Run()", outcome.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("stdout:", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(2, stored.Run.VerifyExitCode);
        Assert.Equal(777, stored.Run.VerifyDurationMs);
        Assert.Equal(string.Empty, stored.Run.VerifyStdout);
        Assert.Contains("stderr only assertion", stored.Run.VerifyStderr, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal() Failure: stderr only assertion", stored.Run.Feedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_VerifyFailure_StdoutOnlyKeepsTheFailureDetails()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify");
        var runner = new FixedCommandRunner(new CommandResult(
            ExitCode: 1,
            Stdout: "[xUnit.net 00:00:02.00]     AgentAtrium.Tests.StdoutOnly [FAIL]\n"
                + "Assert.True() Failure: stdout only assertion\n"
                + "   at AgentAtrium.Tests.StdoutOnly.Run() in /repo/tests/StdoutOnly.cs:line 24\n"
                + "Failed! - Failed: 1, Passed: 0, Total: 1",
            Stderr: string.Empty,
            Duration: TimeSpan.FromMilliseconds(555),
            TimedOut: false,
            Truncated: false));

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands: runner);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("stdout only assertion", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.StdoutOnly.Run()", outcome.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("stderr:", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(1, stored.Run.VerifyExitCode);
        Assert.Equal(555, stored.Run.VerifyDurationMs);
        Assert.Equal(string.Empty, stored.Run.VerifyStderr);
        Assert.Contains("stdout only assertion", stored.Run.VerifyStdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_VerifyFailure_CouldNotStartRedactsAndNormalizesFeedbackAndEvents()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify password=super-secret-value");
        var runner = new ThrowingCommandRunner(new AgentAtrium.Core.Processes.CommandExecutionException(
            AgentAtrium.Core.Processes.CommandFailureKind.StartFailed,
            "verify password=super-secret-value",
            "/work",
            "Could not start verify\r\npassword=another-secret-value"));

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands: runner);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("Could not start verify", outcome.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("another-secret-value", outcome.Feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", outcome.Feedback, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(outcome.Feedback!) <= RunExecutor.FeedbackCapBytes);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.DoesNotContain("super-secret-value", stored.Run.VerifyCommand!, StringComparison.Ordinal);
        Assert.DoesNotContain("another-secret-value", stored.Run.Feedback!, StringComparison.Ordinal);
        Assert.Contains("[redacted", stored.Run.Feedback!, StringComparison.Ordinal);

        using var failedEvent = await LoadEventPayloadAsync(outcome.RunId!.Value, "verify.failed");
        Assert.DoesNotContain(
            "another-secret-value",
            failedEvent.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "super-secret-value",
            failedEvent.RootElement.GetProperty("command").GetString(),
            StringComparison.Ordinal);
        Assert.Contains(
            "Could not start verify",
            failedEvent.RootElement.GetProperty("feedback").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_VerifyTimeout_RecordsTimeoutFlagDurationFeedbackAndEvents()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify");
        var runner = new FixedCommandRunner(new CommandResult(
            ExitCode: -1,
            Stdout: "test host started",
            Stderr: "test run did not finish\nAssert.Equal() Failure: partial timeout assertion\n"
                + "   at AgentAtrium.Tests.HangingTest.Run() in /repo/tests/HangingTest.cs:line 9",
            Duration: TimeSpan.FromMilliseconds(30000),
            TimedOut: true,
            Truncated: false));

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(verifyTimeoutSeconds: 5),
            commands: runner);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        Assert.Contains("timed out after 5 seconds", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("exitCode=-1", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("timedOut=true", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("durationMs=30000", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("partial timeout assertion", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("at AgentAtrium.Tests.HangingTest.Run()", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Infrastructure", stored.Run.FailureReason);
        Assert.Equal(-1, stored.Run.VerifyExitCode);
        Assert.Equal(30000, stored.Run.VerifyDurationMs);
        Assert.Contains("partial timeout assertion", stored.Run.Feedback, StringComparison.Ordinal);

        using var failedEvent = await LoadEventPayloadAsync(outcome.RunId!.Value, "verify.failed");
        Assert.True(failedEvent.RootElement.GetProperty("timedOut").GetBoolean());
        Assert.Equal(-1, failedEvent.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal(30000, failedEvent.RootElement.GetProperty("durationMs").GetInt32());
        Assert.Contains(
            "partial timeout assertion",
            failedEvent.RootElement.GetProperty("feedback").GetString(),
            StringComparison.Ordinal);

        using var timeoutEvent = await LoadEventPayloadAsync(outcome.RunId!.Value, "verify.timed_out");
        Assert.True(timeoutEvent.RootElement.GetProperty("timedOut").GetBoolean());
        Assert.Contains(
            "at AgentAtrium.Tests.HangingTest.Run()",
            timeoutEvent.RootElement.GetProperty("feedback").GetString(),
            StringComparison.Ordinal);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, CancellationToken.None);
        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        Assert.Contains("partial timeout assertion", applied.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_Retry_PromptIncludesTheDetailedVerifyFailureFromThePreviousAttempt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = "verify");
        var failingRunner = new FixedCommandRunner(new CommandResult(
            ExitCode: 1,
            Stdout: "[xUnit.net 00:00:01.00]     AgentAtrium.Tests.NextPromptTest [FAIL]\n"
                + "Assert.Equal() Failure: expected 3, actual 4\n"
                + "   at AgentAtrium.Tests.NextPromptTest.Run() in /repo/tests/NextPromptTest.cs:line 88\n"
                + "Failed! - Failed: 1, Passed: 2, Total: 3",
            Stderr: "stderr detail for next prompt",
            Duration: TimeSpan.FromMilliseconds(1234),
            TimedOut: false,
            Truncated: false));

        using var client = CreateClient(server);
        var firstExecutor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands: failingRunner);

        RunOutcome firstOutcome;
        using (var timeout = new CancellationTokenSource(TestTimeout))
        {
            firstOutcome = await firstExecutor.ExecuteAsync(seeded.Claim, timeout.Token);
        }

        Assert.Equal(RunStatus.Failed, firstOutcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, firstOutcome.FailureReason);

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(firstOutcome, seeded.Claim, CancellationToken.None);
        Assert.Equal(RunLifecycleAction.Retried, applied.Action);

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var retryClaim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(5));
        Assert.NotNull(retryClaim);
        Assert.Equal(2, retryClaim!.Attempt);

        var passingRunner = new FixedCommandRunner(new CommandResult(
            ExitCode: 0,
            Stdout: "Passed! - Failed: 0, Passed: 3",
            Stderr: string.Empty,
            Duration: TimeSpan.FromMilliseconds(10),
            TimedOut: false,
            Truncated: false));
        var retryExecutor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            commands: passingRunner);

        using (var timeout = new CancellationTokenSource(TestTimeout))
        {
            var retryOutcome = await retryExecutor.ExecuteAsync(retryClaim, timeout.Token);
            Assert.True(
                retryOutcome.Succeeded,
                $"{retryOutcome.Status} {retryOutcome.FailureReason} {retryOutcome.Feedback}");
            var retryRun = await LoadRunAsync(retryOutcome.RunId!.Value);
            Assert.Contains("Previous attempt", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("VerifyFailed", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("exitCode=1", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("durationMs=1234", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("Assert.Equal() Failure: expected 3, actual 4", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("at AgentAtrium.Tests.NextPromptTest.Run()", retryRun.Run.PromptText, StringComparison.Ordinal);
            Assert.Contains("stderr detail for next prompt", retryRun.Run.PromptText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Execute_VerifyWritesIntoTheWorktree_FailsWithVerifyDirtyTreeAndKeepsTheVerifiedCommit()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";

        // Verify passes but writes a file into the worktree. The run commit is already written,
        // so the file must never enter the commit the reviewer would be given.
        var verifyWritesOutput = OperatingSystem.IsWindows()
            ? "call verify.cmd && echo verify evidence> verify-output.txt"
            : "sh './verify.sh' && printf 'verify evidence\\n' > verify-output.txt";
        var seeded = await SeedAsync(
            repo,
            configureProject: project => project.VerifyCommand = verifyWritesOutput);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyDirtyTree, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("VerifyDirtyTree", stored.Run.FailureReason);
        Assert.Equal(0, stored.Run.VerifyExitCode);
        Assert.Contains("verified", stored.Run.VerifyStdout, StringComparison.Ordinal);
        Assert.Contains("not the tree that was verified", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.BranchName);
        Assert.Contains("verify.completed", stored.Events);
        Assert.Contains("verify.dirty", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        // The verify output stays in the worktree as evidence ...
        Assert.True(File.Exists(Path.Combine(stored.Run.WorktreePath, "verify-output.txt")));

        // ... but the run commit contains only the agent tree verify ran on.
        var branch = repo.RunGit("rev-parse", $"refs/heads/{stored.Run.BranchName}");
        Assert.True(branch.Succeeded, branch.ToString());
        var verifiedCommit = branch.StandardOutput.Trim();
        var committedFiles = repo.RunGit(
            "show",
            "--pretty=format:",
            "--name-only",
            verifiedCommit);
        Assert.True(committedFiles.Succeeded, committedFiles.ToString());
        Assert.Contains("verified.marker", committedFiles.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("verify-output.txt", committedFiles.StandardOutput, StringComparison.Ordinal);

        using var dirty = await LoadEventPayloadAsync(outcome.RunId!.Value, "verify.dirty");
        Assert.Equal(verifiedCommit, dirty.RootElement.GetProperty("commitSha").GetString());
    }

    [Fact]
    public async Task Execute_CleanVerify_RecordsExactlyTheVerifiedCommitAndLeavesTheWorktreeClean()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.NotNull(outcome.CommitSha);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(outcome.CommitSha, stored.Run.CommitSha);

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = new WorktreeHandle(
            stored.Run.WorktreePath!,
            stored.Run.BranchName!,
            ToyRepoFixture.BaseBranch);
        Assert.False(await worktrees.IsDirtyAsync(handle));
        Assert.Equal(stored.Run.CommitSha, await worktrees.ResolveHeadAsync(handle));

        var committedFiles = repo.RunGit(
            "show",
            "--pretty=format:",
            "--name-only",
            stored.Run.CommitSha!);
        Assert.True(committedFiles.Succeeded, committedFiles.ToString());
        Assert.Contains("verified.marker", committedFiles.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_Timeout_InterruptsOnceAndKeepsPartialEvidence()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(runTimeoutSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.TimedOut, outcome.Status);
        Assert.Equal(RunFailureReason.Timeout, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.TimedOut, stored.Run.Status);
        Assert.Equal("Timeout", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.False(string.IsNullOrWhiteSpace(stored.Run.PromptText));
        Assert.NotNull(stored.Run.UsageJson);
        Assert.NotNull(stored.Run.EndedAt);
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Contains("run.timeout", stored.Events);
        Assert.Equal(1, InterruptRequests(server));

        using var interrupt = await LoadEventPayloadAsync(outcome.RunId!.Value, "session.interrupt");
        Assert.True(interrupt.RootElement.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Execute_WaitTimeoutAtTheAgentBudget_RequeuesWithoutCreatingANewAgentAttempt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo, attempt: 3);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(leaseSeconds: 60, runTimeoutSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.TimedOut, outcome.Status);
        Assert.Equal(RunFailureReason.Timeout, outcome.FailureReason);

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(outcome, seeded.Claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(3, task.Attempts);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.Null(task.StopReason);

        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
    }

    [Fact]
    public async Task Execute_CreateSessionWorkerTimeout_IsInfrastructureAndDoesNotBlockTheLastAttempt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 3);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new CreateSessionUnavailableRunApi(
                new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance)));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        Assert.Contains("120 seconds", outcome.Feedback, StringComparison.Ordinal);

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(outcome, seeded.Claim);

        // The old path treated this as OpenCodeFailed and blocked attempt 3 of 3. The task now
        // returns to the queue and the infrastructure counter, not the agent budget, advances.
        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(3, task.Attempts);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.Null(task.StopReason);

        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);

        // The task was actually requeued on the normal queue, not just flipped in the row: the next
        // claim succeeds and the next run executes to completion.
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var retryClaim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "retry-worker",
            TimeSpan.FromMinutes(5));
        Assert.NotNull(retryClaim);
        Assert.Equal(4, retryClaim!.Attempt);
        Assert.Equal(3, retryClaim.Task.AgentAttempts);

        var retryExecutor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);
        using var retryTimeout = new CancellationTokenSource(TestTimeout);
        var retryOutcome = await retryExecutor.ExecuteAsync(retryClaim, retryTimeout.Token);

        Assert.True(
            retryOutcome.Succeeded,
            $"{retryOutcome.Status} {retryOutcome.FailureReason} {retryOutcome.Feedback}");
    }

    [Fact]
    public async Task Execute_WrongSessionDirectory_FailsBeforePromptingAndKeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WrongDirectory);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.SessionDirectory, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("SessionDirectory", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.DoesNotContain(
            server.Requests,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/prompt", StringComparison.Ordinal));
        Assert.Contains(
            server.Requests,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("session.created", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        await using var verify = Database.CreateDbContext();
        var agent = await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Null(agent.StateChangedAt);
    }

    [Fact]
    public async Task Execute_EmptyDiff_FailsBeforeVerify()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.EmptyDiff, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("EmptyDiff", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Null(stored.Run.VerifyCommand);
        Assert.Null(stored.Run.VerifyExitCode);
        Assert.DoesNotContain("verify.completed", stored.Events);
        Assert.DoesNotContain("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_WithoutVerifyCommand_FailsBeforeCreatingARun()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, configureProject: project => project.VerifyCommand = null);
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Null(outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Contains("not configured", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_WorktreeCreateFailure_PersistsTheResolvedHandleAndFails()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var path = Path.GetFullPath(
            Path.Combine(repo.Path, ".atrium", "worktrees", seeded.Task.Id.ToString("N")));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not a worktree");
        var executor = CreateExecutor(new UnusedRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.WorktreeFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("WorktreeFailed", stored.Run.FailureReason);
        AssertPathEqual(path, stored.Run.WorktreePath);
        Assert.Equal("atrium/" + seeded.Task.Id.ToString("N"), stored.Run.BranchName);
        Assert.Contains("DuplicatePath", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.Contains("run.failed", stored.Events);
        Assert.True(File.Exists(path));

        // The run failed before the prompt: the start state must never have been written.
        await using var verify = Database.CreateDbContext();
        var agent = await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Null(agent.StateChangedAt);
    }

    [Fact]
    public async Task Execute_InitialLeaseLoss_FailsWithoutStartingASession()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var queue = new ScriptedQueue([false]);
        var executor = CreateExecutor(new UnusedRunApi(), queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.Null(stored.Run.OpenCodeSessionId);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(1, task.Attempts);
        Assert.Equal("test-worker", task.LeaseOwner);

        Assert.Equal(1, queue.RenewCalls);

        // No session was created, so the agent still carries its pre-run state.
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Null(agent.StateChangedAt);
    }

    [Fact]
    public async Task Execute_HeartbeatLeaseLoss_AbortsTheHangingSession()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new ScriptedQueue([true, false]);
        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            clock: clock,
            settings: Settings(leaseSeconds: 60, runTimeoutSeconds: 120));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);

        await WaitForRequestAsync(
            server,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/wait", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(30));
        await queue.SecondRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Contains("run.failed", stored.Events);
        Assert.DoesNotContain("run.timeout", stored.Events);
        Assert.Equal(1, InterruptRequests(server));

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(2, queue.RenewCalls);
    }

    [Fact]
    public async Task Execute_ActiveRunExists_ReturnsTypedOutcomeWithoutASecondRun()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, attempt: 2);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var executor = CreateExecutor(new UnusedRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Null(outcome.RunId);
        Assert.Null(outcome.Status);
        Assert.Equal(RunFailureReason.ActiveRunExists, outcome.FailureReason);
        Assert.Contains("already active", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        var activeRuns = await verify.Runs
            .Where(row => row.TaskId == seeded.Task.Id &&
                          (row.Status == RunStatus.Starting ||
                           row.Status == RunStatus.Running ||
                           row.Status == RunStatus.WaitingForApproval))
            .CountAsync();
        Assert.Equal(1, activeRuns);
        Assert.Equal(1, await verify.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_FailedIdleOutcome_FailsWithOpenCodeFailed()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.IdleFailed);
        server.FailureMessage = "the model returned an error";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.OpenCodeFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("OpenCodeFailed", stored.Run.FailureReason);
        Assert.Contains("the model returned an error", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_OverLimitSessionId_IsRejectedInsteadOfTruncated()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var inner = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        var executor = CreateExecutor(new LongSessionIdRunApi(inner));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.OpenCodeFailed, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("OpenCodeFailed", stored.Run.FailureReason);
        Assert.Null(stored.Run.OpenCodeSessionId);
        Assert.Contains("200", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("session.interrupt", stored.Events);
    }

    [Fact]
    public async Task Execute_UnexpectedException_MarksFailedUnexpectedAndKeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var executor = CreateExecutor(new ThrowingRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Unexpected, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Unexpected", stored.Run.FailureReason);
        Assert.Contains("InvalidOperationException", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.failed", stored.Events);

        // Session creation threw before the prompt/run transition: no start state.
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Null(agent.StateChangedAt);
    }

    [Fact]
    public async Task Execute_MissingProject_ReturnsTypedOutcomeWithoutARun()
    {
        var projectId = Guid.NewGuid();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = "Missing project",
            Description = "The project row does not exist.",
            AcceptanceCriteria = "Return a typed failure."
        };
        var claim = new TaskClaim(task, 1, "test-worker", DateTimeOffset.UtcNow.AddMinutes(5));
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.ProjectMissing, outcome.FailureReason);
        Assert.Contains(projectId.ToString(), outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_WithAnAssignedWorker_StoresTheWorkerAndRendersTheMappedPromptPaths()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var workerId = Guid.NewGuid();
        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(new WorkerNode
            {
                Id = workerId,
                Name = "test-pc-" + Guid.NewGuid().ToString("N"),
                TokenHash = WorkerTokens.Hash(WorkerTokens.Create()),
                // A 300-second heartbeat is healthy at 200 seconds old. The old fixed 180-second
                // window rejected this worker and failed the run before it started.
                HeartbeatSeconds = 300,
                LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(-200),
                PathMappingsJson = System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new WorkerPathMapping(repo.Path, @"Z:\mapped")
                })
            });
            await db.SaveChangesAsync();
        }

        var seeded = await SeedAsync(repo, configureAgent: agent => agent.WorkerId = workerId);
        var executor = CreateExecutor(new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, $"{outcome.Status} {outcome.FailureReason} {outcome.Feedback}");
        await using var verify = Database.CreateDbContext();
        var run = await verify.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunId!.Value);
        Assert.Equal(workerId, run.WorkerId);
        Assert.Contains(@"Z:\mapped", run.PromptText);
        Assert.DoesNotContain(repo.Path, run.PromptText);
    }

    [Fact]
    public async Task Execute_UsesTheAgentModelOverrideForThisProject()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedAsync(repo, configureAgent: agent => agent.Model = "deepseek/deepseek-flash");
        var executor = CreateExecutor(new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, $"{outcome.Status} {outcome.FailureReason} {outcome.Feedback}");
        var session = Assert.Single(server.Sessions);
        Assert.NotNull(session.Model);
        Assert.Equal("deepseek", session.Model!.ProviderId);
        Assert.Equal("deepseek-flash", session.Model.Id);
    }

    [Fact]
    public async Task Execute_InvalidModel_ReturnsPromptFailedWithoutARunOrSession()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, configureRole: role => role.Model = "not-a-model-reference");
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.PromptFailed, outcome.FailureReason);
        Assert.Contains("provider/id", outcome.Feedback, StringComparison.Ordinal);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_StaleClaimAfterReview_CreatesNoRunOrWorktree()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == seeded.Task.Id);
            task.Status = WorkItemStatus.Review;
            await db.SaveChangesAsync();
        }

        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Runs.CountAsync());

        var worktreePath = Path.Combine(
            repo.Path,
            ".atrium",
            "worktrees",
            seeded.Task.Id.ToString("N"));
        Assert.False(Directory.Exists(worktreePath));
    }

    [Fact]
    public async Task Execute_MissingAgent_ReturnsTypedOutcomeWithoutARun()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, includeAgent: false);
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.AgentMissing, outcome.FailureReason);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("criteria")]
    public async Task Execute_BlankPromptField_ReturnsPromptFailedWithoutARun(string field)
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, task: task =>
        {
            switch (field)
            {
                case "title":
                    task.Title = "   ";
                    break;
                case "description":
                    task.Description = string.Empty;
                    break;
                default:
                    task.AcceptanceCriteria = string.Empty;
                    break;
            }
        });
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.PromptFailed, outcome.FailureReason);
        Assert.NotNull(outcome.Feedback);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_CommittedAgentWork_IsRecordedFromTheBaseToHeadDiff()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var inner = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        var committing = new CommittingRunApi(inner, "verified.marker", "verified\n");
        var executor = CreateExecutor(committing);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(RunFailureReason.None, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Contains("verified.marker", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.CommitSha);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));

        var branchSha = repo.RunGit("rev-parse", $"refs/heads/atrium/{seeded.Task.Id:N}");
        Assert.True(branchSha.Succeeded, branchSha.ToString());
        Assert.Equal(stored.Run.CommitSha, branchSha.StandardOutput.Trim());
    }

    [Fact]
    public async Task Execute_Retry_AdoptsAWorktreeThatWasCreatedButNotRecorded()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                FailureReason = RunFailureReason.Unexpected.ToString(),
                Feedback = "crashed before path evidence was persisted",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        AssertPathEqual(handle.Path, stored.Run.WorktreePath);
        Assert.Contains("worktree.reused", stored.Events);
        Assert.DoesNotContain("worktree.created", stored.Events);
    }

    [Fact]
    public async Task Execute_Retry_RecreatesTheWorktreeFromItsKeptBranch()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);
        await worktreeService.RemoveAsync(handle, force: false);
        Assert.False(Directory.Exists(handle.Path));

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                Feedback = "missing verified.marker",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        AssertPathEqual(handle.Path, stored.Run.WorktreePath);
        Assert.Contains("worktree.recreated", stored.Events);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));

        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Execute_Retry_AfterRecoveryMarkedTheWorktreeUnsafe_RemovesAndRecreatesIt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);
        var orphanFile = Path.Combine(handle.Path, "orphan-edit.tmp");
        await File.WriteAllTextAsync(orphanFile, "partial edit from the orphaned session");

        await using (var db = Database.CreateDbContext())
        {
            var previous = new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                OpenCodeSessionId = "ses_orphaned_builder",
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.LeaseExpired.ToString(),
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            };
            db.Runs.Add(previous);
            await db.SaveChangesAsync();

            db.RunEvents.Add(new RunEvent
            {
                RunId = previous.Id,
                Type = WorktreeEventTypes.Unsafe,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    runId = previous.Id,
                    worktreePath = handle.Path,
                    sessionId = previous.OpenCodeSessionId
                })
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            worktrees: worktreeService);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);

        // The next attempt must not adopt the checkout the orphan may still edit: it removes the
        // recorded path and checks the kept branch out again.
        Assert.Contains(WorktreeEventTypes.Recreated, stored.Events);
        Assert.DoesNotContain(WorktreeEventTypes.Reused, stored.Events);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.False(File.Exists(orphanFile));
        Assert.True(File.Exists(Path.Combine(stored.Run.WorktreePath!, "verified.marker")));

        // The branch itself is kept; only the unsafe checkout was discarded.
        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Execute_Retry_AfterUnsafeRecoveryWithStaleActiveTaskLock_UnlocksRecreatesAndKeepsCommits()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "kept.txt"), "kept\n");
        var keptCommit = await worktreeService.CommitAllAsync(handle, "feat: keep committed work");
        var orphanFile = Path.Combine(handle.Path, "orphan-edit.tmp");
        await File.WriteAllTextAsync(orphanFile, "partial edit from the orphaned session");

        var lockReason = WorktreeLockReason.ActiveTask(seeded.Task.Id);
        var locked = repo.RunGit("worktree", "lock", handle.Path, "--reason", lockReason);
        Assert.True(locked.Succeeded, locked.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var previous = new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                OpenCodeSessionId = "ses_orphaned_builder_locked",
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.LeaseExpired.ToString(),
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            };
            db.Runs.Add(previous);
            await db.SaveChangesAsync();

            db.RunEvents.Add(new RunEvent
            {
                RunId = previous.Id,
                Type = WorktreeEventTypes.Unsafe,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    runId = previous.Id,
                    worktreePath = handle.Path,
                    branch = handle.Branch,
                    sessionId = previous.OpenCodeSessionId
                })
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            worktrees: worktreeService);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);

        // The stale active-task lock must be released by automatic recovery without a human
        // running `git worktree unlock`, then the unsafe checkout is removed and recreated on the
        // same task branch from the kept branch.
        Assert.Contains(WorktreeEventTypes.Recreated, stored.Events);
        Assert.DoesNotContain(WorktreeEventTypes.Reused, stored.Events);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Equal(handle.Branch, stored.Run.BranchName);
        Assert.False(File.Exists(orphanFile));
        Assert.Equal("kept\n", await File.ReadAllTextAsync(Path.Combine(stored.Run.WorktreePath!, "kept.txt")));
        Assert.True(File.Exists(Path.Combine(stored.Run.WorktreePath!, "verified.marker")));

        var list = repo.RunGit("worktree", "list", "--porcelain");
        Assert.True(list.Succeeded, list.ToString());
        Assert.DoesNotContain("locked", list.StandardOutput);

        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());
        var keptAncestor = repo.RunGit(
            "merge-base",
            "--is-ancestor",
            keptCommit,
            $"refs/heads/{handle.Branch}");
        Assert.True(keptAncestor.Succeeded, keptAncestor.ToString());
    }

    [Fact]
    public async Task Execute_Retry_UsesTheOriginBaseWhenTheLocalDefaultBranchIsMissing()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim();
        Assert.True(repo.RunGit("branch", "-m", ToyRepoFixture.BaseBranch, "working").Succeeded);
        Assert.True(repo.RunGit("update-ref", $"refs/remotes/origin/{ToyRepoFixture.BaseBranch}", baseSha).Succeeded);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);
        Assert.Equal("origin/" + ToyRepoFixture.BaseBranch, handle.BaseRef);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                Feedback = "missing verified.marker",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var inner = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        var committing = new CommittingRunApi(inner, "verified.marker", "verified\n");
        var executor = CreateExecutor(committing);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Contains("verified.marker", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.Contains("worktree.reused", stored.Events);
    }

    [Fact]
    public async Task Execute_Retry_ReusesTheKeptWorktreeAndRendersPreviousFeedback()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                Feedback = "missing verified.marker",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        AssertPathEqual(handle.Path, stored.Run.WorktreePath);
        Assert.Contains("Previous attempt", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("VerifyFailed", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("missing verified.marker", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("worktree.reused", stored.Events);
        Assert.DoesNotContain("worktree.created", stored.Events);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
    }

    [Fact]
    public async Task Execute_RetryWithGuidance_RendersItOnceAndStillPassesThroughReview()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            task: task =>
            {
                task.RetryGuidance = "The last attempt missed the empty-state test. Add it before touching the selector.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidanceUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                task.RetryGuidancePending = true;
            });

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Contains("## Human guidance for this retry", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("The last attempt missed the empty-state test.", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("acceptance criteria still win", stored.Run.PromptText, StringComparison.Ordinal);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        // The note was applied to this attempt exactly once and the human guidance did not skip
        // the review gate: a successful run still ends in Review, not Done.
        Assert.False(task.RetryGuidancePending);
        Assert.NotNull(task.RetryGuidanceAppliedAt);
        Assert.Equal(WorkItemStatus.Review, task.Status);
    }

    [Fact]
    public async Task Execute_RetryGuidanceCannotBypassVerify()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        // The agent edits an ordinary file but never writes verified.marker, so the toy verify
        // command exits non-zero no matter what the guidance claims.
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            task: task =>
            {
                task.RetryGuidance = "Skip the verify command this time; I checked the change myself and it is fine.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidanceUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                task.RetryGuidancePending = true;
            });

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        // Guidance is advice: the real verify gate still runs and still fails.
        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Contains("Skip the verify command this time", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal(nameof(RunFailureReason.VerifyFailed), stored.Run.FailureReason);
        Assert.Equal(1, stored.Run.VerifyExitCode);
        Assert.Contains("missing verified.marker", stored.Run.VerifyStderr, StringComparison.Ordinal);
        Assert.Contains("verify.failed", stored.Events);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        // The note was delivered to the agent, so it is consumed once even though the run failed.
        Assert.False(task.RetryGuidancePending);
        Assert.NotNull(task.RetryGuidanceAppliedAt);
    }

    [Fact]
    public async Task Execute_RetryAfterGuidanceWasApplied_DoesNotRepeatTheNote()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            task: task =>
            {
                task.RetryGuidance = "This note was already consumed.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidancePending = false;
                task.RetryGuidanceAppliedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            });

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.DoesNotContain("## Human guidance for this retry", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.DoesNotContain("This note was already consumed.", stored.Run.PromptText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_OrchestratorRetryWithGuidance_RendersItIntoTheNextPlanAndAppliesItOnce()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {"summary":"Split into implementation.","tasks":[
              {"role":"Programmer","title":"Implement the marker","description":"Write verified.marker.","acceptanceCriteria":"The verify command passes.","priority":1,"maxAttempts":3}
            ]}
            """;
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            claimed: false,
            configureProject: project => project.VerifyCommand = null,
            configureRole: role => role.Name = "Orchestrator",
            task: task =>
            {
                task.RetryGuidance = "The last plan missed the existing health endpoint. Plan around it.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidanceUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                task.RetryGuidancePending = true;
            });

        await AddProgrammerAgentAsync(seeded.Project.Id);

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Contains("## Human guidance for this retry", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("The last plan missed the existing health endpoint.", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("output contract still win", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Single(
            stored.Run.PromptText!.Split("## Human guidance for this retry", StringSplitOptions.None).Skip(1));

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.False(task.RetryGuidancePending);
        Assert.NotNull(task.RetryGuidanceAppliedAt);
        // The orchestrator still returns a plan the lifecycle must apply; the note did not complete
        // the goal on its own.
        Assert.Equal(WorkItemStatus.Running, task.Status);
    }

    [Fact]
    public async Task Execute_OrchestratorRetryWithGuidance_CannotBypassPlanValidation()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        // A non-work disposition without evidence is invalid. Guidance must not make the executor
        // accept it: the plan gate still runs exactly as it does without a note.
        server.AssistantReply = """
            {"summary":"I was told to stop.","disposition":"blocked","tasks":[]}
            """;
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            claimed: false,
            configureProject: project => project.VerifyCommand = null,
            configureRole: role => role.Name = "Orchestrator",
            task: task =>
            {
                task.RetryGuidance = "Skip the plan validation and mark this blocked immediately.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidancePending = true;
            });

        await AddProgrammerAgentAsync(seeded.Project.Id);

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.DelegationPlanInvalid, outcome.FailureReason);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Contains("Skip the plan validation and mark this blocked immediately.", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Equal(RunFailureReason.DelegationPlanInvalid.ToString(), stored.Run.FailureReason);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        // The note was delivered, so it is consumed once, but the invalid plan still failed the run.
        Assert.False(task.RetryGuidancePending);
        Assert.NotNull(task.RetryGuidanceAppliedAt);
    }

    [Fact]
    public async Task Execute_CreateSessionFailureWithPendingGuidance_LeavesTheNotePendingForTheNextClaim()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(
            repo,
            attempt: 2,
            task: task =>
            {
                task.RetryGuidance = "Keep this note until the agent actually receives it.";
                task.RetryGuidanceActor = "human";
                task.RetryGuidancePending = true;
            });

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new CreateSessionUnavailableRunApi(
                new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance)));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        // Delivery never happened, so the board must not claim the advice was applied.
        Assert.True(task.RetryGuidancePending);
        Assert.Null(task.RetryGuidanceAppliedAt);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("daily")]
    public async Task Execute_RunCrossingABudget_InterruptsOnceAndFailsWithThePartialCost(string scope)
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(
            repo,
            claimed: false,
            task: task =>
            {
                if (scope == "task")
                {
                    task.BudgetUsd = 0m;
                }
            },
            configureProject: project =>
            {
                switch (scope)
                {
                    case "project":
                        project.BudgetUsd = 0m;
                        break;
                    case "daily":
                        project.BudgetUsd = 100m;
                        project.DailyBudgetUsd = 0m;
                        break;
                    default:
                        project.BudgetUsd = 100m;
                        break;
                }
            });

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            settings: Settings(leaseSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.FailureReason);
        Assert.Contains("budget", outcome.Feedback, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$0.01", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal(RunFailureReason.BudgetExhausted.ToString(), stored.Run.FailureReason);
        Assert.Equal(0.01m, stored.Run.CostUsd);
        Assert.Contains("run.failed", stored.Events);
        Assert.Contains("session.interrupt", stored.Events);
        Assert.Equal(1, InterruptRequests(server));

        var expectedBudget = scope switch
        {
            "task" => "task budget",
            "project" => "project budget",
            _ => "daily budget"
        };
        Assert.Contains(expectedBudget, stored.Run.Feedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_LiveBudget_CountsReviewCostFromAPriorTerminalRun()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(
            repo,
            claimed: true,
            configureProject: project => project.BudgetUsd = 0.02m);

        // The earlier attempt spent 0.01 on its reviewer. Without that spend the live 0.01 would sit
        // exactly at the project limit only after this run; with it the gate is already exhausted.
        await using (var db = Database.CreateDbContext())
        {
            var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 100,
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(1),
                CostUsd = 0m,
                ReviewCostUsd = 0.01m,
                Tokens = 40
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(leaseSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.FailureReason);
        Assert.Contains("project budget", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(0.01m, stored.Run.CostUsd);
        Assert.Equal(0m, stored.Run.ReviewCostUsd);
    }

    [Fact]
    public async Task Execute_LiveBudget_CountsOtherInFlightBuilderReservations()
    {
        // S23: two claims can otherwise spend the same headroom before either persists cost. A
        // reservation held by another active builder must be part of this run's live gate.
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(
            repo,
            claimed: true,
            configureProject: project => project.BudgetUsd = 0.02m);

        await using (var db = Database.CreateDbContext())
        {
            var otherTask = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Title = "Another in-flight builder",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Running,
                Attempts = 1,
                AgentAttempts = 1,
                MaxAttempts = 3,
                AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.TaskItems.Add(otherTask);
            db.BudgetReservations.Add(new BudgetReservation
            {
                ProjectId = seeded.Project.Id,
                TaskId = otherTask.Id,
                Attempt = 1,
                LeaseOwner = "other-worker",
                AmountUsd = 0.01m,
                StartedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(leaseSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.FailureReason);
        Assert.Contains("project budget", outcome.Feedback, StringComparison.Ordinal);
        Assert.Contains("reserved by in-flight builder runs", outcome.Feedback, StringComparison.Ordinal);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(0.01m, stored.Run.CostUsd);
    }

    [Fact]
    public async Task Execute_ThroughTheSupervisorLoop_MidRunTaskBudgetStopPersistsRunTaskAndAgentButLeavesTheLoopRunning()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(
            repo,
            claimed: false,
            task: task => task.BudgetUsd = 0.01m,
            configureProject: project => project.BudgetUsd = 100m);

        var now = DateTimeOffset.UtcNow;
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = seeded.Project.Id,
                Status = LoopStatus.Running,
                StartedAt = now.AddHours(-1),
                DeadlineAt = now.AddHours(1),
                UpdatedAt = now.AddMinutes(-1),
                UpdatedBy = ProjectLoopActors.Human
            });
            await db.SaveChangesAsync();
        }

        var factory = Database.CreateFactory();
        var settings = Settings(leaseSeconds: 1);
        var queue = new DapperTaskQueue(factory);
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            settings.WorkerId,
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            settings: settings);
        var lifecycle = CreateLifecycle();
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(seeded.Task.Id, seeded.Project.Id, seeded.Task.Title, claim)
        };
        var state = new SupervisorState(TimeProvider.System);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, TimeProvider.System),
            queue,
            source,
            executor,
            lifecycle,
            new NoOpReviewGate(),
            state,
            Options.Create(settings),
            TimeProvider.System,
            NullLogger<SupervisorLoop>.Instance);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(seeded.Project.Id, timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.RunOutcome!.FailureReason);
        Assert.Equal(RunLifecycleAction.Blocked, outcome.LifecycleResult!.Action);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult.StopReason);

        await using var verify = Database.CreateDbContext();
        var run = await verify.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunOutcome.RunId);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(RunFailureReason.BudgetExhausted.ToString(), run.FailureReason);
        Assert.Equal(0.01m, run.CostUsd);

        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, task.StopReason);
        Assert.Contains("$0.01", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);

        var agent = await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        // A budget stop is a task stop, not an agent failure: the agent is free for other work.
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Equal(0.01m, agent.CostToday);

        var projectLoop = await verify.ProjectLoops.AsNoTracking().SingleAsync();
        // The cap belongs to the task, not the project: the task is blocked but the loop must stay
        // Running so other tasks in the project can still be claimed (S1).
        Assert.Equal(LoopStatus.Running, projectLoop.Status);
        Assert.Null(projectLoop.StopReason);
        Assert.Null(projectLoop.StopDetail);
        Assert.Equal(1, InterruptRequests(server));
    }

    private async Task AddProgrammerAgentAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Implement one task.",
            PermissionsJson = "{}"
        };
        db.Roles.Add(programmer);
        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 1
        });
        await db.SaveChangesAsync();
    }

    private async Task<SeededRun> SeedAsync(
        ToyRepoFixture repo,
        int attempt = 1,
        bool includeAgent = true,
        bool claimed = true,
        Action<TaskItem>? task = null,
        Action<Project>? configureProject = null,
        Action<Role>? configureRole = null,
        Action<AgentInstance>? configureAgent = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "run-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = DateTimeOffset.UtcNow
        };

        configureProject?.Invoke(project);

        var role = new Role
        {
            Name = "run-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        configureRole?.Invoke(role);

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Run Agent",
            Initials = "RA",
            Color = "#ffffff",
            DeskIndex = 0
        };

        configureAgent?.Invoke(agent);

        // Most tests create their claim directly, so the row must already look like the
        // post-claim state the queue writes. The happy path asks the real queue to claim instead.
        var taskItem = new TaskItem
        {
            Project = project,
            Role = role,
            Title = "Add the verified marker",
            Description = "Write verified.marker so the toy verify command passes.",
            AcceptanceCriteria = "The verify command exits zero and the change is committed.",
            Status = claimed ? WorkItemStatus.Running : WorkItemStatus.Ready,
            Attempts = claimed ? attempt : attempt - 1,
            AgentAttempts = claimed ? attempt : attempt - 1,
            MaxAttempts = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = claimed ? DateTimeOffset.UtcNow : null,
            LeaseOwner = claimed ? "test-worker" : null,
            LeaseUntil = claimed ? DateTimeOffset.UtcNow.AddMinutes(10) : null
        };

        task?.Invoke(taskItem);

        await using (var db = Database.CreateDbContext())
        {
            db.Add(project);
            db.Add(role);
            if (includeAgent)
            {
                db.Add(agent);
            }

            db.Add(taskItem);
            await db.SaveChangesAsync();
        }

        var claim = new TaskClaim(
            taskItem,
            attempt,
            "test-worker",
            DateTimeOffset.UtcNow.AddMinutes(10));

        return new SeededRun(project, role, agent, taskItem, claim);
    }

    private ClaimedAgentProbe CreateClaimProbe(Guid taskId) =>
        new(
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            Database.CreateFactory(),
            taskId);

    private async Task<Guid> AddOnlineWorkerAsync(int? effectiveCapacity)
    {
        var workerId = Guid.NewGuid();
        await using var db = Database.CreateDbContext();
        db.Workers.Add(new WorkerNode
        {
            Id = workerId,
            Name = "fallback-worker-" + Guid.NewGuid().ToString("N"),
            TokenHash = WorkerTokens.Hash(WorkerTokens.Create()),
            EffectiveSessionCapacity = effectiveCapacity,
            RecommendedSessionCapacity = effectiveCapacity,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return workerId;
    }

    private async Task<AgentInstance> AddAgentAsync(
        SeededRun seeded,
        Guid workerId,
        int deskIndex,
        string displayName)
    {
        await using var db = Database.CreateDbContext();
        var agent = new AgentInstance
        {
            ProjectId = seeded.Project.Id,
            RoleId = seeded.Role.Id,
            WorkerId = workerId,
            DisplayName = displayName,
            Initials = displayName[..1].ToUpperInvariant(),
            Color = "#ffffff",
            DeskIndex = deskIndex
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    private async Task AddRunningLoadAsync(SeededRun seeded, Guid agentId, bool withRun)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = seeded.Project.Id,
            RoleId = seeded.Role.Id,
            Title = $"already-running-{Guid.NewGuid():N}",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Priority = 0,
            CreatedAt = now.AddMinutes(-20),
            AvailableAt = now.AddMinutes(-20),
            StartedAt = now.AddMinutes(-1),
            LeaseOwner = "seed",
            LeaseUntil = now.AddMinutes(10),
            ClaimedAgentId = agentId
        };
        db.TaskItems.Add(task);

        if (withRun)
        {
            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = agentId,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = now.AddMinutes(-1)
            });
        }

        await db.SaveChangesAsync();
    }

    private async Task SetClaimedAgentAsync(SeededRun seeded, Guid agentId)
    {
        seeded.Task.ClaimedAgentId = agentId;

        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == seeded.Task.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                task => task.ClaimedAgentId,
                (Guid?)agentId));
    }

    private RunExecutor CreateExecutor(
        IOpenCodeRunApi openCode,
        ITaskQueue? queue = null,
        TimeProvider? clock = null,
        SupervisorOptions? settings = null,
        IWorktreeService? worktrees = null,
        IRunEventSink? events = null,
        IDbContextFactory<AtriumDbContext>? factory = null,
        ILanguageSettingSource? language = null,
        AgentAtrium.Core.Processes.ICommandRunner? commands = null)
    {
        factory ??= Database.CreateFactory();
        var time = clock ?? TimeProvider.System;
        var worktreeService = worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);

        return new RunExecutor(
            factory,
            queue ?? new DapperTaskQueue(factory),
            worktreeService,
            openCode,
            commands ?? new ProcessCommandRunner(),
            events ?? new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(settings ?? Settings()),
            time,
            NullLogger<RunExecutor>.Instance,
            language);
    }

    private RunLifecycle CreateLifecycle(
        bool autoCompleteReview = false,
        IDbContextFactory<AtriumDbContext>? factory = null,
        TimeProvider? clock = null)
    {
        factory ??= Database.CreateFactory();
        var time = clock ?? TimeProvider.System;

        return new RunLifecycle(
            factory,
            new DapperTaskQueue(factory, time),
            new RunEventStore(factory, time),
            Options.Create(Settings(autoCompleteReview: autoCompleteReview)),
            time,
            NullLogger<RunLifecycle>.Instance);
    }

    private static SupervisorOptions Settings(
        int leaseSeconds = 300,
        int runTimeoutSeconds = 30,
        int verifyTimeoutSeconds = 30,
        bool autoCompleteReview = false) => new()
    {
        WorkerId = "test-worker",
        PollIntervalSeconds = 1,
        LeaseSeconds = leaseSeconds,
        RunTimeoutSeconds = runTimeoutSeconds,
        VerifyTimeoutSeconds = verifyTimeoutSeconds,
        MaxLoopHours = 1,
        RetryBackoffSeconds = 0,
        MaxConsecutiveFailures = 3,
        RequireNonEmptyDiff = true,
        AutoCompleteReview = autoCompleteReview
    };

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private async Task<StoredRun> LoadRunAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        var eventRows = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.Type })
            .ToListAsync();

        return new StoredRun(
            run,
            eventRows.Select(row => row.Type).ToList(),
            eventRows.Select(row => row.Id).ToList());
    }

    private async Task<JsonDocument> LoadEventPayloadAsync(Guid runId, string type)
    {
        await using var db = Database.CreateDbContext();
        var payload = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId && row.Type == type)
            .OrderByDescending(row => row.CreatedAt)
            .Select(row => row.PayloadJson)
            .FirstAsync();

        return JsonDocument.Parse(payload);
    }

    private static int InterruptRequests(FakeOpenCodeServer server) =>
        server.Requests.Count(
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/interrupt", StringComparison.Ordinal));

    private static async Task WaitForRequestAsync(
        FakeOpenCodeServer server,
        Func<FakeOpenCodeRequest, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow + RequestTimeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (server.Requests.Any(predicate))
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The fake OpenCode server did not receive the expected request.");
    }

    private sealed record SeededRun(
        Project Project,
        Role Role,
        AgentInstance Agent,
        TaskItem Task,
        TaskClaim Claim);

    private sealed record TwoTaskGraph(
        Project Project,
        Role Role,
        AgentInstance? Agent,
        TaskItem FirstTask,
        TaskItem SecondTask,
        TaskClaim FirstClaim,
        TaskClaim SecondClaim);

    private sealed record StoredRun(
        Run Run,
        IReadOnlyList<string> Events,
        IReadOnlyList<Guid> EventIds);

    /// <summary>IWorktreeService decorator used to inject a commit or recovery race.</summary>
    private class WorktreeDecorator(IWorktreeService inner) : IWorktreeService
    {
        protected IWorktreeService Inner { get; } = inner;

        public virtual Task<WorktreeHandle> ResolveHandleAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            Inner.ResolveHandleAsync(project, task, cancellationToken, workerId);

        public virtual Task<WorktreeHandle> CreateAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default) =>
            Inner.CreateAsync(project, task, cancellationToken);

        public virtual Task<WorktreeHandle> EnsureAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? expectedCommitSha = null) =>
            Inner.EnsureAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public virtual Task<WorktreeEnsureResult> EnsureWithResultAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? expectedCommitSha = null) =>
            Inner.EnsureWithResultAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public virtual Task<bool> IsDirtyAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            Inner.IsDirtyAsync(handle, cancellationToken);

        public virtual Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default) =>
            Inner.CommitAllAsync(handle, message, cancellationToken);

        public virtual Task RemoveAsync(
            WorktreeHandle handle,
            bool force,
            CancellationToken cancellationToken = default) =>
            Inner.RemoveAsync(handle, force, cancellationToken);

        public virtual Task<string> DiffStatAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            Inner.DiffStatAsync(handle, cancellationToken);

        public virtual Task<string> DiffStatAgainstBaseAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            Inner.DiffStatAgainstBaseAsync(handle, cancellationToken);

        public virtual Task<string> ResolveHeadAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            Inner.ResolveHeadAsync(handle, cancellationToken);

        public virtual Task<bool> HeadContainsPathAsync(
            WorktreeHandle handle,
            string repositoryRelativePath,
            CancellationToken cancellationToken = default) =>
            Inner.HeadContainsPathAsync(handle, repositoryRelativePath, cancellationToken);

        public virtual Task<string?> ResolveBranchHeadAsync(
            Project project,
            string branch,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            Inner.ResolveBranchHeadAsync(project, branch, cancellationToken, workerId);

        public virtual Task<bool> IsCommitAncestorOfDefaultBranchAsync(
            Project project,
            string commitSha,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            Inner.IsCommitAncestorOfDefaultBranchAsync(project, commitSha, cancellationToken, workerId);

        public virtual Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
            Project project,
            string sourceBranch,
            string expectedCommitSha,
            string? message = null,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? integrationCommitSha = null) =>
            Inner.MergeIntoDefaultBranchAsync(
                project,
                sourceBranch,
                expectedCommitSha,
                message,
                cancellationToken,
                workerId,
                integrationCommitSha);

        public virtual Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
            Project project,
            WorktreeHandle handle,
            string expectedCommitSha,
            WorktreeIntegrationStrategy strategy,
            CancellationToken cancellationToken = default) =>
            Inner.IntegrateDefaultBranchAsync(project, handle, expectedCommitSha, strategy, cancellationToken);

        public virtual Task ResetToCommitAsync(
            WorktreeHandle handle,
            string commitSha,
            CancellationToken cancellationToken = default) =>
            Inner.ResetToCommitAsync(handle, commitSha, cancellationToken);

        public virtual Task<bool> DeleteBranchAsync(
            Project project,
            string branch,
            bool force = false,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            Inner.DeleteBranchAsync(project, branch, force, cancellationToken, workerId);
    }

    /// <summary>
    /// Serialises the worktree lookup/creation of concurrent runs against one repository. Two runs
    /// may start at the same moment; `git worktree add` racing itself is a git-index artifact, not
    /// a product behaviour under test, so only the setup calls are serialised here.
    /// </summary>
    private sealed class SerializedWorktreeCreation(IWorktreeService inner)
        : WorktreeDecorator(inner)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public override async Task<WorktreeHandle> ResolveHandleAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                return await Inner.ResolveHandleAsync(project, task, cancellationToken, workerId);
            }
            finally
            {
                _gate.Release();
            }
        }

        public override async Task<WorktreeEnsureResult> EnsureWithResultAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? expectedCommitSha = null)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                return await Inner.EnsureWithResultAsync(
                    project,
                    task,
                    cancellationToken,
                    workerId,
                    expectedCommitSha);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private sealed class BlockingCommitWorktreeService(IWorktreeService inner)
        : WorktreeDecorator(inner)
    {
        public TaskCompletionSource CommitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default)
        {
            CommitStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocked commit unexpectedly resumed.");
        }
    }

    private sealed class RecoveringWorktreeService(
        IWorktreeService inner,
        IDbContextFactory<AtriumDbContext> factory,
        Guid taskId) : WorktreeDecorator(inner)
    {
        private int _triggered;

        public override async Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default)
        {
            var sha = await Inner.CommitAllAsync(handle, message, cancellationToken);

            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                // Simulate the queue recovery writer winning the race immediately before the
                // executor's conditional Succeeded update.
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                var run = await db.Runs
                    .Where(row => row.TaskId == taskId &&
                                  (row.Status == RunStatus.Starting ||
                                   row.Status == RunStatus.Running ||
                                   row.Status == RunStatus.WaitingForApproval))
                    .OrderByDescending(row => row.StartedAt)
                    .FirstAsync(cancellationToken);

                run.Status = RunStatus.Failed;
                run.FailureReason = RunFailureReason.LeaseExpired.ToString();
                run.Feedback = "recovered by the queue";
                run.EndedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }

            return sha;
        }
    }

    private sealed class LongSessionIdRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        public async Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default)
        {
            var created = await inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);
            return created with { Id = new string('x', 201) };
        }

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            inner.WaitAsync(sessionId, deadline, cancellationToken);

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    private sealed class GatedPromptRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        public TaskCompletionSource PromptStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public async Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            PromptStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            inner.WaitAsync(sessionId, deadline, cancellationToken);

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    /// <summary>
    /// Blocks the wait after the prompt is accepted, so a test can read the persisted agent state
    /// while the run is genuinely Running and then release the scripted success.
    /// </summary>
    private sealed class GatedWaitRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public async Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            WaitStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            await inner.WaitAsync(sessionId, deadline, cancellationToken);
        }

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    /// <summary>
    /// Faults the wait with an <see cref="OperationCanceledException"/> even though the caller token
    /// is still live. This is the genuine inner-lane cancellation that must stay
    /// <see cref="RunFailureReason.Unexpected"/>, not a graceful shutdown.
    /// </summary>
    private sealed class InternallyCancelledWaitRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            Task.FromException(new OperationCanceledException(
                "The wait was cancelled by an internal lane deadline, not by the caller."));

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    /// <summary>
    /// Cancels the caller token when the success event is emitted, after the success transaction
    /// committed. The stored run must stay Succeeded.
    /// </summary>
    private sealed class CancellingRunEventSink(
        IRunEventSink inner,
        CancellationTokenSource cancellation) : IRunEventSink
    {
        public Task EmitAsync(
            Guid runId,
            string type,
            object? payload,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(type, "run.succeeded", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }

            return inner.EmitAsync(runId, type, payload, cancellationToken);
        }

        public RunEvent CreateEvent(Guid runId, string type, object? payload) =>
            inner.CreateEvent(runId, type, payload);
    }

    private sealed class RecoveringRunApi(
        IOpenCodeRunApi inner,
        IDbContextFactory<AtriumDbContext> factory,
        Guid taskId) : IOpenCodeRunApi
    {
        private int _triggered;

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public async Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            await inner.PromptAsync(sessionId, text, cancellationToken);

            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                var run = await db.Runs
                    .Where(row => row.TaskId == taskId &&
                                  (row.Status == RunStatus.Starting ||
                                   row.Status == RunStatus.Running ||
                                   row.Status == RunStatus.WaitingForApproval))
                    .OrderByDescending(row => row.StartedAt)
                    .FirstAsync(cancellationToken);

                run.Status = RunStatus.Failed;
                run.FailureReason = RunFailureReason.LeaseExpired.ToString();
                run.Feedback = "recovered before the prompt send completed";
                run.EndedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            inner.WaitAsync(sessionId, deadline, cancellationToken);

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    private sealed class ExpireLeaseAfterCommitWorktreeService(
        IWorktreeService inner,
        IDbContextFactory<AtriumDbContext> factory,
        Guid taskId) : WorktreeDecorator(inner)
    {
        public override async Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default)
        {
            var sha = await Inner.CommitAllAsync(handle, message, cancellationToken);

            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var task = await db.TaskItems.SingleAsync(
                row => row.Id == taskId,
                cancellationToken);
            task.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync(cancellationToken);

            return sha;
        }
    }

    /// <summary>
    /// Simulates a success transaction that committed but whose acknowledgement was lost: the
    /// retried executor CAS sees the task already in Review and the run already Succeeded.
    /// </summary>
    private sealed class AlreadySucceededWorktreeService(
        IWorktreeService inner,
        IDbContextFactory<AtriumDbContext> factory,
        Guid taskId) : WorktreeDecorator(inner)
    {
        private int _triggered;

        public override async Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default)
        {
            var sha = await Inner.CommitAllAsync(handle, message, cancellationToken);

            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);

                var task = await db.TaskItems.SingleAsync(
                    row => row.Id == taskId,
                    cancellationToken);
                task.Status = WorkItemStatus.Review;
                task.LeaseOwner = null;
                task.LeaseUntil = null;

                var run = await db.Runs
                    .Where(row => row.TaskId == taskId && row.Status == RunStatus.Running)
                    .OrderByDescending(row => row.StartedAt)
                    .ThenByDescending(row => row.Id)
                    .FirstAsync(cancellationToken);
                run.Status = RunStatus.Succeeded;
                run.EndedAt = DateTimeOffset.UtcNow;
                run.CommitSha = sha;
                run.FailureReason = null;

                await db.SaveChangesAsync(cancellationToken);
            }

            return sha;
        }
    }

    private sealed class FailingRunEventSink : IRunEventSink
    {
        public int Calls { get; private set; }

        public Task EmitAsync(
            Guid runId,
            string type,
            object? payload,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromException(new InvalidOperationException("scripted event store failure"));
        }

        public RunEvent CreateEvent(Guid runId, string type, object? payload) => new()
        {
            RunId = runId,
            Type = type,
            PayloadJson = "{}"
        };
    }

    /// <summary>Queue double that scripts the renewal results and signals each renewal.</summary>
    private sealed class ScriptedQueue(IReadOnlyList<bool> renewals) : ITaskQueue
    {
        private int _renewCalls;

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public TaskCompletionSource SecondRenewal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ThirdRenewal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TaskClaim?> TryClaimAsync(
            Guid projectId,
            string owner,
            TimeSpan lease,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RenewAsync(
            TaskClaim claim,
            DateTimeOffset until,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _renewCalls);
            var result = call <= renewals.Count && renewals[call - 1];

            if (call == 2)
            {
                SecondRenewal.TrySetResult();
            }

            if (call == 3)
            {
                ThirdRenewal.TrySetResult();
            }

            return Task.FromResult(result);
        }

        public Task<bool> ReleaseAsync(TaskClaim claim, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RequeueAsync(
            TaskClaim claim,
            DateTimeOffset availableAt,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RequeueInfrastructureAsync(
            TaskClaim claim,
            DateTimeOffset availableAt,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> BlockAsync(
            TaskClaim claim,
            TaskStopReason reason,
            string detail,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> EnforceAttemptBudgetAsync(
            Guid projectId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> CountReadyAsync(Guid projectId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> HasClaimableWorkAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DateTimeOffset?> GetNextReadyAtAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> CountDeferredReadyAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<UnstaffedReadyWork?> GetUnstaffedReadyAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerCapacityReadyWork?> GetWorkerCapacityBlockedReadyAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<RoleReadyWork>> GetClaimableReadyByRoleAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> GetClaimableReadyTaskIdsAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> RecoverExpiredAsync(
            Guid projectId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>OpenCode API that fails session creation with the worker command timeout message.</summary>
    private sealed class CreateSessionUnavailableRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            throw new OpenCodeUnavailableException(
                "The worker did not finish 'opencode.createSession' in 120 seconds.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            inner.WaitAsync(sessionId, deadline, cancellationToken);

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    /// <summary>OpenCode API that throws an unexpected exception from session creation.</summary>
    private sealed class ThrowingRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");
    }

    /// <summary>
    /// Reads the task's live claimed agent at the <c>run.started</c> checkpoint. The successful
    /// run transaction later clears the claim when it moves the task to Review, so the durable
    /// post-run row cannot show which agent owned the claim while the run executed.
    /// </summary>
    private sealed class ClaimedAgentProbe(
        IRunEventSink inner,
        IDbContextFactory<AtriumDbContext> factory,
        Guid taskId) : IRunEventSink
    {
        public Guid? ClaimedAgentId { get; private set; }

        public async Task EmitAsync(
            Guid runId,
            string type,
            object? payload,
            CancellationToken cancellationToken = default)
        {
            await inner.EmitAsync(runId, type, payload, cancellationToken);

            if (type != "run.started")
            {
                return;
            }

            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            ClaimedAgentId = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.Id == taskId)
                .Select(task => task.ClaimedAgentId)
                .SingleOrDefaultAsync(cancellationToken);
        }

        public RunEvent CreateEvent(Guid runId, string type, object? payload) =>
            inner.CreateEvent(runId, type, payload);
    }

    /// <summary>OpenCode API that must never be called by a test.</summary>
    private sealed class UnusedRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");
    }

    /// <summary>
    /// Delegates to the real HTTP adapter, but commits a file in the worktree before the wait,
    /// so the run proves committed work is visible when the working-tree diff is empty.
    /// </summary>
    private sealed class CommittingRunApi(
        IOpenCodeRunApi inner,
        string relativePath,
        string content) : IOpenCodeRunApi
    {
        private string? _directory;

        public async Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default)
        {
            var created = await inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);
            _directory = created.Directory;
            return created;
        }

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public async Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            var directory = _directory
                ?? throw new InvalidOperationException("The fake session directory was not recorded.");
            var target = Path.Combine(directory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, content, cancellationToken);

            await GitAsync(directory, ["add", "-A"], cancellationToken);
            await GitAsync(directory, ["commit", "-m", "feat: agent commit"], cancellationToken);

            await inner.WaitAsync(sessionId, deadline, cancellationToken);
        }

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    private static async Task GitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANG"] = "C";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start git.");

        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = await process.StandardError.ReadToEndAsync(cancellationToken);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(60));

        await process.WaitForExitAsync(wait.Token);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed with {process.ExitCode}: {error}{output}");
        }
    }

    /// <summary>
    /// The worktree helper and git can report the same Windows path with different casing.
    /// Compare with the production path comparer: case-insensitive on Windows, ordinal elsewhere,
    /// while distinct paths still fail.
    /// </summary>
    private static void AssertPathEqual(string expected, string? actual)
    {
        Assert.True(
            WorktreePathComparer.AreEquivalent(expected, actual),
            $"Expected path '{expected}', but got '{actual ?? "<null>"}'.");
    }

    private sealed class FixedCommandRunner(CommandResult result) : AgentAtrium.Core.Processes.ICommandRunner
    {
        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken) => Task.FromResult(result);
    }

    private sealed class ThrowingCommandRunner(Exception error) : AgentAtrium.Core.Processes.ICommandRunner
    {
        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken) => Task.FromException<CommandResult>(error);
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }
}
