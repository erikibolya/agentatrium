using System.Data.Common;
using System.Text.Json;
using AgentAtrium.Core.Delegation;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// M2.11 lifecycle tests: a real PostgreSQL collection, the real <see cref="DapperTaskQueue"/> and
/// the real <see cref="RunEventStore"/>. Each test seeds the exact durable state the executor
/// leaves behind — a terminal run plus (on success) a task in Review with its lease cleared — and
/// then applies the outcome.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RunLifecycleTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Clock = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const int BackoffSeconds = 30;
    private const decimal SeedCost = 0.05m;

    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task Apply_SuccessWithAutoComplete_MovesReviewToDoneAndUpdatesTheAgent()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Completed, result.Action);
        Assert.Equal(WorkItemStatus.Review, result.FromStatus);
        Assert.Equal(WorkItemStatus.Done, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.25m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(Clock, task.CompletedAt);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Clock, agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Review", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Done", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal(RunLifecycle.SupervisorActor, payload.RootElement.GetProperty("actor").GetString());
        Assert.Equal("Succeeded", payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal(claim.Attempt, payload.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal(run.Id, payload.RootElement.GetProperty("runId").GetGuid());
    }

    [Fact]
    public async Task Apply_OneTaskPlan_ReassignsTheGoalInsteadOfCreatingAChild()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.12m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "One specialist task",
            "Do the whole request.",
            "The specialist completes and verifies it.",
            1,
            3);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "One specialist can own this.",
            CompletesTask = true,
            DelegatedTasks = [spec]
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Reassigned, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.12m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(graph.Role.Id, task.RoleId);
        Assert.Equal("One specialist task", task.Title);
        Assert.Equal("Do the whole request.", task.Description);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(4, task.MaxAttempts);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.ClaimedAgentId);
        Assert.Null(task.StartedAt);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));

        var events = await ReadEventsAsync(run.Id);
        Assert.Contains(events, row => row.Type == "task.reassigned");
        Assert.True((await ReadAgentAsync(graph.Agent.Id)).CostToday > SeedCost);
    }

    [Fact]
    public async Task Apply_OneTaskPlan_PreservesTheSplitMarkerOnReassignment()
    {
        var graph = await SeedGraphAsync();
        var marker = ReviewSplitMarker.Build(Guid.CreateVersion7(), 2, "repeated-signature");
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Description = marker + "\n\nOriginal split goal.";
            await db.SaveChangesAsync();
        }

        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.01m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "Specialist owns the split",
            "Do the whole request.",
            "The specialist completes and verifies it.",
            1,
            3);

        var result = await CreateLifecycle().ApplyAsync(
            new RunOutcome
            {
                RunId = run.Id,
                Status = RunStatus.Succeeded,
                Summary = "One specialist can own this.",
                CompletesTask = true,
                DelegatedTasks = [spec]
            },
            claim);

        Assert.Equal(RunLifecycleAction.Reassigned, result.Action);
        var reassigned = await ReadTaskAsync(graph.Task.Id);
        Assert.True(ReviewSplitMarker.TryParse(reassigned.Description, out var parsed));
        Assert.Equal(2, parsed.Depth);
        Assert.Contains("Do the whole request.", reassigned.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_AutonomyOneTaskPlan_KeepsTheSessionProposalAndScopeMetadata()
    {
        var graph = await SeedGraphAsync();
        var (session, proposal) = await AttachAutonomyAsync(graph);
        var claim = await ClaimAsync(graph);
        Assert.Equal(session.Id, claim.Task.AutonomySessionId);
        Assert.Equal(proposal.Id, claim.Task.AutonomyProposalId);

        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.12m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "One autonomy specialist task",
            "Make one small improvement.",
            "The specialist changes one small area and verifies it.",
            2,
            3);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "One specialist owns the autonomy improvement.",
            CompletesTask = true,
            DelegatedTasks = [spec]
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Reassigned, result.Action);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(session.Id, task.AutonomySessionId);
        Assert.Equal(proposal.Id, task.AutonomyProposalId);
        Assert.Equal(AutonomyWorkScope.ForSession(session.Id), task.WorkScope);

        var reassigned = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == "task.reassigned");
        using var payload = JsonDocument.Parse(reassigned.PayloadJson);
        Assert.Equal(session.Id, payload.RootElement.GetProperty("autonomySessionId").GetGuid());
        Assert.Equal(proposal.Id, payload.RootElement.GetProperty("autonomyProposalId").GetGuid());
        Assert.Equal(AutonomyWorkScope.ForSession(session.Id), payload.RootElement.GetProperty("workScope").GetString());
    }

    [Fact]
    public async Task Apply_AutonomyMultiTaskPlan_RejectsTheProposalAndCreatesNoChildTask()
    {
        var graph = await SeedGraphAsync();
        var (session, proposal) = await AttachAutonomyAsync(graph);
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.2m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "First autonomy child",
            "Do part one.",
            "Part one is done.",
            2,
            3);
        var second = spec with { Title = "Second autonomy child" };
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "Split into two tasks.",
            CompletesTask = true,
            DelegatedTasks = [spec, second]
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.AutonomyMultiTaskRejected, result.StopReason);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.2m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.AutonomyMultiTaskRejected, task.StopReason);
        Assert.Contains("exactly one task", task.StopDetail, StringComparison.Ordinal);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));
            var savedProposal = await verify.AutonomyProposals.AsNoTracking().SingleAsync(row => row.Id == proposal.Id);
            Assert.Equal(AutonomyProposalStatus.Rejected, savedProposal.Status);
            Assert.NotNull(savedProposal.DecidedAt);

            var savedSession = await verify.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
            Assert.Equal(AutonomySessionStatus.Failed, savedSession.Status);
            Assert.Equal(AutonomyStopReason.MultiTaskProposalRejected, savedSession.StopReason);
            Assert.Contains("exactly one task", savedSession.Error, StringComparison.Ordinal);
        }

        var secondApply = await CreateLifecycle().ApplyAsync(outcome, claim);
        Assert.Equal(RunLifecycleAction.NoOp, secondApply.Action);
    }

    [Fact]
    public async Task Apply_AutonomyOneTaskPlan_WhenTheSessionEnded_BlocksWithoutReassigningOrRequeueing()
    {
        var graph = await SeedGraphAsync();
        var (session, proposal) = await AttachAutonomyAsync(graph);
        var claim = await ClaimAsync(graph);
        var endedAt = Clock.AddMinutes(-5);
        await SetAutonomySessionEndedAsync(
            session.Id,
            AutonomySessionStatus.Completed,
            AutonomyStopReason.EndTimeReached,
            endedAt);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.12m);
        var originalTitle = graph.Task.Title;
        var originalRoleId = graph.Task.RoleId;
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "One specialist task",
            "Do the whole request.",
            "The specialist completes and verifies it.",
            1,
            3);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "One specialist can own this.",
            CompletesTask = true,
            DelegatedTasks = [spec]
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Blocked, result.ToStatus);
        Assert.Equal(TaskStopReason.AutonomySessionEnded, result.StopReason);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.12m, result.CostAddedUsd);
        Assert.Contains("already Completed", result.Detail, StringComparison.Ordinal);
        Assert.Contains("no task was reassigned or created", result.Detail, StringComparison.Ordinal);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.AutonomySessionEnded, task.StopReason);
        Assert.Equal(originalTitle, task.Title);
        Assert.Equal(originalRoleId, task.RoleId);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.ClaimedAgentId);
        Assert.Equal(session.Id, task.AutonomySessionId);
        Assert.Equal(proposal.Id, task.AutonomyProposalId);
        Assert.Equal(1, task.Attempts);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));

            // The terminal session is the audit record: the refusal never rewrites it.
            var savedSession = await verify.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
            Assert.Equal(AutonomySessionStatus.Completed, savedSession.Status);
            Assert.Equal(AutonomyStopReason.EndTimeReached, savedSession.StopReason);
            Assert.Equal(endedAt, savedSession.EndedAt);
            Assert.Equal("the persisted end reason", savedSession.Error);
        }

        var events = await ReadEventsAsync(run.Id);
        Assert.DoesNotContain(events, row => row.Type == "task.reassigned");
        var transition = Assert.Single(events, row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Blocked", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("AutonomySessionEnded", payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal(TaskStopReason.AutonomySessionEnded.ToString(), payload.RootElement.GetProperty("stopReason").GetString());
        Assert.Equal(session.Id, payload.RootElement.GetProperty("autonomySessionId").GetGuid());
        Assert.Equal("Completed", payload.RootElement.GetProperty("autonomySessionStatus").GetString());

        // The blocked task is not a Ready row the queue can claim outside the session.
        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "ended-session-worker",
            TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Apply_AutonomyMultiTaskPlan_WhenTheSessionEnded_BlocksWithoutCreatingAChild()
    {
        var graph = await SeedGraphAsync();
        var (session, proposal) = await AttachAutonomyAsync(graph);
        var claim = await ClaimAsync(graph);
        var endedAt = Clock.AddMinutes(-5);
        await SetAutonomySessionEndedAsync(
            session.Id,
            AutonomySessionStatus.Cancelled,
            AutonomyStopReason.StoppedByHuman,
            endedAt);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.2m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "First autonomy child",
            "Do part one.",
            "Part one is done.",
            2,
            3);
        var second = spec with { Title = "Second autonomy child" };
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "Split into two tasks.",
            CompletesTask = true,
            DelegatedTasks = [spec, second]
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.AutonomySessionEnded, result.StopReason);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.2m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.AutonomySessionEnded, task.StopReason);
        Assert.Contains("planned 2 task(s)", task.StopDetail, StringComparison.Ordinal);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));

            // No child was created and neither the proposal nor the session audit changed.
            var savedProposal = await verify.AutonomyProposals.AsNoTracking().SingleAsync(row => row.Id == proposal.Id);
            Assert.Equal(AutonomyProposalStatus.Submitted, savedProposal.Status);
            Assert.Null(savedProposal.DecidedAt);

            var savedSession = await verify.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
            Assert.Equal(AutonomySessionStatus.Cancelled, savedSession.Status);
            Assert.Equal(AutonomyStopReason.StoppedByHuman, savedSession.StopReason);
            Assert.Equal(endedAt, savedSession.EndedAt);
            Assert.Equal("the persisted end reason", savedSession.Error);
        }

        var events = await ReadEventsAsync(run.Id);
        Assert.DoesNotContain(events, row => row.Type == "task.delegated");
        Assert.Single(events, row => row.Type == RunLifecycle.TransitionedEventType);

        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "ended-session-worker",
            TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Apply_Delegation_LeavesTheOpenGoalBacklogInsertsChildrenAndAddsCostOnce()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.25m);
        var spec = new DelegatedTaskSpec(
            graph.Role.Id,
            graph.Role.Name,
            "Delegated child",
            "Implement the child work.",
            "The child is Ready with the parent link.",
            2,
            4);
        var secondSpec = spec with { Title = "Delegated QA", Priority = 3 };
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "Split into two children.",
            CompletesTask = true,
            DelegatedTasks = [spec, secondSpec]
        };

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Delegated, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Backlog, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.25m, result.CostAddedUsd);

        var goal = await ReadTaskAsync(graph.Task.Id);
        // Delegated children are Ready, so the goal is open until the last child is Done.
        Assert.Equal(WorkItemStatus.Backlog, goal.Status);
        Assert.Null(goal.CompletedAt);
        Assert.Null(goal.LeaseOwner);
        Assert.Null(goal.ClaimedAgentId);

        await using (var db = Database.CreateDbContext())
        {
            var children = await db.TaskItems.AsNoTracking()
                .Where(task => task.ParentTaskId == goal.Id)
                .OrderBy(task => task.Priority)
                .ToListAsync();
            Assert.Equal(2, children.Count);
            Assert.Equal(WorkItemStatus.Ready, children[0].Status);
            Assert.Equal(graph.Role.Id, children[0].RoleId);
            Assert.Equal("Delegated child", children[0].Title);
            Assert.Equal(2, children[0].Priority);
            Assert.Equal(4, children[0].MaxAttempts);
            Assert.Equal(0, children[0].Attempts);
            Assert.Equal("Delegated QA", children[1].Title);
        }

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);

        var events = await ReadEventsAsync(run.Id);
        var delegated = Assert.Single(events, row => row.Type == "task.delegated");
        using var payload = JsonDocument.Parse(delegated.PayloadJson);
        Assert.Equal(2, payload.RootElement.GetProperty("delegatedCount").GetInt32());

        // A second application cannot duplicate the children or the cost.
        var second = await lifecycle.ApplyAsync(outcome, claim);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(2, await verify.TaskItems.CountAsync(task => task.ParentTaskId == goal.Id));
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
    }

    [Fact]
    public async Task Apply_LastChildDone_ClosesItsParentGoal()
    {
        var graph = await SeedGraphAsync();
        var parentId = await SeedParentGoalAsync(graph);
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);

        var result = await CreateLifecycle().ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Completed, result.Action);
        Assert.Equal(WorkItemStatus.Done, (await ReadTaskAsync(graph.Task.Id)).Status);

        var parent = await ReadTaskAsync(parentId);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.Equal(Clock, parent.CompletedAt);
    }

    [Fact]
    public async Task Apply_AlreadyDone_ClosesTheGoalWithoutChildren()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.10m);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "The goal is already implemented.",
            CompletesTask = true,
            DelegatedTasks = [],
            DelegationDisposition = DelegationDisposition.AlreadyDone,
            DelegationEvidence = "src/Foo.cs; test FooTests; commit abc123"
        };

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Delegated, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Done, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.10m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(Clock, task.CompletedAt);
        Assert.Null(task.StopReason);
        Assert.Contains("src/Foo.cs", task.StopDetail);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));
        }

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Equal(SeedCost + 0.10m, agent.CostToday);

        var events = await ReadEventsAsync(run.Id);
        var delegated = Assert.Single(events, row => row.Type == "task.delegated");
        using var payload = JsonDocument.Parse(delegated.PayloadJson);
        Assert.Equal("AlreadyDone", payload.RootElement.GetProperty("disposition").GetString());
        Assert.Equal(0, payload.RootElement.GetProperty("delegatedCount").GetInt32());
        Assert.Contains("src/Foo.cs", payload.RootElement.GetProperty("evidence").GetString());

        var second = await lifecycle.ApplyAsync(outcome, claim);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
    }

    [Fact]
    public async Task Apply_Duplicate_CancelsTheGoalWithoutChildren()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.07m);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "The goal duplicates existing task 42.",
            CompletesTask = true,
            DelegatedTasks = [],
            DelegationDisposition = DelegationDisposition.Duplicate,
            DelegationEvidence = "Task 'Existing endpoint' is Done and covers the same request."
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Delegated, result.Action);
        Assert.Equal(WorkItemStatus.Cancelled, result.ToStatus);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Cancelled, task.Status);
        Assert.Equal(TaskStopReason.Cancelled, task.StopReason);
        Assert.Contains("duplicate", task.StopDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Clock, task.CompletedAt);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));
        }

        Assert.Equal(SeedCost + 0.07m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
    }

    [Fact]
    public async Task Apply_Blocked_BlocksTheGoalWithoutChildren()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistDelegatedRunAsync(graph, claim, cost: 0.03m);
        var outcome = new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = "The goal cannot be planned safely.",
            CompletesTask = true,
            DelegatedTasks = [],
            DelegationDisposition = DelegationDisposition.Blocked,
            DelegationEvidence = "Needs a product decision about the data-retention period."
        };

        var result = await CreateLifecycle().ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Delegated, result.Action);
        Assert.Equal(WorkItemStatus.Blocked, result.ToStatus);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.HumanBlocked, task.StopReason);
        Assert.Contains("blocked", task.StopDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Null(task.CompletedAt);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.TaskItems.AnyAsync(row => row.ParentTaskId == task.Id));
        }

        Assert.Equal(SeedCost + 0.03m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
    }

    [Fact]
    public async Task Apply_SuccessWithAutoCompleteDisabled_LeavesReviewAndEmitsReviewPending()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle(autoCompleteReview: false);

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.ReviewPending, result.Action);
        Assert.Equal(WorkItemStatus.Review, result.FromStatus);
        Assert.Equal(WorkItemStatus.Review, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.25m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.CompletedAt);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Clock, agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);

        var events = await ReadEventsAsync(run.Id);
        var pending = Assert.Single(events, row => row.Type == RunLifecycle.ReviewPendingEventType);
        Assert.DoesNotContain(events, row => row.Type == RunLifecycle.TransitionedEventType);

        using var payload = JsonDocument.Parse(pending.PayloadJson);
        Assert.Equal("Review", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(RunLifecycle.SupervisorActor, payload.RootElement.GetProperty("actor").GetString());
        Assert.Equal(claim.Attempt, payload.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal(run.Id, payload.RootElement.GetProperty("runId").GetGuid());
    }

    [Fact]
    public async Task Apply_SuccessAfterLeaseRecovery_FindsTheMarkerAndDoesNotAddTheCostAgain()
    {
        // The crash window: the run succeeded with its commit but the executor never committed the
        // task transition, so recovery moves the task to Review and writes the lifecycle evidence.
        // The late lifecycle application must then be a no-op rather than charge the run twice.
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAwaitingRecoveryAsync(graph, claim, cost: 0.25m);

        var recovered = await Queue.RecoverExpiredAsync(
            graph.Project.Id,
            DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        Assert.Equal(WorkItemStatus.Review, (await ReadTaskAsync(graph.Task.Id)).Status);
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(
            await ReadEventsAsync(run.Id),
            row => row.Type == RunLifecycle.ReviewPendingEventType);

        var result = await CreateLifecycle(autoCompleteReview: false)
            .ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.NoOp, result.Action);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(
            await ReadEventsAsync(run.Id),
            row => row.Type == RunLifecycle.ReviewPendingEventType);
    }

    [Fact]
    public async Task Apply_SuccessWithProductionRetryingContext_CompletesReviewAndUpdatesTheAgent()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle(retrying: true);

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Completed, result.Action);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.25m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(Clock, task.CompletedAt);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Clock, agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Review", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Done", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal(RunLifecycle.SupervisorActor, payload.RootElement.GetProperty("actor").GetString());

        var second = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);
        Assert.Equal(0m, second.CostAddedUsd);
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
    }

    [Fact]
    public async Task Apply_ReviewPendingWithProductionRetryingContext_UpdatesTheAgentOnce()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle(autoCompleteReview: false, retrying: true);
        var outcome = RunOutcome.FromRun(run);

        var first = await lifecycle.ApplyAsync(outcome, claim);
        var second = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.ReviewPending, first.Action);
        Assert.True(first.AgentUpdated);
        Assert.Equal(0.25m, first.CostAddedUsd);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);

        Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.ReviewPendingEventType);
    }

    [Fact]
    public async Task Apply_ReviewPendingMarkerWriteFailure_RollsBackTheAgentCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var interceptor = new FailRunEventInsertInterceptor();
        var factory = Database.CreateRetryingFactory(
            options => options.AddInterceptors(interceptor));
        var lifecycle = CreateLifecycle(autoCompleteReview: false, factory: factory);

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim));
        Assert.Contains("scripted RunEvents insert failure", error.ToString(), StringComparison.Ordinal);
        Assert.True(interceptor.Attempts > 0);

        // The agent UPDATE ran before the marker INSERT, so this proves it was rolled back with
        // the failed marker instead of committing a cost without the marker.
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(graph.Task.Title, agent.CurrentTask);
        Assert.Equal(SeedCost, agent.CostToday);

        Assert.Empty(await ReadEventsAsync(run.Id));
    }

    [Fact]
    public async Task Apply_ReviewCasMissWithProductionRetryingContext_IsANoOpWithoutCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);

        // The review already moved on, for example back to Ready after changes were requested.
        await using (var db = Database.CreateRetryingDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == graph.Task.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Ready));
        }

        var lifecycle = CreateLifecycle(retrying: true);
        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.NoOp, result.Action);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.CompletedAt);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(graph.Task.Title, agent.CurrentTask);
        Assert.Equal(SeedCost, agent.CostToday);
        Assert.Empty(await ReadEventsAsync(run.Id));
    }

    [Fact]
    public async Task Apply_SuccessWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        await PersistOtherActiveRunAsync(graph, "newer task on the same agent");

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Completed, result.Action);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.25m, result.CostAddedUsd);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal("newer task on the same agent", agent.CurrentTask);
        Assert.Equal(Clock.AddMinutes(1), agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.25m, agent.CostToday);
    }

    [Fact]
    public async Task Apply_FailureWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed,
            cost: 0.4m,
            feedback: "the verify command exited 1");
        await PersistOtherActiveRunAsync(graph, "newer task on the same agent");

        var lifecycle = CreateLifecycle();
        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.4m, result.CostAddedUsd);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal("newer task on the same agent", agent.CurrentTask);
        Assert.Equal(Clock.AddMinutes(1), agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.4m, agent.CostToday);
    }

    [Fact]
    public async Task Apply_FailureBelowMaxAttempts_RequeuesWithBackoffAndUpdatesTheAgent()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed,
            cost: 0.4m,
            feedback: "the verify command exited 1");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.4m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.ClaimedAgentId);
        Assert.Equal(claim.Attempt, task.Attempts);
        Assert.Null(task.StopReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Clock, agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.4m, agent.CostToday);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Running", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Ready", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("VerifyFailed", payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), payload.RootElement.GetProperty("availableAt").GetDateTimeOffset());

        // A second application must not touch the task or the agent again: the queue guard fails
        // because the task is no longer Running under this claim.
        var second = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);
        Assert.Equal(0m, second.CostAddedUsd);
        Assert.Equal(SeedCost + 0.4m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
    }

    [Fact]
    public async Task Apply_MidRunBudgetExhausted_BlocksWithoutRetryingAndKeepsThePartialCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.BudgetExhausted,
            cost: 1.25m,
            feedback: "The task budget of $1.25 is exhausted: $1.25 spent by terminal runs.");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.BudgetExhausted, result.StopReason);
        Assert.Equal(WorkItemStatus.Blocked, result.ToStatus);
        Assert.True(result.AgentUpdated);
        Assert.Equal(1.25m, result.CostAddedUsd);
        Assert.Contains("not retried because a retry would keep spending", result.Detail, StringComparison.Ordinal);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, task.StopReason);
        Assert.Contains("$1.25", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        // A budget stop is a task stop, not an agent failure: the agent is free for other work.
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(SeedCost + 1.25m, agent.CostToday);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Running", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Blocked", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("BudgetExhausted", payload.RootElement.GetProperty("stopReason").GetString());
        Assert.Equal("BudgetExhausted", payload.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Apply_RunLessBudgetExhausted_BlocksTheClaimedTaskWithoutARunOrRetry()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var lifecycle = CreateLifecycle();
        var outcome = RunOutcome.NotStarted(
            RunFailureReason.BudgetExhausted,
            "The task budget of $2.00 is exhausted: $2.00 spent by terminal runs.");

        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.BudgetExhausted, result.StopReason);
        Assert.Null(result.RunId);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, task.StopReason);
        Assert.Contains("The task budget of $2.00 is exhausted", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Runs.AnyAsync(row => row.TaskId == graph.Task.Id));
    }


    [Fact]
    public async Task Apply_FailureAtMaxAttempts_BlocksWithTheMappedReasonAndSetsAgentError()
    {
        var graph = await SeedGraphAsync(maxAttempts: 1);
        var claim = await ClaimAsync(graph);
        Assert.Equal(1, claim.Attempt);

        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed,
            cost: 0.4m,
            feedback: "the verify command exited 1");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.VerifyFailed, result.StopReason);
        Assert.True(result.AgentUpdated);
        Assert.Equal(0.4m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.VerifyFailed, task.StopReason);
        Assert.Contains("verify command exited 1", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        // The block is the task's outcome; the finished run leaves the agent available for the
        // next task instead of painting the whole office broken.
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Clock, agent.StateChangedAt);
        Assert.Equal(SeedCost + 0.4m, agent.CostToday);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Running", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Blocked", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("VerifyFailed", payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal("VerifyFailed", payload.RootElement.GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task Apply_TimeoutAtTheLastAgentAttempt_RequeuesWithoutSpendingTheAttempt()
    {
        // Attempt 3 of 3 is claimed; the run hits the run deadline. The old lifecycle treated the
        // TimedOut run as a normal failure and blocked at the exhausted attempt budget.
        var graph = await SeedGraphAsync(maxAttempts: 3, attempts: 2);
        var claim = await ClaimAsync(graph);
        Assert.Equal(3, claim.Attempt);
        Assert.Equal(3, claim.Task.AgentAttempts);

        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.TimedOut,
            RunFailureReason.Timeout,
            cost: 0.2m,
            feedback: "The run did not become idle within 1800 seconds.");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);
        Assert.Null(result.StopReason);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(3, task.Attempts);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), task.AvailableAt);
        Assert.Null(task.StopReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);

        var transition = Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal("Timeout", payload.RootElement.GetProperty("reason").GetString());
        Assert.True(payload.RootElement.GetProperty("infrastructure").GetBoolean());
        Assert.Equal(1, payload.RootElement.GetProperty("infrastructureFailures").GetInt32());
        Assert.Equal("Ready", payload.RootElement.GetProperty("to").GetString());
    }

    [Fact]
    public async Task Apply_RepeatedInfrastructureFailure_BlocksWithAClearInfrastructureReason()
    {
        var graph = await SeedGraphAsync(maxAttempts: 3, attempts: 1);
        graph.Task.InfrastructureAttempts = 4;

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Update(graph.Task);
            await db.SaveChangesAsync();
        }

        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.Infrastructure,
            cost: 0.1m,
            feedback: "The worker did not finish 'opencode.createSession' in 600 seconds.");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.InfrastructureFailed, result.StopReason);
        Assert.Contains("infrastructure failures", result.Detail, StringComparison.OrdinalIgnoreCase);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.InfrastructureFailed, task.StopReason);
        Assert.Contains("5 of 5", task.StopDetail, StringComparison.Ordinal);
        Assert.Contains("opencode.createSession", task.StopDetail, StringComparison.Ordinal);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
    }

    [Fact]
    public async Task Apply_ActiveRunExists_RequeuesWithoutSpendingTheAgentAttempt()
    {
        var graph = await SeedGraphAsync(attempts: 1);
        var claim = await ClaimAsync(graph);
        Assert.Equal(2, claim.Task.Attempts);
        Assert.Equal(2, claim.Task.AgentAttempts);

        // The executor returns ActiveRunExists when ux_runs_active_task rejects the insert for this
        // claim. Model that durable state: an earlier non-terminal run still owns the task and the
        // fresh claim has already spent one agent attempt.
        var activeRun = await PersistActiveRunAsync(graph, attempt: 1);

        var outcome = RunOutcome.NotStarted(
            RunFailureReason.ActiveRunExists,
            "Another run is already active for this task.");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.Equal(WorkItemStatus.Running, result.FromStatus);
        Assert.Equal(WorkItemStatus.Ready, result.ToStatus);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(2, task.Attempts); // the monotonic claim sequence still advances
        Assert.Equal(1, task.AgentAttempts); // the claim's agent attempt was given back
        Assert.Equal(1, task.InfrastructureAttempts); // charged to the separate budget
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);
        Assert.Null(task.ClaimedAgentId);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);

        // The run that still owns the task is not the lifecycle's to change.
        Assert.Equal(RunStatus.Running, (await ReadRunAsync(activeRun.Id)).Status);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(graph.Task.Title, agent.CurrentTask);
        Assert.Equal(Clock.AddMinutes(-10), agent.StateChangedAt);
        Assert.Equal(SeedCost, agent.CostToday);

        Assert.Empty(await ReadAllEventsAsync());
    }

    [Fact]
    public async Task Apply_RepeatedActiveRunExists_BlocksOnTheInfrastructureBudget()
    {
        var graph = await SeedGraphAsync(attempts: 1);
        graph.Task.InfrastructureAttempts = 4;

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Update(graph.Task);
            await db.SaveChangesAsync();
        }

        var claim = await ClaimAsync(graph);
        await PersistActiveRunAsync(graph, attempt: 1);
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(
            RunOutcome.NotStarted(
                RunFailureReason.ActiveRunExists,
                "Another run is already active for this task."),
            claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.InfrastructureFailed, result.StopReason);
        Assert.Contains("ActiveRunExists", result.Detail, StringComparison.Ordinal);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.InfrastructureFailed, task.StopReason);
        Assert.Contains("5 of 5", task.StopDetail, StringComparison.Ordinal);
        Assert.Contains("ActiveRunExists", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.ClaimedAgentId);

        // The agent still owns the active run, so a run-less collision decision must not touch it.
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(graph.Task.Title, agent.CurrentTask);
        Assert.Equal(SeedCost, agent.CostToday);
        Assert.Empty(await ReadAllEventsAsync());
    }

    [Theory]
    [InlineData(RunFailureReason.AgentMissing)]
    [InlineData(RunFailureReason.ProjectMissing)]
    [InlineData(RunFailureReason.PromptFailed)]
    public async Task Apply_ConfigurationFailures_BlockAsHumanBlockedWithoutCost(RunFailureReason reason)
    {
        var graph = await SeedGraphAsync(agentWorking: false);
        var claim = await ClaimAsync(graph);
        var outcome = RunOutcome.NotStarted(reason, $"configuration failure: {reason}");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.HumanBlocked, result.StopReason);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.HumanBlocked, task.StopReason);
        Assert.Contains($"configuration failure: {reason}", task.StopDetail, StringComparison.Ordinal);
        Assert.Null(task.LeaseOwner);

        // The executor never reached the start transition, so the lifecycle must not move the
        // agent: it stays Idle and never shows a task it did not run.
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Null(agent.StateChangedAt);
        Assert.Equal(SeedCost, agent.CostToday);

        Assert.Empty(await ReadAllEventsAsync());
    }

    [Fact]
    public async Task Apply_LeaseExpiredAfterRecovery_IsANoOpAndDoesNotAddCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.LeaseExpired,
            cost: 0.4m,
            feedback: "the supervisor lease expired before the run finished");
        await SimulateRecoveryAsync(graph.Task.Id);
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.NoOp, result.Action);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.StopReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(SeedCost, agent.CostToday);
        Assert.Empty(await ReadAllEventsAsync());
    }

    [Fact]
    public async Task Apply_InvalidDelegationPlan_RetriesInsteadOfBlocking()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.DelegationPlanInvalid,
            cost: 0.05m,
            feedback: "The orchestrator plan was not accepted: acceptance criteria were too long.");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
    }

    [Fact]
    public async Task Apply_LeaseLostWhileTheClaimStillOwnsTheTask_RetriesOnTheInfrastructureBudget()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistFailedRunAsync(
            graph,
            claim,
            RunStatus.Failed,
            RunFailureReason.LeaseLost,
            cost: 0.2m,
            feedback: "the heartbeat could not renew the lease");
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(RunOutcome.FromRun(run), claim);

        // A lost lease is infrastructure, like an expired one: the normal agent attempt is given
        // back and the separate infrastructure budget advances. Only repeated infrastructure
        // failures block the task.
        Assert.Equal(RunLifecycleAction.Retried, result.Action);
        Assert.True(result.AgentUpdated);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(Clock.AddSeconds(BackoffSeconds), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);

        Assert.Equal(SeedCost + 0.2m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
    }

    [Fact]
    public async Task Apply_SameSuccessTwice_DoesNotDuplicateTheTransitionOrCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle();
        var outcome = RunOutcome.FromRun(run);

        var first = await lifecycle.ApplyAsync(outcome, claim);
        var second = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Completed, first.Action);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);
        Assert.Equal(0m, second.CostAddedUsd);
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.TransitionedEventType);
    }

    [Fact]
    public async Task Apply_StaleAutoCompleteForAnEarlierAttempt_DoesNotCompleteTheNewerReview()
    {
        var graph = await SeedGraphAsync();
        var firstClaim = await ClaimAsync(graph);
        var firstRun = await PersistSucceededRunAsync(graph, firstClaim, cost: 0.25m);

        // The first review was sent back, so attempt 2 is the latest run and now waits in Review.
        await RequeueReviewTaskAsync(graph.Task.Id, firstClaim.Attempt);
        var secondClaim = await ClaimAsync(graph);
        Assert.Equal(firstClaim.Attempt + 1, secondClaim.Attempt);
        var secondRun = await PersistSucceededRunAsync(graph, secondClaim, cost: 0.5m);

        var lifecycle = CreateLifecycle();

        // A delayed application for attempt 1 must not complete attempt 2's review or add its cost.
        var stale = await lifecycle.ApplyAsync(RunOutcome.FromRun(firstRun), firstClaim);

        Assert.Equal(RunLifecycleAction.NoOp, stale.Action);
        Assert.False(stale.AgentUpdated);
        Assert.Equal(0m, stale.CostAddedUsd);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Equal(secondClaim.Attempt, task.Attempts);
        Assert.Null(task.CompletedAt);
        Assert.Empty(await ReadEventsAsync(firstRun.Id));

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(SeedCost, agent.CostToday);

        // The current attempt still completes under the unchanged AutoCompleteReview policy.
        var current = await lifecycle.ApplyAsync(RunOutcome.FromRun(secondRun), secondClaim);

        Assert.Equal(RunLifecycleAction.Completed, current.Action);
        Assert.True(current.AgentUpdated);
        Assert.Equal(0.5m, current.CostAddedUsd);

        task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(Clock, task.CompletedAt);

        agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Equal(SeedCost + 0.5m, agent.CostToday);

        var transition = Assert.Single(
            await ReadEventsAsync(secondRun.Id),
            row => row.Type == RunLifecycle.TransitionedEventType);
        using var payload = JsonDocument.Parse(transition.PayloadJson);
        Assert.Equal(secondClaim.Attempt, payload.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal(secondRun.Id, payload.RootElement.GetProperty("runId").GetGuid());
    }

    [Fact]
    public async Task Apply_SameReviewPendingSuccessTwice_DoesNotDuplicateTheCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var run = await PersistSucceededRunAsync(graph, claim, cost: 0.25m);
        var lifecycle = CreateLifecycle(autoCompleteReview: false);
        var outcome = RunOutcome.FromRun(run);

        var first = await lifecycle.ApplyAsync(outcome, claim);
        var second = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.ReviewPending, first.Action);
        Assert.Equal(RunLifecycleAction.NoOp, second.Action);
        Assert.False(second.AgentUpdated);
        Assert.Equal(0m, second.CostAddedUsd);
        Assert.Equal(SeedCost + 0.25m, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
        Assert.Single(await ReadEventsAsync(run.Id), row => row.Type == RunLifecycle.ReviewPendingEventType);
        Assert.Equal(WorkItemStatus.Review, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task Apply_SuccessWithoutAPersistedRun_CompletesTheTaskWithoutAgentCost()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await PersistSucceededRunAsync(graph, claim, cost: 0.25m);

        var outcome = new RunOutcome
        {
            RunId = Guid.NewGuid(),
            Status = RunStatus.Succeeded
        };
        var lifecycle = CreateLifecycle();

        var result = await lifecycle.ApplyAsync(outcome, claim);

        Assert.Equal(RunLifecycleAction.Completed, result.Action);
        Assert.False(result.AgentUpdated);
        Assert.Equal(0m, result.CostAddedUsd);
        Assert.Equal(WorkItemStatus.Done, (await ReadTaskAsync(graph.Task.Id)).Status);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(SeedCost, agent.CostToday);
        Assert.Empty(await ReadAllEventsAsync());
    }

    [Fact]
    public async Task Apply_OutcomesWithoutATaskDecision_AreTypedNoOps()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var lifecycle = CreateLifecycle();

        var outcomes = new[]
        {
            RunOutcome.NotStarted(RunFailureReason.None, "nothing happened"),
            RunOutcome.NotStarted(RunFailureReason.Unexpected, "duplicate attempt"),
            new RunOutcome { Status = RunStatus.Running }
        };

        foreach (var outcome in outcomes)
        {
            var result = await lifecycle.ApplyAsync(outcome, claim);
            Assert.Equal(RunLifecycleAction.NoOp, result.Action);
            Assert.False(result.AgentUpdated);
            Assert.Equal(0m, result.CostAddedUsd);
        }

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal("lifecycle-worker", task.LeaseOwner);
        Assert.Equal(claim.Attempt, task.Attempts);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(SeedCost, agent.CostToday);
        Assert.Empty(await ReadAllEventsAsync());
    }

    [Fact]
    public void PlanTransition_IllegalPair_ThrowsThroughTheTaskStateMachine()
    {
        Assert.Throws<InvalidOperationException>(
            () => RunLifecycle.PlanTransition(WorkItemStatus.Done, WorkItemStatus.Ready));
        Assert.Throws<InvalidOperationException>(
            () => RunLifecycle.PlanTransition(WorkItemStatus.Blocked, WorkItemStatus.Done));

        Assert.Equal(
            WorkItemStatus.Done,
            RunLifecycle.PlanTransition(WorkItemStatus.Review, WorkItemStatus.Done));
        Assert.Equal(
            WorkItemStatus.Ready,
            RunLifecycle.PlanTransition(WorkItemStatus.Running, WorkItemStatus.Ready));
        Assert.Equal(
            WorkItemStatus.Blocked,
            RunLifecycle.PlanTransition(WorkItemStatus.Running, WorkItemStatus.Blocked));
    }

    [Fact]
    public void MapStopReason_CoversEveryBlockedFailureReason()
    {
        Assert.Equal(TaskStopReason.VerifyFailed, RunLifecycle.MapStopReason(RunFailureReason.VerifyFailed, RunStatus.Failed));
        Assert.Equal(TaskStopReason.Timeout, RunLifecycle.MapStopReason(RunFailureReason.Timeout, RunStatus.TimedOut));
        Assert.Equal(TaskStopReason.WorktreeFailed, RunLifecycle.MapStopReason(RunFailureReason.WorktreeFailed, RunStatus.Failed));
        Assert.Equal(TaskStopReason.OpenCodeFailed, RunLifecycle.MapStopReason(RunFailureReason.OpenCodeFailed, RunStatus.Failed));
        Assert.Equal(TaskStopReason.EmptyDiff, RunLifecycle.MapStopReason(RunFailureReason.EmptyDiff, RunStatus.Failed));
        Assert.Equal(TaskStopReason.SessionDirectory, RunLifecycle.MapStopReason(RunFailureReason.SessionDirectory, RunStatus.Failed));
        Assert.Equal(TaskStopReason.HumanBlocked, RunLifecycle.MapStopReason(RunFailureReason.AgentMissing, null));
        Assert.Equal(TaskStopReason.MaxAttempts, RunLifecycle.MapStopReason(RunFailureReason.Unexpected, RunStatus.Failed));
        Assert.Equal(TaskStopReason.MaxAttempts, RunLifecycle.MapStopReason(RunFailureReason.SupersededByMigration, RunStatus.Failed));
        Assert.Equal(TaskStopReason.Cancelled, RunLifecycle.MapStopReason(RunFailureReason.None, RunStatus.Cancelled));
    }

    private RunLifecycle CreateLifecycle(
        bool autoCompleteReview = true,
        bool retrying = false,
        IDbContextFactory<AtriumDbContext>? factory = null)
    {
        var clock = new ManualTimeProvider(Clock);
        factory ??= retrying ? Database.CreateRetryingFactory() : Database.CreateFactory();

        return new RunLifecycle(
            factory,
            Queue,
            new RunEventStore(factory, clock),
            Options.Create(new SupervisorOptions
            {
                AutoCompleteReview = autoCompleteReview,
                RetryBackoffSeconds = BackoffSeconds
            }),
            clock,
            NullLogger<RunLifecycle>.Instance);
    }

    private async Task<Guid> SeedParentGoalAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var parent = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "parent goal",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Backlog,
            CreatedAt = Clock.AddHours(-1),
            AvailableAt = Clock.AddHours(-1)
        };
        db.TaskItems.Add(parent);
        var child = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
        child.ParentTaskId = parent.Id;
        await db.SaveChangesAsync();
        return parent.Id;
    }

    private async Task<TaskGraph> SeedGraphAsync(
        int maxAttempts = 3,
        int attempts = 0,
        bool agentWorking = true)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        graph.Task.MaxAttempts = maxAttempts;
        graph.Task.Attempts = attempts;
        graph.Task.AgentAttempts = attempts;

        // The pre-run state the lifecycle must replace: normally the agent is visibly working
        // and already carries some of today's cost. A configuration failure that never starts a
        // run starts from Idle instead, because the executor must not have touched the agent.
        graph.Agent.State = agentWorking ? AgentState.Working : AgentState.Idle;
        graph.Agent.CurrentTask = agentWorking ? graph.Task.Title : null;
        graph.Agent.StateChangedAt = agentWorking ? Clock.AddMinutes(-10) : null;
        graph.Agent.CostToday = SeedCost;

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<(AutonomySession Session, AutonomyProposal Proposal)> AttachAutonomyAsync(
        TaskGraph graph)
    {
        var session = new AutonomySession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = graph.Project.Id,
            ScheduleId = null,
            OccurrenceKey = $"manual:{Guid.NewGuid():N}",
            ScheduledFor = Clock,
            Status = AutonomySessionStatus.Running,
            Objective = "One small autonomy improvement",
            StartedAt = Clock,
            EndsAt = Clock.AddHours(1),
            MaxProposals = 1,
            BudgetCapUsd = 25m,
            CreatedAt = Clock
        };
        var proposal = new AutonomyProposal
        {
            Id = Guid.CreateVersion7(),
            SessionId = session.Id,
            Ordinal = 1,
            Title = "Autonomy proposal",
            Summary = "summary",
            Rationale = "rationale",
            Status = AutonomyProposalStatus.Submitted,
            CreatedAt = Clock
        };

        await using var db = Database.CreateDbContext();
        db.AutonomySessions.Add(session);
        db.AutonomyProposals.Add(proposal);
        await db.SaveChangesAsync();

        var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
        task.AutonomySessionId = session.Id;
        task.AutonomyProposalId = proposal.Id;
        task.WorkScope = AutonomyWorkScope.ForSession(session.Id);
        await db.SaveChangesAsync();

        graph.Task.AutonomySessionId = session.Id;
        graph.Task.AutonomyProposalId = proposal.Id;
        graph.Task.WorkScope = AutonomyWorkScope.ForSession(session.Id);
        return (session, proposal);
    }

    private async Task SetAutonomySessionEndedAsync(
        Guid sessionId,
        AutonomySessionStatus status,
        AutonomyStopReason reason,
        DateTimeOffset endedAt)
    {
        await using var db = Database.CreateDbContext();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "AutonomySessions"
            SET "Status" = {status.ToString()},
                "StopReason" = {reason.ToString()},
                "EndedAt" = {endedAt},
                "Error" = {"the persisted end reason"}
            WHERE "Id" = {sessionId}
            """);
        Assert.Equal(1, rows);
    }

    private async Task<TaskClaim> ClaimAsync(TaskGraph graph)
    {
        var claim = await Queue.TryClaimAsync(
            graph.Project.Id,
            "lifecycle-worker",
            TimeSpan.FromMinutes(10));

        Assert.NotNull(claim);
        return claim;
    }

    /// <summary>Reproduces the executor's lease-guarded success state without starting a run.</summary>
    private async Task<Run> PersistSucceededRunAsync(TaskGraph graph, TaskClaim claim, decimal cost)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = $"ses_{Guid.NewGuid():N}",
            Status = RunStatus.Succeeded,
            Attempt = claim.Attempt,
            WorktreePath = "/tmp/agentatrium-tests/worktree",
            BranchName = $"atrium/{graph.Task.Id:N}",
            CommitSha = new string('a', 40),
            Summary = "the fake agent completed the task",
            StartedAt = Clock,
            EndedAt = Clock.AddMinutes(5),
            CostUsd = cost
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var review = WorkItemStatus.Review.ToString();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = {review},
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL
            WHERE "Id" = {graph.Task.Id}
              AND "Status" = 'Running'
              AND "Attempts" = {claim.Attempt}
            """);

        Assert.Equal(1, rows);
        return run;
    }

    /// <summary>
    /// Reproduces the recovery crash window: the run is already Succeeded with its commit, but the
    /// task is still Running under a lease that has expired. Recovery, not the lifecycle, must
    /// apply the review-pending evidence.
    /// </summary>
    private async Task<Run> PersistSucceededRunAwaitingRecoveryAsync(
        TaskGraph graph,
        TaskClaim claim,
        decimal cost)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = $"ses_{Guid.NewGuid():N}",
            Status = RunStatus.Succeeded,
            Attempt = claim.Attempt,
            WorktreePath = "/tmp/agentatrium-tests/worktree",
            BranchName = $"atrium/{graph.Task.Id:N}",
            CommitSha = new string('b', 40),
            Summary = "the fake agent completed the task",
            StartedAt = Clock,
            EndedAt = Clock.AddMinutes(5),
            CostUsd = cost
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "LeaseUntil" = {Clock.AddMinutes(-1)}
            WHERE "Id" = {graph.Task.Id}
              AND "Status" = 'Running'
              AND "Attempts" = {claim.Attempt}
            """);

        Assert.Equal(1, rows);
        return run;
    }

    /// <summary>
    /// Reproduces a review that was sent back: the task returns to Ready at the same claim attempt,
    /// so the next claim increments the attempt while the earlier succeeded run stays in history.
    /// </summary>
    private async Task RequeueReviewTaskAsync(Guid taskId, int expectedAttempt)
    {
        await using var db = Database.CreateDbContext();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "TaskItems"
            SET "Status" = 'Ready',
                "LeaseOwner" = NULL,
                "LeaseUntil" = NULL,
                "ClaimedAgentId" = NULL,
                "StartedAt" = NULL,
                "AvailableAt" = {Clock}
            WHERE "Id" = {taskId}
              AND "Status" = 'Review'
              AND "Attempts" = {expectedAttempt}
            """);

        Assert.Equal(1, rows);
    }

    /// <summary>Reproduces the orchestrator success state: run Succeeded, goal still Running and leased.</summary>
    private async Task<Run> PersistDelegatedRunAsync(TaskGraph graph, TaskClaim claim, decimal cost)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = $"ses_{Guid.NewGuid():N}",
            Status = RunStatus.Succeeded,
            Attempt = claim.Attempt,
            WorktreePath = graph.Project.RepoPath,
            BranchName = graph.Project.DefaultBranch,
            Summary = "Orchestrator plan",
            StartedAt = Clock,
            EndedAt = Clock.AddMinutes(2),
            CostUsd = cost
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    /// <summary>Reproduces a terminal failed run; the task keeps its claim for the lifecycle.</summary>
    private async Task<Run> PersistFailedRunAsync(
        TaskGraph graph,
        TaskClaim claim,
        RunStatus status,
        RunFailureReason reason,
        decimal cost,
        string feedback)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = $"ses_{Guid.NewGuid():N}",
            Status = status,
            Attempt = claim.Attempt,
            WorktreePath = "/tmp/agentatrium-tests/worktree",
            BranchName = $"atrium/{graph.Task.Id:N}",
            FailureReason = reason.ToString(),
            Feedback = feedback,
            StartedAt = Clock,
            EndedAt = Clock.AddMinutes(1),
            CostUsd = cost
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    /// <summary>
    /// Adds a second ongoing run for the same agent on another task and publishes its live state.
    /// The agent already has another active run when the older run's lifecycle is applied.
    /// </summary>
    private async Task<Guid> PersistOtherActiveRunAsync(TaskGraph graph, string title)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            MaxAttempts = 3,
            CreatedAt = Clock,
            AvailableAt = Clock,
            StartedAt = Clock,
            LeaseOwner = "other-worker",
            LeaseUntil = Clock.AddMinutes(10)
        };

        db.TaskItems.Add(task);
        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = Clock.AddMinutes(1)
        });

        await db.SaveChangesAsync();

        await db.Agents
            .Where(agent => agent.Id == graph.Agent.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.State, AgentState.Working)
                .SetProperty(agent => agent.CurrentTask, (string?)title)
                .SetProperty(agent => agent.StateChangedAt, Clock.AddMinutes(1)));

        return task.Id;
    }

    /// <summary>
    /// Reproduces the durable state behind <see cref="RunFailureReason.ActiveRunExists"/>: a
    /// non-terminal run row already owns the claimed task, so the executor cannot insert another.
    /// </summary>
    private async Task<Run> PersistActiveRunAsync(TaskGraph graph, int attempt)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = attempt,
            StartedAt = Clock.AddMinutes(-1)
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task SimulateRecoveryAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();

        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(task => task.Status, WorkItemStatus.Ready)
                .SetProperty(task => task.LeaseOwner, (string?)null)
                .SetProperty(task => task.LeaseUntil, (DateTimeOffset?)null)
                .SetProperty(task => task.StartedAt, (DateTimeOffset?)null));
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task<AgentInstance> ReadAgentAsync(Guid agentId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
    }

    private async Task<Run> ReadRunAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Runs.AsNoTracking().SingleAsync(run => run.Id == runId);
    }

    private async Task<List<RunEvent>> ReadEventsAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        return await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToListAsync();
    }

    private async Task<List<RunEvent>> ReadAllEventsAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.RunEvents.AsNoTracking().ToListAsync();
    }

    /// <summary>
    /// Fails the marker INSERT (not the marker SELECT) so a test can prove the agent cost and the
    /// review-pending marker roll back together.
    /// </summary>
    private sealed class FailRunEventInsertInterceptor : DbCommandInterceptor
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfMarkerInsert(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfMarkerInsert(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void ThrowIfMarkerInsert(DbCommand command)
        {
            if (!command.CommandText.Contains("INSERT INTO \"RunEvents\"", StringComparison.Ordinal))
            {
                return;
            }

            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("scripted RunEvents insert failure");
        }
    }
}
