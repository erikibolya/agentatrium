using System.Globalization;
#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders <see cref="LoopPanel"/> against the Postgres fixture. States, button sets and messages
/// are asserted from the rendered markup; actions drive the real component method and then the
/// test re-reads the persisted row.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class LoopPanelRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task StoppedLoop_RendersStartOnlyAndThePersistedStopReason()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            "No ready task and no active run (worker 'worker-1').",
            readyTasks: 2);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains(">Stopped<", host.Html);
        Assert.Contains("Queue empty", host.Html);
        Assert.Contains("No ready task and no active run (worker 'worker-1').", host.Html);
        Assert.Contains("2 ready", host.Html);
        Assert.Contains("data-testid=\"loop-auto-wait\"", host.Html);
        Assert.Contains("restarts automatically", host.Html);
        Assert.DoesNotContain("data-loop-action=\"start\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"pause\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"resume\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"stop\"", host.Html);
        Assert.Contains("Supervisor worker is not running", host.Html);
    }

    [Fact]
    public async Task ProjectWithoutALoopRow_RendersExplicitNoRowStateInsteadOfAFakeTimestamp()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        await db.SaveChangesAsync();

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains(">Stopped<", host.Html);
        Assert.Contains("data-testid=\"loop-no-row\"", host.Html);
        Assert.Contains("No loop row recorded yet", host.Html);
        // The read must not fabricate the actor or the timestamp of a write that never happened.
        Assert.DoesNotContain("by supervisor", host.Html);
    }

    [Fact]
    public async Task ReviewMode_DefaultsToHumanAndTogglesFullAutonomyThroughThePanel()
    {
        var graph = await SeedLoopAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty, "No work.");
        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains("data-testid=\"loop-review-mode\"", host.Html);
        Assert.Contains("data-review-mode=\"Human\"", host.Html);
        Assert.Contains("Human approval", host.Html);
        Assert.Contains("data-loop-action=\"toggle-review-mode\"", host.Html);
        Assert.Contains("Enable full autonomy", host.Html);

        await host.InvokeAsync(() =>
            host.Panel.Component.ToggleReviewModeAsync(ReviewMode.Autonomous, ReviewMode.Human));

        Assert.Contains("data-review-mode=\"Autonomous\"", host.Html);
        Assert.Contains("Full autonomy", host.Html);
        Assert.Contains("Switch to human approval", host.Html);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                ReviewMode.Autonomous,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }

        await host.InvokeAsync(() =>
            host.Panel.Component.ToggleReviewModeAsync(ReviewMode.Human, ReviewMode.Autonomous));

        Assert.Contains("data-review-mode=\"Human\"", host.Html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                ReviewMode.Human,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }
    }

    [Theory]
    [InlineData(ReviewMode.Autonomous, ReviewMode.Human)]
    [InlineData(ReviewMode.Human, ReviewMode.Autonomous)]
    public async Task ReviewMode_ConcurrentChange_RejectsTheStaleIntentWithATypedRefreshMessage(
        ReviewMode renderedMode,
        ReviewMode concurrentMode)
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            "Stopped by human.",
            reviewMode: renderedMode);
        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        var promisedLabel = renderedMode == ReviewMode.Autonomous
            ? "Switch to human approval"
            : "Enable full autonomy";
        Assert.Contains(promisedLabel, host.Html);
        Assert.Contains($"data-review-mode=\"{renderedMode}\"", host.Html);

        // Another admin changes the project between the render and the click.
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ReviewMode = concurrentMode;
            await db.SaveChangesAsync();
        }

        // A successful action re-reads the project, so the panel's local mode is now the other
        // admin's value. The click still carries the mode the rendered label promised; the stale
        // opposite of the refreshed state must not be written.
        await host.InvokeAsync(host.Panel.Component.StartLoopAsync);
        Assert.Contains($"data-review-mode=\"{concurrentMode}\"", host.Html);

        await host.InvokeAsync(() =>
            host.Panel.Component.ToggleReviewModeAsync(concurrentMode, renderedMode));

        Assert.Contains("role=\"alert\"", host.Html);
        Assert.Contains("The review mode changed while the switch was being applied; it is now", host.Html);
        Assert.Contains(
            concurrentMode == ReviewMode.Autonomous ? "Full autonomy" : "Human approval",
            host.Html);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                concurrentMode,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }
    }

    [Theory]
    [InlineData(
        LoopStopReason.BudgetExhausted,
        "Budget exhausted",
        "The project budget of $10.00 is exhausted: $10.00 spent by terminal runs.")]
    [InlineData(
        LoopStopReason.Deadline,
        "Deadline reached",
        "The loop deadline of 2026-12-01 09:30:00 UTC was reached at 2026-12-01 10:30:00 UTC.")]
    [InlineData(
        LoopStopReason.RepeatedFailure,
        "Repeated failures",
        "The last 3 terminal runs for the project all failed.")]
    [InlineData(
        LoopStopReason.NoProgress,
        "No progress",
        "No task reached Done in the last 60 minute(s) (since 2026-12-01 08:30:00 UTC); repair the checkout and Start.")]
    public async Task StoppedLoop_RendersEverySupervisorStopGateReason(
        LoopStopReason reason,
        string label,
        string detail)
    {
        var graph = await SeedLoopAsync(LoopStatus.Stopped, reason, detail);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains(">Stopped<", host.Html);
        Assert.Contains(label, host.Html);
        Assert.Contains(detail, host.Html);
        Assert.Contains("data-loop-action=\"start\"", host.Html);
    }

    [Fact]
    public async Task BudgetPanel_RendersProjectAndDailySpendAgainstTheirLimits()
    {
        const string detail = "The project budget of $10.00 is exhausted: $10.00 spent by terminal runs.";
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.BudgetExhausted,
            detail,
            budgetUsd: 10m,
            dailyBudgetUsd: 2m,
            terminalRunCost: 10m);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: new ManualTimeProvider(Now));

        Assert.Contains("data-testid=\"loop-budget\"", host.Html);
        Assert.Contains("data-testid=\"loop-budget-project\"", host.Html);
        Assert.Contains("data-exhausted=\"true\"", host.Html);
        Assert.Contains("$10.00 / $10.00", host.Html);
        Assert.Contains("data-testid=\"loop-budget-daily\"", host.Html);
        Assert.Contains("$10.00 / $2.00", host.Html);
        Assert.Contains(">Budget exhausted<", host.Html);
        Assert.Contains(detail, host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersPauseAndStopWithQueueActiveTaskAndLiveWorker()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Running,
            readyTasks: 1,
            activeTaskTitle: "persisted-active-task");

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.Tick();

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains(">Running<", host.Html);
        Assert.Contains("1 ready", host.Html);
        Assert.Contains("persisted-active-task", host.Html);
        Assert.Contains("data-loop-action=\"pause\"", host.Html);
        Assert.Contains("data-loop-action=\"stop\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"start\"", host.Html);
        Assert.Contains("Supervisor worker-1 is alive", host.Html);
        Assert.Contains("tick ", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersTheWaitingForWorkerLaneStatus()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.Tick();
        state.SetStatus("waiting for worker lane");

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("data-testid=\"loop-worker-status\"", host.Html);
        Assert.Contains("Worker status: waiting for worker lane", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersTheWaitingForReviewStatus()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.Tick();
        state.SetStatus("waiting for review");

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("data-testid=\"loop-worker-status\"", host.Html);
        Assert.Contains("Worker status: waiting for review", host.Html);
        Assert.DoesNotContain("Worker status: waiting for retry", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersTheLastLeaseRecoveryCountAndTime()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.BeginRecovery();
        state.CompleteRecovery(Now, 2);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("Lease recovery", host.Html);
        Assert.Contains("2 recovered", host.Html);
        Assert.DoesNotContain("not run yet", host.Html);
        Assert.DoesNotContain("Last attempt failed", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersAFailedLeaseRecoveryWithoutInventingHealth()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.BeginRecovery();
        state.FailRecovery(Now, "the database connection was closed");

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("Lease recovery", host.Html);
        Assert.Contains("failed", host.Html);
        Assert.Contains("the database connection was closed", host.Html);
        Assert.DoesNotContain("not run yet", host.Html);
    }

    [Fact]
    public async Task PausedLoop_RendersResumeAndStopAndThePauseReason()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            "Paused by human.");

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains(">Paused<", host.Html);
        Assert.Contains("Paused by human", host.Html);
        Assert.Contains("data-loop-action=\"resume\"", host.Html);
        Assert.Contains("data-loop-action=\"stop\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"start\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"pause\"", host.Html);
    }

    [Fact]
    public async Task DeployPausedLoop_RendersAReadablePauseReason()
    {
        // A deploy pauses loops with PausedForDeploy while the drain runs. The panel must not show
        // the raw enum name during that transient state.
        var graph = await SeedLoopAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedForDeploy,
            "Paused for an app deploy by ci-deploy.");

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains("Paused for deploy", host.Html);
        Assert.DoesNotContain("PausedForDeploy", host.Html);
        Assert.Contains("data-loop-action=\"resume\"", host.Html);
    }

    [Fact]
    public async Task StartAction_PersistsAndRendersTheReReadRunningState()
    {
        var graph = await SeedLoopAsync(LoopStatus.Stopped, LoopStopReason.StoppedByHuman, "Stopped by human.");
        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: new ManualTimeProvider(Now));

        await host.InvokeAsync(host.Panel.Component.StartLoopAsync);

        Assert.Contains(">Running<", host.Html);
        Assert.Contains("data-loop-action=\"pause\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"start\"", host.Html);
        Assert.DoesNotContain("Queue empty", host.Html);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(Now.AddHours(8), row.DeadlineAt);
    }

    [Fact]
    public async Task StartAction_RecordsTheSignedInAccountAsTheLoopActor()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            "Stopped by human.");
        var account = await SeedAccountAsync();
        var current = new MutableCurrentAccount(account.Id);
        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: new ManualTimeProvider(Now),
            currentAccount: current);

        await host.InvokeAsync(host.Panel.Component.StartLoopAsync);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Equal(account.Id.ToString("N"), row.UpdatedBy);
        Assert.Contains(account.Id.ToString("N"), host.Html);
    }

    [Fact]
    public async Task InvalidAction_RendersTheTypedMessageAndKeepsTheCurrentState()
    {
        var graph = await SeedLoopAsync(LoopStatus.Stopped, LoopStopReason.StoppedByHuman, "Stopped by human.");
        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        await host.InvokeAsync(host.Panel.Component.PauseLoopAsync);

        Assert.Contains("role=\"alert\"", host.Html);
        Assert.Contains("Cannot pause the loop while it is Stopped.", host.Html);
        Assert.Contains(">Stopped<", host.Html);
        Assert.Contains("data-loop-action=\"start\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"pause\"", host.Html);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, row.StopReason);
    }

    [Fact]
    public async Task ActionLostToAnotherActor_ReReadsTheirStateInsteadOfShowingOptimisticState()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains(">Running<", host.Html);

        // Another actor pauses between the panel's read and the click.
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectLoops.SingleAsync();
            row.Status = LoopStatus.Paused;
            row.StopReason = LoopStopReason.PausedByHuman;
            row.StopDetail = "Paused by another actor.";
            row.UpdatedBy = "another-actor";
            row.UpdatedAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await host.InvokeAsync(host.Panel.Component.PauseLoopAsync);

        Assert.Contains("role=\"alert\"", host.Html);
        Assert.Contains("Cannot pause the loop while it is Paused.", host.Html);
        Assert.Contains(">Paused<", host.Html);
        Assert.Contains("data-loop-action=\"resume\"", host.Html);
        Assert.DoesNotContain("data-loop-action=\"pause\"", host.Html);
        Assert.DoesNotContain(">Running<", host.Html);

        await using var verify = Database.CreateDbContext();
        var persisted = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, persisted.Status);
        Assert.Equal("another-actor", persisted.UpdatedBy);
        Assert.Equal("Paused by another actor.", persisted.StopDetail);
    }

    [Fact]
    public async Task RunningLoop_RendersRosterCapacityAsReadOnlyEvidence()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);

        // A second live project widens the process-wide pool. The panel must still show the
        // rendered project's own roster, not the pool total from another project.
        await using (var db = Database.CreateDbContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var otherRole = new Role
            {
                Name = $"other-role-{suffix}",
                AgentName = "other-agent",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            var otherProject = new Project
            {
                Name = $"other-{suffix}",
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            db.Projects.Add(otherProject);
            db.Roles.Add(otherRole);
            for (var index = 0; index < 2; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    Project = otherProject,
                    Role = otherRole,
                    DisplayName = $"Other {index}",
                    Initials = $"O{index}",
                    Color = "#ffffff",
                    DeskIndex = index
                });
            }

            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        // The live pool spans both projects (three agents) while this project has one.
        state.SetCapacity(3);
        state.AddActiveTask(Guid.NewGuid());

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("0 / 1 active", host.Html);
        Assert.DoesNotContain("0 / 3 active", host.Html);
        Assert.Contains("data-testid=\"loop-concurrency\"", host.Html);
        Assert.Contains("data-testid=\"loop-role-capacity\"", host.Html);
        Assert.Contains($"data-role=\"{graph.Role.Name}\"", host.Html);
        Assert.Contains("0/1 busy", host.Html);
        Assert.Contains("Hire an agent to raise its role", host.Html);

        // The global setting is gone: no number input, no Save action, no editable limit.
        Assert.DoesNotContain("loop-limit-input", host.Html);
        Assert.DoesNotContain("data-loop-action=\"save-limit\"", host.Html);
        Assert.DoesNotContain("type=\"number\"", host.Html);
        Assert.DoesNotContain("Max concurrent runs", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersThePoolSharePlanWithProjectNames()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running, readyTasks: 1);

        var suffix = Guid.NewGuid().ToString("N");
        var oldestName = $"voice-pilot-{suffix}";
        var middleName = $"renovation-portal-{suffix}";
        var drainingName = $"archived-{suffix}";
        Guid oldestId;
        Guid middleId;
        Guid drainingId;

        await using (var db = Database.CreateDbContext())
        {
            var oldest = new Project
            {
                Name = oldestName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            var middle = new Project
            {
                Name = middleName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            var draining = new Project
            {
                Name = drainingName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            db.Projects.AddRange(oldest, middle, draining);
            await db.SaveChangesAsync();
            oldestId = oldest.Id;
            middleId = middle.Id;
            drainingId = draining.Id;
        }

        // Build the fixture from the real allocator instead of hand-writing shares. Capacity 3 with
        // two free ready projects and a paused project still draining one run: the draining slot is
        // reserved, so the two remaining slots go one each to voice-pilot and renovation-portal and
        // this project waits. A hand-written 2/0 plan can never come out of Allocate and would show
        // the monopolization the task forbids.
        var eligible = new[] { oldestId, middleId, graph.Project.Id };
        var inFlight = new Dictionary<Guid, int>
        {
            [oldestId] = 1,
            [middleId] = 1,
            [graph.Project.Id] = 0,
            [drainingId] = 1
        };
        var plan = SupervisorFairShare
            .Allocate(eligible, capacity: 3, inFlightByProject: inFlight)
            .Select(share => share with { Active = inFlight.GetValueOrDefault(share.ProjectId) })
            .ToArray();

        Assert.Equal(1, plan.Single(share => share.ProjectId == oldestId).Slots);
        Assert.Equal(1, plan.Single(share => share.ProjectId == middleId).Slots);
        Assert.Equal(0, plan.Single(share => share.ProjectId == graph.Project.Id).Slots);
        Assert.Equal(3, plan.Sum(share => share.Active));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.SetCapacity(3);
        state.SetProjectLoads(plan);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        // The pool plan is visible on the board, with the project names resolved from the database,
        // so a human can see which project holds the slots and why this project is waiting. No
        // single project holds more than one of the free builder slots.
        Assert.Contains("data-testid=\"loop-shares\"", host.Html);
        Assert.Contains("Pool shares", host.Html);
        Assert.Contains("2 usable slots", host.Html);
        Assert.Contains("data-testid=\"loop-share-total\"", host.Html);
        Assert.Contains("data-usable-slots=\"2\"", host.Html);
        Assert.Contains(oldestName, host.Html);
        Assert.Contains(middleName, host.Html);
        Assert.Contains("1/1 active", host.Html);
        Assert.DoesNotContain("2/2 active", host.Html);

        Assert.Contains($"data-project=\"{oldestId}\"", host.Html);
        Assert.Contains($"data-project=\"{middleId}\"", host.Html);
        Assert.Contains($"data-project=\"{graph.Project.Id}\"", host.Html);
        Assert.Contains("data-waiting=\"true\"", host.Html);
        Assert.Contains("waiting · no slot", host.Html);

        // A paused project that is still draining a run keeps its row and its held slot visible.
        Assert.Contains(drainingName, host.Html);
        Assert.Contains("data-project=\"" + drainingId + "\"", host.Html);
        Assert.Contains("data-eligible=\"false\"", host.Html);
        Assert.Contains("draining 1", host.Html);

        Assert.Contains($"data-current-project=\"true\"", host.Html);
        Assert.Contains("Ready projects share the usable pool", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersAProjectFinishingAboveItsShareAndTheWaitingProject()
    {
        // The voice-pilot regression as the board shows it: the older project still holds both
        // pipelines from a wider moment, while this project has ready work and no slot. The plan
        // is built by the real allocator, so the over-share row is a state the policy can produce;
        // the label tells the human that the monopolist starts nothing new and this project gets
        // the next free slot.
        var graph = await SeedLoopAsync(LoopStatus.Running, readyTasks: 1);

        var suffix = Guid.NewGuid().ToString("N");
        var monopolistName = $"voice-pilot-{suffix}";
        Guid monopolistId;

        await using (var db = Database.CreateDbContext())
        {
            var monopolist = new Project
            {
                Name = monopolistName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev",
                CreatedAt = Now.AddMinutes(-5)
            };
            db.Projects.Add(monopolist);
            await db.SaveChangesAsync();
            monopolistId = monopolist.Id;
        }

        var eligible = new[] { monopolistId, graph.Project.Id };
        var inFlight = new Dictionary<Guid, int>
        {
            [monopolistId] = 2,
            [graph.Project.Id] = 0
        };
        var plan = SupervisorFairShare
            .Allocate(eligible, capacity: 2, inFlightByProject: inFlight)
            .Select(share => share with { Active = inFlight.GetValueOrDefault(share.ProjectId) })
            .ToArray();

        Assert.Equal(1, plan.Single(share => share.ProjectId == monopolistId).Slots);
        Assert.True(plan.Single(share => share.ProjectId == monopolistId).OverShare);
        Assert.True(plan.Single(share => share.ProjectId == graph.Project.Id).Waiting);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        state.SetCapacity(2);
        state.SetProjectLoads(plan);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("data-over-share=\"true\"", host.Html);
        Assert.Contains("over share · 2/1", host.Html);
        Assert.Contains("waiting · 0/1", host.Html);
        Assert.Contains("starts nothing new until those runs end", host.Html);
        Assert.Contains(monopolistName, host.Html);
    }

    [Fact]
    public async Task RunningLoop_PoolSharePanelShowsUsableProjectSlotsNotThePhantomGlobalTotal()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running, readyTasks: 1);

        var suffix = Guid.NewGuid().ToString("N");
        var voiceName = $"voice-pilot-{suffix}";
        var stoppedName = $"stopped-test-{suffix}";
        Guid voiceId;

        await using (var db = Database.CreateDbContext())
        {
            var voice = new Project
            {
                Name = voiceName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            var stopped = new Project
            {
                Name = stoppedName,
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            db.Projects.AddRange(voice, stopped);
            await db.SaveChangesAsync();
            voiceId = voice.Id;
        }

        // The reported bug: the old panel showed the global 16-slot total while the stopped test
        // project's 5 agents could not execute anything. Atrium has 6 agents and voice-pilot 5, so
        // every eligible project's slots and the panel total must stop at 11.
        var plan = SupervisorFairShare.Allocate(
                [graph.Project.Id, voiceId],
                capacity: 16,
                projectCapacities: new Dictionary<Guid, int>
                {
                    [graph.Project.Id] = 6,
                    [voiceId] = 5
                })
            .Select(share => share with { Active = 0 })
            .ToArray();

        Assert.Equal(6, plan.Single(share => share.ProjectId == graph.Project.Id).Slots);
        Assert.Equal(5, plan.Single(share => share.ProjectId == voiceId).Slots);
        Assert.Equal(11, plan.Sum(share => share.Slots));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.MarkAlive("worker-1");
        // The worker's old global width is left at 16 on purpose: the panel must derive the usable
        // total from the per-project slots and never present that misleading number.
        state.SetCapacity(16);
        state.SetProjectLoads(plan);

        await using var host = await LoopPanelHost.StartAsync(Database, graph.Project.Id, state, time);

        Assert.Contains("data-testid=\"loop-share-total\"", host.Html);
        Assert.Contains("data-usable-slots=\"11\"", host.Html);
        Assert.Contains("11 usable slots", host.Html);
        Assert.DoesNotContain("16 slots", host.Html);
        Assert.DoesNotContain(stoppedName, host.Html);
        Assert.Contains("data-slots=\"6\"", host.Html);
        Assert.Contains("data-slots=\"5\"", host.Html);
        Assert.Contains(voiceName, host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersWorkerHealthWithBuildCommitAndStaleState()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        var clock = new ManualTimeProvider(Now);
        Guid workerId;
        await using (var db = Database.CreateDbContext())
        {
            var worker = new WorkerNode
            {
                Name = "stale-pc",
                TokenHash = Guid.NewGuid().ToString("N"),
                MachineName = "STALE-PC",
                OperatingSystem = "Windows",
                AppVersion = "1.0.0",
                BuildCommit = "abc1234",
                LastSeenAt = Now.AddSeconds(-100),
                CreatedAt = Now.AddHours(-1)
            };
            db.Workers.Add(worker);
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;
            await db.SaveChangesAsync();
            workerId = worker.Id;
        }

        var factory = Database.CreateFactory();
        var audits = new PlatformMaintenanceAuditStore(factory);
        var coordinator = new PlatformMaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, clock),
            new WorkerCommandService(factory, clock, audits),
            audits,
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            Options.Create(new SupervisorOptions()),
            NullLogger<PlatformMaintenanceCoordinator>.Instance,
            new FixedBuildIdentity("new1234"),
            new DapperTaskQueue(factory, clock));

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: coordinator);

        Assert.Contains("data-testid=\"loop-worker-health\"", host.Html);
        Assert.Contains("data-testid=\"loop-worker-health-row\"", host.Html);
        Assert.Contains($"data-worker-id=\"{workerId}\"", host.Html);
        Assert.Contains("data-health=\"Stale\"", host.Html);
        Assert.Contains("data-build-commit=\"abc1234\"", host.Html);
        Assert.Contains("data-expected-build-commit=\"new1234\"", host.Html);
        Assert.Contains("data-build-state=\"Stale\"", host.Html);
        Assert.Contains("data-stale-worker=\"true\"", host.Html);
        Assert.Contains("Stale build", host.Html);
        Assert.Contains("abc1234", host.Html);
        Assert.Contains("stale-pc", host.Html);
    }

    [Fact]
    public async Task RunningLoop_RendersCzechWorkerHealthAndHeartbeatAgeFromTheCatalog()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        var clock = new ManualTimeProvider(Now);
        await using (var db = Database.CreateDbContext())
        {
            var worker = new WorkerNode
            {
                Name = "stale-pc",
                TokenHash = Guid.NewGuid().ToString("N"),
                MachineName = "STALE-PC",
                OperatingSystem = "Windows",
                AppVersion = "1.0.0",
                BuildCommit = "abc1234",
                LastSeenAt = Now.AddSeconds(-100),
                CreatedAt = Now.AddHours(-1)
            };
            db.Workers.Add(worker);
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;
            await db.SaveChangesAsync();
        }

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("cs");
        try
        {
            await using var host = await LoopPanelHost.StartAsync(
                Database,
                graph.Project.Id,
                time: clock,
                maintenance: CreateCoordinator(clock));

            Assert.Contains("Stav platformy", host.Html);
            Assert.Contains("Zpožděný · před 2 min", host.Html);
            Assert.DoesNotContain("Stale ·", host.Html);
            Assert.DoesNotContain("1m ago", host.Html);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task QueueEmptyLoopWithClaimableWork_RendersReadyToRecover()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            "The queue drained.",
            readyTasks: 1);
        var clock = new ManualTimeProvider(Now);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: CreateCoordinator(clock));

        // No tick is in progress on a read; the disposition means the next maintenance pass will
        // recover the loop, so the label must not claim a recovery is already happening.
        Assert.Contains("data-platform-state=\"RestartQueueEmpty\"", host.Html);
        Assert.Contains("data-claims-blocked=\"false\"", host.Html);
        Assert.Contains("Ready to recover", host.Html);
        Assert.DoesNotContain("Recovering", host.Html);
        Assert.DoesNotContain("loop-claims-blocked", host.Html);
    }

    [Fact]
    public async Task DeploymentDrain_ShowsClaimsBlockedAndNeverClaimReadyToRecover()
    {
        // A4: with a drain active the loop must not read as Ready to recover, because the
        // maintenance tick now refuses to start it until claims are open again.
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            "The queue drained.",
            readyTasks: 1);
        var clock = new ManualTimeProvider(Now);
        var gate = new MaintenanceGate();
        gate.BlockClaims();

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: CreateCoordinator(clock, gate));

        Assert.Contains("data-claims-blocked=\"true\"", host.Html);
        Assert.Contains("data-testid=\"loop-claims-blocked\"", host.Html);
        Assert.Contains("Claims blocked · deployment drain", host.Html);
        Assert.Contains("data-platform-state=\"HeldByDrain\"", host.Html);
        Assert.Contains("Held by deployment drain", host.Html);
        Assert.DoesNotContain("Ready to recover", host.Html);
    }

    [Fact]
    public async Task IdleQueueEmptyLoop_RendersAwaitingWorkWithoutAnAttentionBanner()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            "No ready task and no active run.");
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: coordinator);

        Assert.Contains("data-testid=\"loop-platform-health\"", host.Html);
        Assert.Contains("data-platform-state=\"AwaitingWork\"", host.Html);
        Assert.Contains("Awaiting work", host.Html);
        Assert.Contains("data-attention-reason=\"\"", host.Html);
        Assert.DoesNotContain("loop-platform-attention", host.Html);
        Assert.DoesNotContain("Needs attention", host.Html);
        Assert.DoesNotContain("AWAITINGWORK", host.Html);
    }

    [Fact]
    public async Task IdleQueueEmptyLoop_RendersCzechPlatformHealthFromTheCatalog()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            "No ready task and no active run.");
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock);

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("cs");
        try
        {
            await using var host = await LoopPanelHost.StartAsync(
                Database,
                graph.Project.Id,
                time: clock,
                maintenance: coordinator);

            Assert.Contains("Stav platformy", host.Html);
            Assert.Contains("Čeká na práci", host.Html);
            Assert.DoesNotContain("Platform health", host.Html);
            Assert.DoesNotContain("Awaiting work", host.Html);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData(LoopStopReason.PausedByHuman, "Paused by human.")]
    [InlineData(LoopStopReason.PausedForDeploy, "Paused for an app deploy by ci-deploy.")]
    public async Task PausedLoop_RendersPausedWithoutAnAttentionBanner(
        LoopStopReason reason,
        string detail)
    {
        var graph = await SeedLoopAsync(LoopStatus.Paused, reason, detail);
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: coordinator);

        Assert.Contains("data-platform-state=\"Paused\"", host.Html);
        Assert.Contains(">Paused<", host.Html);
        Assert.Contains("data-attention-reason=\"\"", host.Html);
        Assert.DoesNotContain("loop-platform-attention", host.Html);
        Assert.DoesNotContain("Needs attention", host.Html);
    }

    [Fact]
    public async Task HumanStoppedLoop_RendersTheNeutralStateWithoutAnAttentionBanner()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            "Stopped by human from the board.");
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: coordinator);

        Assert.Contains("data-platform-state=\"StoppedByHuman\"", host.Html);
        Assert.Contains(">Stopped by human<", host.Html);
        Assert.Contains("data-attention-reason=\"\"", host.Html);
        Assert.DoesNotContain("loop-platform-attention", host.Html);
        Assert.DoesNotContain("Needs attention", host.Html);
    }

    [Fact]
    public async Task RepeatedFailureLoop_RendersTheAttentionBannerWithHumanLabels()
    {
        var graph = await SeedLoopAsync(
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            "The last 3 terminal runs for the project all failed.");
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock);

        await using var host = await LoopPanelHost.StartAsync(
            Database,
            graph.Project.Id,
            time: clock,
            maintenance: coordinator);

        Assert.Contains("data-platform-state=\"NeedsAttention\"", host.Html);
        Assert.Contains("data-attention-reason=\"RepeatedFailure\"", host.Html);
        Assert.Contains("loop-platform-attention", host.Html);
        Assert.Contains("Needs attention · Repeated failure", host.Html);
        Assert.DoesNotContain("Needs attention · RepeatedFailure", host.Html);
        Assert.DoesNotContain("NEEDSATTENTION", host.Html);
    }

    [Fact]
    public async Task MissingProject_RendersNoLoopControlsAndSaysWhy()
    {
        await using var host = await LoopPanelHost.StartAsync(Database, projectId: null);

        Assert.Contains("Loop controls need a persisted project", host.Html);
        Assert.DoesNotContain("data-loop-action=", host.Html);
    }

    private PlatformMaintenanceCoordinator CreateCoordinator(
        TimeProvider clock,
        MaintenanceGate? maintenanceGate = null)
    {
        var factory = Database.CreateFactory();
        var audits = new PlatformMaintenanceAuditStore(factory);
        return new PlatformMaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, clock),
            new WorkerCommandService(factory, clock, audits),
            audits,
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            Options.Create(new SupervisorOptions()),
            NullLogger<PlatformMaintenanceCoordinator>.Instance,
            buildIdentity: null,
            queue: new DapperTaskQueue(factory, clock),
            maintenanceGate: maintenanceGate);
    }

    private async Task<Account> SeedAccountAsync()
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = "Loop operator",
            Email = $"{suffix}@example.test",
            NormalizedEmail = $"{suffix}@example.test",
            PasswordHash = "not-used-by-this-test",
            SecurityStamp = suffix,
            Role = AccountRole.Admin,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<TaskGraph> SeedLoopAsync(
        LoopStatus status,
        LoopStopReason? reason = null,
        string? detail = null,
        int readyTasks = 0,
        string? activeTaskTitle = null,
        decimal? budgetUsd = null,
        decimal? dailyBudgetUsd = null,
        decimal? terminalRunCost = null,
        ReviewMode reviewMode = ReviewMode.Human)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Project.ReviewMode = reviewMode;

        if (budgetUsd is { } budget)
        {
            graph.Project.BudgetUsd = budget;
        }

        if (dailyBudgetUsd is { } daily)
        {
            graph.Project.DailyBudgetUsd = daily;
        }

        if (terminalRunCost is { } cost)
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-5),
                EndedAt = Now.AddMinutes(-4),
                CostUsd = cost
            });
        }

        var seedTask = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
        seedTask.Status = WorkItemStatus.Done;

        for (var index = 0; index < readyTasks; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = $"ready-{index}",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Ready,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-5)
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = reason,
            StopDetail = detail,
            StartedAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null,
            DeadlineAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(7) : null,
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();

        if (activeTaskTitle is not null)
        {
            var activeTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = activeTaskTitle,
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Running,
                AvailableAt = Now.AddMinutes(-10),
                CreatedAt = Now.AddMinutes(-10)
            };
            db.TaskItems.Add(activeTask);
            await db.SaveChangesAsync();

            db.Runs.Add(new Run
            {
                TaskId = activeTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-5)
            });
            await db.SaveChangesAsync();
        }

        return graph;
    }

    private sealed class LoopPanelHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;

        private LoopPanelHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<LoopPanel> panel)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            Panel = panel;
        }

        public RenderedComponent<LoopPanel> Panel { get; }

        public string Html => _renderer.GetHtml(Panel.ComponentId);

        public static async Task<LoopPanelHost> StartAsync(
            DatabaseHarness database,
            Guid? projectId,
            SupervisorState? supervisorState = null,
            TimeProvider? time = null,
            PlatformMaintenanceCoordinator? maintenance = null,
            ICurrentAccount? currentAccount = null)
        {
            time ??= TimeProvider.System;
            var factory = database.CreateFactory();
            var state = supervisorState ?? new SupervisorState(time);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton(time);
            services.AddSingleton(new ProjectLoopStore(factory, time));
            services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
            services.AddSingleton(state);
            services.AddSingleton(new SupervisorSignal(time));
            services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            if (maintenance is not null)
            {
                services.AddSingleton(maintenance);
            }

            if (currentAccount is not null)
            {
                services.AddSingleton(currentAccount);
                services.AddScoped<IProjectAccess>(
                    _ => new ProjectAccessService(factory, currentAccount));
            }

            services.AddSingleton<LoopControlService>();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            });

            var panel = await renderer.RenderAsync<LoopPanel>(parameters);
            return new LoopPanelHost(provider, renderer, parameters, panel);
        }

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();

                // Re-applying the same parameters makes ComponentBase render once more after the
                // action has produced its final state; capture that render rather than the
                // intermediate "busy" batch.
                nextRender = _renderer.NextRenderAsync();
                await Panel.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
