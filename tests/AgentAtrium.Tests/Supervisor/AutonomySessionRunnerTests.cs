using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Deterministic autonomy runner tests. Every test seeds durable rows, drives the real runner with
/// a fake clock and asserts the persisted session, proposal and task state. No OpenCode, queue claim
/// or background worker is involved.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AutonomySessionRunnerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
    private const string WorkerId = "autonomy-test";

    [Fact]
    public async Task Tick_CreatesOneSessionPerOccurrence_AndARestartDoesNotDuplicate()
    {
        var graph = await SeedProjectAsync();
        var start = Now.AddMinutes(-1);
        await AddScheduleAsync(graph.Project.Id, start, AutonomyRecurrence.OneOff);
        var clock = new ManualTimeProvider(Now);

        var first = await CreateRunner(clock).TickAsync();
        Assert.Equal(1, first.CreatedSessions);

        var second = await CreateRunner(clock).TickAsync();
        Assert.Equal(0, second.CreatedSessions);

        await using var db = Database.CreateDbContext();
        var sessions = await db.AutonomySessions.AsNoTracking().ToListAsync();
        var session = Assert.Single(sessions);
        Assert.Equal(start, session.ScheduledFor);
        Assert.Equal(
            AutonomyScheduleCalculator.OccurrenceKey(
                (await db.AutonomySchedules.AsNoTracking().SingleAsync()).Id,
                start),
            session.OccurrenceKey);
    }

    [Fact]
    public async Task Tick_ForALateDailySchedule_CreatesOnlyTheCurrentLocalOccurrence()
    {
        var graph = await SeedProjectAsync();
        var yesterdayMorning = Now.AddDays(-1).AddHours(-1);
        await AddScheduleAsync(graph.Project.Id, yesterdayMorning, AutonomyRecurrence.Daily);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var session = Assert.Single(await db.AutonomySessions.AsNoTracking().ToListAsync());
        Assert.Equal(Now.AddHours(-1), session.ScheduledFor);
    }

    [Fact]
    public async Task Tick_WithAnEmptyHumanQueue_CreatesANormalOrchestratorGoalWithSessionMetadata()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 1);
        var runner = CreateRunner(new ManualTimeProvider(Now));

        await runner.TickAsync();

        await using var db = Database.CreateDbContext();
        var savedSession = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.WaitingForDecision, savedSession.Status);
        Assert.NotNull(savedSession.StartedAt);

        var proposal = Assert.Single(await db.AutonomyProposals.AsNoTracking().ToListAsync());
        Assert.Equal(session.Id, proposal.SessionId);
        Assert.Equal(1, proposal.Ordinal);
        Assert.Equal(AutonomyProposalStatus.Submitted, proposal.Status);

        var goal = Assert.Single(await db.TaskItems.AsNoTracking().ToListAsync());
        Assert.Equal(graph.Role.Id, goal.RoleId);
        Assert.Equal(WorkItemStatus.Ready, goal.Status);
        Assert.Equal(session.Id, goal.AutonomySessionId);
        Assert.Equal(proposal.Id, goal.AutonomyProposalId);
        Assert.Equal(AutonomyWorkScope.ForSession(session.Id), goal.WorkScope);
        Assert.StartsWith("Autonomy:", goal.Title, StringComparison.Ordinal);
        Assert.Contains("fix your own failing tests", goal.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not merge, push to main", goal.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bypass review", goal.Description, StringComparison.OrdinalIgnoreCase);
        Assert.False(await db.TaskItems.AsNoTracking().AnyAsync(task => task.ParentTaskId != null));
    }

    [Theory]
    [InlineData(WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Review)]
    public async Task Tick_WhenAHumanTaskIsReadyRunningOrReview_DoesNotPropose(WorkItemStatus status)
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 1);
        await AddHumanTaskAsync(graph.Project.Id, status);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        Assert.Equal(0, await CountProposalsAsync(session.Id));
        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Running, saved.Status);
    }

    [Fact]
    public async Task Tick_BeforeTheScheduledStart_DoesNotStartOrPropose()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            scheduledFor: Now.AddMinutes(10),
            endsAt: Now.AddMinutes(70));

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        Assert.Equal(0, await CountProposalsAsync(session.Id));
        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Planned, saved.Status);
        Assert.Null(saved.StartedAt);
    }

    [Fact]
    public async Task Tick_WhenHumanWorkIsReadyRunningOrReview_DoesNotProposeUntilItIsDone()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);
        var human = await AddHumanTaskAsync(graph.Project.Id, WorkItemStatus.Ready);
        var runner = CreateRunner(new ManualTimeProvider(Now));

        await runner.TickAsync();
        Assert.Equal(0, await CountProposalsAsync(session.Id));

        await SetTaskStatusAsync(human.Id, WorkItemStatus.Done);
        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));

        // The first proposal's task is still in flight. Mark it Done, then a human task arrives:
        // it must suppress the second proposal until that human work is Done.
        await MarkProposalTasksDoneAsync(session.Id);
        var human2 = await AddHumanTaskAsync(graph.Project.Id, WorkItemStatus.Running);
        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));

        await SetTaskStatusAsync(human2.Id, WorkItemStatus.Done);
        await runner.TickAsync();
        Assert.Equal(2, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task Tick_IgnoresAutonomyScopedTasks_WhenCheckingTheHumanQueue()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 1);
        var otherSession = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 1,
            objective: "another session",
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-5));
        await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            otherSession.Id,
            proposalId: null,
            WorkItemStatus.Ready,
            "autonomy work from another session");

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        Assert.Equal(1, await CountProposalsAsync(session.Id));
        Assert.Equal(0, await CountProposalsAsync(otherSession.Id));
    }

    [Fact]
    public async Task Tick_CreatesAtMostMaxProposals_AndNeverDuplicatesThemOnARestart()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);
        var clock = new ManualTimeProvider(Now);
        var runner = CreateRunner(clock);

        await runner.TickAsync();
        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));

        await MarkProposalTasksDoneAsync(session.Id);
        await runner.TickAsync();
        Assert.Equal(2, await CountProposalsAsync(session.Id));

        await MarkProposalTasksDoneAsync(session.Id);
        await runner.TickAsync();
        Assert.Equal(2, await CountProposalsAsync(session.Id));

        await CreateRunner(clock).TickAsync();
        Assert.Equal(2, await CountProposalsAsync(session.Id));

        await using var db = Database.CreateDbContext();
        var ordinals = await db.AutonomyProposals
            .AsNoTracking()
            .Where(proposal => proposal.SessionId == session.Id)
            .OrderBy(proposal => proposal.Ordinal)
            .Select(proposal => proposal.Ordinal)
            .ToListAsync();
        Assert.Equal([1, 2], ordinals);
    }

    [Fact]
    public async Task Tick_AfterTheEndTime_CompletesTheSessionAndCreatesNoProposal()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(-1),
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Completed, saved.Status);
        Assert.Equal(AutonomyStopReason.EndTimeReached, saved.StopReason);
        Assert.Equal(0, await CountProposalsAsync(session.Id));

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();
        Assert.Equal(0, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task Tick_AtTheEndTime_FinalizesTheSession_AndTheDueSweepWritesOneWindowEndReport()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(-1),
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
        Assert.Equal(AutonomySessionStatus.Completed, saved.Status);
        Assert.NotNull(saved.EndedAt);

        // The hosted window sweep is what writes the end-of-window report; the runner only
        // finalizes the session. The sweep must find the just-ended session.
        var reports = CreateReportService(new ManualTimeProvider(Now));
        Assert.Equal(1, await reports.GenerateDueWindowEndReportsAsync());

        var report = await db.AutonomyReports.AsNoTracking().SingleAsync(row => row.SessionId == session.Id);
        Assert.Equal(AutonomyReportSchema.Version, report.SchemaVersion);
        Assert.Equal(1, report.Version);
        Assert.Equal("window_end", report.Trigger);
        Assert.Equal(Now, report.GeneratedAt);
        Assert.Equal(Now, report.WindowEnd);

        // A repeated tick and a repeated sweep are idempotent: no second version, no second row.
        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();
        Assert.Equal(0, await reports.GenerateDueWindowEndReportsAsync());
        Assert.Equal(1, await db.AutonomyReports.AsNoTracking().CountAsync(row => row.SessionId == session.Id));
    }

    [Fact]
    public async Task Tick_AfterTheEndTime_NeverCreatesTheNextProposal()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(30),
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));
        var clock = new ManualTimeProvider(Now);
        var runner = CreateRunner(clock);

        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));
        await MarkProposalTasksDoneAsync(session.Id);

        clock.Advance(TimeSpan.FromMinutes(31));
        await runner.TickAsync();

        Assert.Equal(1, await CountProposalsAsync(session.Id));
        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Completed, saved.Status);
        Assert.Equal(AutonomyStopReason.EndTimeReached, saved.StopReason);
    }

    [Fact]
    public async Task StopAsync_PersistsTheHumanStop_AndNoProposalIsCreatedAfterwards()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);
        var runner = CreateRunner(new ManualTimeProvider(Now));

        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));
        await MarkProposalTasksDoneAsync(session.Id);

        var stopped = await runner.StopAsync(graph.Project.Id, "human");
        Assert.True(stopped.Succeeded);
        Assert.Equal(AutonomySessionStatus.Cancelled, stopped.Session!.Status);
        Assert.Equal(AutonomyStopReason.StoppedByHuman, stopped.Session.StopReason);

        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task StopAsync_LetsAnInFlightRunFinishWithoutCancellingIt()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);
        var runner = CreateRunner(new ManualTimeProvider(Now));
        await runner.TickAsync();

        var goalId = await MarkProposalTaskRunningAsync(session.Id);
        await AddRunAsync(
            goalId,
            graph.Agent.Id,
            RunStatus.Running,
            0m,
            Now.AddSeconds(-10),
            attempt: 1);
        var queued = await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            session.Id,
            proposalId: null,
            WorkItemStatus.Ready,
            "queued autonomy work");

        var stopped = await runner.StopAsync(graph.Project.Id, "human");
        Assert.True(stopped.Succeeded);

        await using var db = Database.CreateDbContext();
        var tasks = await db.TaskItems.AsNoTracking().OrderBy(task => task.Title).ToListAsync();
        Assert.Equal(WorkItemStatus.Running, tasks.Single(task => task.Id == goalId).Status);
        Assert.Equal(WorkItemStatus.Cancelled, tasks.Single(task => task.Id == queued.Id).Status);
        var run = await db.Runs.AsNoTracking().SingleAsync();
        Assert.Equal(RunStatus.Running, run.Status);
        Assert.Null(run.EndedAt);
        Assert.Equal(AutonomySessionStatus.Cancelled, (await db.AutonomySessions.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task StopAsync_WithAFeatureInReview_LeavesItForHumanReviewAndCreatesNoNewRun()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-5));
        var review = await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            session.Id,
            proposalId: null,
            WorkItemStatus.Review,
            "autonomy feature in review");
        var runner = CreateRunner(new ManualTimeProvider(Now));

        var stopped = await runner.StopAsync(graph.Project.Id, "human");
        Assert.True(stopped.Succeeded);
        Assert.Equal(AutonomySessionStatus.Cancelled, stopped.Session!.Status);
        Assert.Equal(AutonomyStopReason.StoppedByHuman, stopped.Session.StopReason);
        Assert.NotNull(stopped.Session.EndedAt);

        await using (var db = Database.CreateDbContext())
        {
            // The review is in flight and stays for a human; stopping must not cancel or requeue it.
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == review.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Null(task.StopReason);
            Assert.Null(task.StopDetail);

            var saved = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
            Assert.Equal(AutonomySessionStatus.Cancelled, saved.Status);
            Assert.Equal(AutonomyStopReason.StoppedByHuman, saved.StopReason);
            Assert.NotNull(saved.EndedAt);
            Assert.Equal(0, await db.AutonomyProposals.AsNoTracking().CountAsync());
            Assert.False(await db.TaskItems.AsNoTracking().AnyAsync(row =>
                row.AutonomySessionId == session.Id &&
                row.Status != WorkItemStatus.Review));
        }

        // A later tick sees a terminal session and creates no proposal or runnable work.
        var tick = await runner.TickAsync();
        Assert.Equal(0, tick.CreatedSessions);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.AutonomyProposals.AsNoTracking().CountAsync());
        Assert.Single(await verify.TaskItems.AsNoTracking().ToListAsync());
        Assert.Equal(WorkItemStatus.Review, (await verify.TaskItems.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Tick_WhenReviewModeChangesToAutonomousMidSession_StopsTheActiveSession()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);
        var runner = CreateRunner(new ManualTimeProvider(Now));
        await runner.TickAsync();
        Assert.Equal(1, await CountProposalsAsync(session.Id));

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync();
            project.ReviewMode = ReviewMode.Autonomous;
            await db.SaveChangesAsync();
        }

        await runner.TickAsync();

        Assert.Equal(1, await CountProposalsAsync(session.Id));
        await using var verify = Database.CreateDbContext();
        var saved = await verify.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Failed, saved.Status);
        Assert.Equal(AutonomyStopReason.ReviewModeAutonomous, saved.StopReason);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, saved.Error);
        Assert.Equal(
            ReviewMode.Autonomous,
            (await verify.Projects.AsNoTracking().SingleAsync()).ReviewMode);
    }

    [Fact]
    public async Task Tick_WhenTheSessionBudgetIsExhausted_StopsAndCreatesNoProposal()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            budgetCapUsd: 1m,
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));
        var task = await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            session.Id,
            proposalId: null,
            WorkItemStatus.Done,
            "spent autonomy work");
        await AddRunAsync(task.Id, graph.Agent.Id, RunStatus.Succeeded, 1.5m, Now.AddMinutes(-5), attempt: 1);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Failed, saved.Status);
        Assert.Equal(AutonomyStopReason.BudgetExhausted, saved.StopReason);
        Assert.Equal(0, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task Tick_AfterRepeatedFailures_StopsAndCreatesNoProposal()
    {
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));
        var task = await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            session.Id,
            proposalId: null,
            WorkItemStatus.Done,
            "failed autonomy work");
        await AddRunAsync(task.Id, graph.Agent.Id, RunStatus.Failed, 0.2m, Now.AddMinutes(-6), attempt: 1);
        await AddRunAsync(task.Id, graph.Agent.Id, RunStatus.Failed, 0.2m, Now.AddMinutes(-5), attempt: 2);

        await CreateRunner(new ManualTimeProvider(Now), maxConsecutiveFailures: 2).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Failed, saved.Status);
        Assert.Equal(AutonomyStopReason.RepeatedFailure, saved.StopReason);
        Assert.Equal(0, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task Tick_WithInfrastructureOnlyFailureStreak_KeepsTheSessionRunning()
    {
        // Worker offline, a locked worktree DLL and worktree repair are infrastructure-shaped:
        // they retry on the task infrastructure budget and must not end the session's loop as
        // repeated agent failures.
        var graph = await SeedProjectAsync();
        var session = await AddSessionAsync(
            graph.Project.Id,
            maxProposals: 2,
            status: AutonomySessionStatus.Running,
            startedAt: Now.AddMinutes(-10));
        var task = await AddAutonomyTaskAsync(
            graph.Project.Id,
            graph.Role.Id,
            session.Id,
            proposalId: null,
            WorkItemStatus.Done,
            "infrastructure-failed autonomy work");
        await AddRunAsync(
            task.Id,
            graph.Agent.Id,
            RunStatus.Failed,
            0.1m,
            Now.AddMinutes(-6),
            attempt: 1,
            failureReason: RunFailureReason.Infrastructure,
            feedback: "worker offline");
        await AddRunAsync(
            task.Id,
            graph.Agent.Id,
            RunStatus.Failed,
            0.1m,
            Now.AddMinutes(-5),
            attempt: 2,
            failureReason: RunFailureReason.VerifyFailed,
            feedback: "error msb3026: Could not copy a worktree DLL; the file is being used by another process.");
        await AddRunAsync(
            task.Id,
            graph.Agent.Id,
            RunStatus.Failed,
            0.1m,
            Now.AddMinutes(-4),
            attempt: 3,
            failureReason: RunFailureReason.WorktreeFailed,
            feedback: "worktree repair failed");

        await CreateRunner(new ManualTimeProvider(Now), maxConsecutiveFailures: 2).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.NotEqual(AutonomySessionStatus.Failed, saved.Status);
        Assert.Null(saved.StopReason);
        Assert.Equal(1, await CountProposalsAsync(session.Id));
    }

    [Theory]
    [InlineData(LoopStatus.Paused, AutonomyStopReason.SupervisorPaused)]
    [InlineData(LoopStatus.Stopped, AutonomyStopReason.SupervisorStopped)]
    public async Task Tick_WhenTheSupervisorIsPausedOrStopped_StopsAndCreatesNoProposal(
        LoopStatus loopStatus,
        AutonomyStopReason expected)
    {
        var graph = await SeedProjectAsync(loopStatus);
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Skipped, saved.Status);
        Assert.Equal(expected, saved.StopReason);
        Assert.Equal(0, await CountProposalsAsync(session.Id));
    }

    [Fact]
    public async Task Tick_InAutonomousReviewMode_RefusesWithATypedPersistedMessageAndNeverChangesTheMode()
    {
        var graph = await SeedProjectAsync(reviewMode: ReviewMode.Autonomous);
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 2);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Skipped, saved.Status);
        Assert.Equal(AutonomyStopReason.ReviewModeAutonomous, saved.StopReason);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, saved.Error);
        Assert.Equal(0, await CountProposalsAsync(session.Id));
        Assert.Equal(
            ReviewMode.Autonomous,
            (await db.Projects.AsNoTracking().SingleAsync()).ReviewMode);
    }

    [Fact]
    public async Task StartAsync_InAutonomousReviewMode_ReturnsTheTypedRefusalAndPersistsIt()
    {
        var graph = await SeedProjectAsync(reviewMode: ReviewMode.Autonomous);
        var runner = CreateRunner(new ManualTimeProvider(Now));

        var result = await runner.StartAsync(
            graph.Project.Id,
            new StartAutonomySessionRequest("Improve something small."),
            "human");

        Assert.False(result.Succeeded);
        Assert.Equal(AutonomyControlError.ReviewModeAutonomous, result.Error);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, result.Message);
        Assert.NotNull(result.Session);
        Assert.Equal(AutonomyStopReason.ReviewModeAutonomous, result.Session!.StopReason);

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(saved.Id, result.Session.Id);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, saved.Error);
        Assert.Equal(ReviewMode.Autonomous, (await db.Projects.AsNoTracking().SingleAsync()).ReviewMode);
    }

    [Fact]
    public async Task StartAsync_WhenTheLoopIsStopped_RefusesAndPersistsTheTypedRefusal()
    {
        var graph = await SeedProjectAsync(LoopStatus.Stopped);
        var runner = CreateRunner(new ManualTimeProvider(Now));

        var result = await runner.StartAsync(
            graph.Project.Id,
            new StartAutonomySessionRequest("Improve the board.", DurationMinutes: 30, MaxProposals: 1),
            "human");

        Assert.False(result.Succeeded);
        Assert.Equal(AutonomyControlError.SupervisorStopped, result.Error);
        Assert.NotNull(result.Session);
        Assert.Equal(AutonomyStopReason.SupervisorStopped, result.Session!.StopReason);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(0, await db.AutonomyProposals.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.TaskItems.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Tick_WithoutAnOrchestrator_StopsWithATypedReason()
    {
        var graph = await SeedProjectAsync(withOrchestrator: false);
        var session = await AddSessionAsync(graph.Project.Id, maxProposals: 1);

        await CreateRunner(new ManualTimeProvider(Now)).TickAsync();

        await using var db = Database.CreateDbContext();
        var saved = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomySessionStatus.Failed, saved.Status);
        Assert.Equal(AutonomyStopReason.OrchestratorMissing, saved.StopReason);
        Assert.Equal(0, await CountProposalsAsync(session.Id));
    }

    private AutonomyReportService CreateReportService(TimeProvider clock)
    {
        var evidence = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions
            {
                RootPath = Path.Combine(Path.GetTempPath(), "atrium-autonomy-report-" + Guid.NewGuid().ToString("N"))
            }));

        return new AutonomyReportService(
            Database.CreateFactory(),
            evidence,
            clock,
            NullLogger<AutonomyReportService>.Instance);
    }

    private AutonomySessionRunner CreateRunner(
        ManualTimeProvider clock,
        int maxConsecutiveFailures = 3)
    {
        var factory = Database.CreateFactory();
        return new AutonomySessionRunner(
            factory,
            new ProjectLoopStore(factory, clock),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions
            {
                WorkerId = WorkerId,
                MaxConsecutiveFailures = maxConsecutiveFailures
            }),
            Options.Create(new AutonomyOptions
            {
                MissedGraceMinutes = 15,
                DefaultDurationMinutes = 60,
                DefaultMaxProposals = 1,
                DefaultBudgetCapUsd = 25m
            }),
            clock,
            NullLogger<AutonomySessionRunner>.Instance);
    }

    private async Task<ProjectGraph> SeedProjectAsync(
        LoopStatus loopStatus = LoopStatus.Running,
        ReviewMode reviewMode = ReviewMode.Human,
        bool withOrchestrator = true)
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"autonomy-{Guid.NewGuid():N}");
        project.ReviewMode = reviewMode;

        var role = new Role
        {
            Name = withOrchestrator ? "Orchestrator" : "Programmer",
            AgentName = withOrchestrator ? "orchestrator" : "programmer",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Aria",
            Initials = "AR",
            Color = "#ffffff",
            DeskIndex = 0
        };

        db.AddRange(project, role, agent);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = loopStatus,
            StartedAt = loopStatus is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null,
            UpdatedAt = Now,
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return new ProjectGraph(project, role, agent);
    }

    private async Task AddScheduleAsync(
        Guid projectId,
        DateTimeOffset start,
        AutonomyRecurrence recurrence)
    {
        await using var db = Database.CreateDbContext();
        db.AutonomySchedules.Add(new AutonomySchedule
        {
            ProjectId = projectId,
            Name = $"schedule-{Guid.NewGuid():N}",
            Objective = "Propose one small improvement.",
            Recurrence = recurrence,
            TimeZoneId = "UTC",
            StartAt = start,
            DurationMinutes = 60,
            MaxProposals = 1,
            BudgetCapUsd = 25m,
            Enabled = true,
            CreatedAt = Now
        });
        await db.SaveChangesAsync();
    }

    private async Task<AutonomySession> AddSessionAsync(
        Guid projectId,
        int maxProposals = 1,
        decimal budgetCapUsd = 25m,
        string objective = "Propose one small improvement.",
        DateTimeOffset? scheduledFor = null,
        DateTimeOffset? endsAt = null,
        AutonomySessionStatus status = AutonomySessionStatus.Planned,
        DateTimeOffset? startedAt = null)
    {
        var start = scheduledFor ?? Now.AddMinutes(-1);
        var session = new AutonomySession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            ScheduleId = null,
            OccurrenceKey = $"manual:{Guid.NewGuid():N}",
            ScheduledFor = start,
            Status = status,
            Objective = objective,
            StartedAt = startedAt,
            EndedAt = status is AutonomySessionStatus.Skipped or AutonomySessionStatus.Cancelled
                ? startedAt ?? Now
                : null,
            EndsAt = endsAt ?? start.AddMinutes(60),
            MaxProposals = maxProposals,
            BudgetCapUsd = budgetCapUsd,
            CreatedAt = Now
        };

        await using var db = Database.CreateDbContext();
        db.AutonomySessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    private async Task<TaskItem> AddHumanTaskAsync(Guid projectId, WorkItemStatus status)
    {
        var task = new TaskItem
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Title = $"human {status}",
            Description = "human work",
            AcceptanceCriteria = "done",
            Status = status,
            Priority = 2,
            Attempts = status == WorkItemStatus.Running ? 1 : 0,
            AgentAttempts = status == WorkItemStatus.Running ? 1 : 0,
            MaxAttempts = 3,
            CreatedAt = Now,
            AvailableAt = Now.AddMinutes(-1)
        };

        await using var db = Database.CreateDbContext();
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task<TaskItem> AddAutonomyTaskAsync(
        Guid projectId,
        Guid roleId,
        Guid sessionId,
        Guid? proposalId,
        WorkItemStatus status,
        string title)
    {
        var task = new TaskItem
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            RoleId = roleId,
            Title = title,
            Description = "autonomy work",
            AcceptanceCriteria = "done",
            Status = status,
            Priority = 2,
            Attempts = 0,
            MaxAttempts = 3,
            CreatedAt = Now,
            AvailableAt = Now.AddMinutes(-1),
            WorkScope = AutonomyWorkScope.ForSession(sessionId),
            AutonomySessionId = sessionId,
            AutonomyProposalId = proposalId
        };

        await using var db = Database.CreateDbContext();
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task AddRunAsync(
        Guid taskId,
        Guid agentId,
        RunStatus status,
        decimal cost,
        DateTimeOffset startedAt,
        int attempt,
        RunFailureReason? failureReason = null,
        string? feedback = null)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            Id = Guid.CreateVersion7(),
            TaskId = taskId,
            AgentInstanceId = agentId,
            Status = status,
            FailureReason = failureReason?.ToString(),
            Feedback = feedback,
            Attempt = attempt,
            StartedAt = startedAt,
            EndedAt = status is RunStatus.Succeeded or RunStatus.Failed or RunStatus.TimedOut
                or RunStatus.Cancelled
                ? startedAt.AddMinutes(1)
                : null,
            CostUsd = cost
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> MarkProposalTaskRunningAsync(Guid sessionId)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(row => row.AutonomySessionId == sessionId);
        task.Status = WorkItemStatus.Running;
        task.Attempts = 1;
        task.AgentAttempts = 1;
        task.LeaseOwner = "test-worker";
        task.LeaseUntil = Now.AddMinutes(10);
        task.StartedAt = Now.AddSeconds(-10);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private async Task SetTaskStatusAsync(Guid taskId, WorkItemStatus status)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, status));
    }

    private async Task MarkProposalTasksDoneAsync(Guid sessionId)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.AutonomySessionId == sessionId
                && task.Status != WorkItemStatus.Done
                && task.Status != WorkItemStatus.Cancelled)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(task => task.Status, WorkItemStatus.Done)
                .SetProperty(task => task.CompletedAt, Now));
    }

    private async Task<int> CountProposalsAsync(Guid sessionId)
    {
        await using var db = Database.CreateDbContext();
        return await db.AutonomyProposals
            .AsNoTracking()
            .CountAsync(proposal => proposal.SessionId == sessionId);
    }

    private sealed record ProjectGraph(Project Project, Role Role, AgentInstance Agent);
}
