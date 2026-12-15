using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The autonomy exit test. A due schedule creates a session and one proposal through the real
/// scheduler; the proposal then runs through the normal orchestrator delegation, worktree, run,
/// verify and reviewer pipeline; a human approve merges the verified commit into the project's
/// integration branch (never main) and the durable report is generated at the window end and on
/// demand. PostgreSQL, git and a scripted OpenCode server are real; the clock is injected.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class AutonomyEndToEndTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "autonomy-e2e";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(180);

    private const string PlanJson = """
        {
          "summary": "One specialist owns the autonomy improvement.",
          "tasks": [
            {
              "role": "Programmer",
              "title": "Implement the autonomy improvement",
              "description": "Write verified.marker so the toy verify command passes.",
              "acceptanceCriteria": "The verify command exits zero and the change is committed.",
              "priority": 1,
              "maxAttempts": 3
            }
          ]
        }
        """;

    private const string ApproveJson = """
        {
          "verdict": "approve",
          "summary": "The autonomy change is verified and ready to merge.",
          "findings": [
            { "file": "verified.marker", "line": 1, "severity": "nit", "message": "The marker is the fixture artifact." }
          ],
          "feedback": "The run passes verify and the reviewer approves it."
        }
        """;

    [Fact]
    public async Task ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the autonomy end-to-end test\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Orchestrator", StringComparison.Ordinal) == true
                ? PlanJson
                : prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                    ? ApproveJson
                    : "The fake builder completed the autonomy task.";

        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var graph = await SeedAsync(repo, now);
        await AddOneOffScheduleAsync(graph.Project.Id, now.AddMinutes(-1));
        var runner = CreateRunner(clock);

        var created = await runner.TickAsync();
        Assert.Equal(1, created.CreatedSessions);

        Guid sessionId;
        Guid proposalId;
        Guid goalId;
        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
            sessionId = session.Id;
            Assert.Equal(AutonomySessionStatus.WaitingForDecision, session.Status);
            Assert.Null(session.StopReason);
            Assert.NotNull(session.StartedAt);

            var proposal = await db.AutonomyProposals.AsNoTracking().SingleAsync();
            proposalId = proposal.Id;
            Assert.Equal(sessionId, proposal.SessionId);
            Assert.Equal(1, proposal.Ordinal);
            Assert.Equal(AutonomyProposalStatus.Submitted, proposal.Status);

            var goal = await db.TaskItems.AsNoTracking().SingleAsync();
            goalId = goal.Id;
            Assert.Equal(WorkItemStatus.Ready, goal.Status);
            Assert.Equal(sessionId, goal.AutonomySessionId);
            Assert.Equal(proposalId, goal.AutonomyProposalId);
            Assert.Equal(AutonomyWorkScope.ForSession(sessionId), goal.WorkScope);
            Assert.Equal(
                "Orchestrator",
                await db.Roles.AsNoTracking()
                    .Where(role => role.Id == goal.RoleId)
                    .Select(role => role.Name)
                    .SingleAsync());
        }

        var loop = CreateLoop(server, graph, clock, out var reviewService);

        using var timeout = new CancellationTokenSource(TestTimeout);

        // Tick 1: the proposal goal is a normal Orchestrator task. The fake orchestrator returns a
        // one-task plan; the lifecycle reassigns the same goal to the specialist and keeps the
        // autonomy links and scope.
        var orchestration = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.RanTask, orchestration.Kind);
        Assert.True(orchestration.RunOutcome!.Succeeded, orchestration.RunOutcome.Feedback);
        Assert.Equal(RunLifecycleAction.Reassigned, orchestration.LifecycleResult!.Action);
        Assert.Equal(ReviewGateOutcome.Skipped, orchestration.Review!.Outcome);

        await using (var db = Database.CreateDbContext())
        {
            var goal = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == goalId);
            Assert.Equal(WorkItemStatus.Ready, goal.Status);
            Assert.Equal(sessionId, goal.AutonomySessionId);
            Assert.Equal(proposalId, goal.AutonomyProposalId);
            Assert.Equal(AutonomyWorkScope.ForSession(sessionId), goal.WorkScope);
            Assert.Equal(
                "Programmer",
                await db.Roles.AsNoTracking()
                    .Where(role => role.Id == goal.RoleId)
                    .Select(role => role.Name)
                    .SingleAsync());
        }

        // Tick 2: the reassigned specialist runs through the real worktree, verify and reviewer
        // pipeline. Human review mode leaves the approved run in Review for the human decision.
        var build = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.RanTask, build.Kind);
        Assert.True(build.RunOutcome!.Succeeded, build.RunOutcome.Feedback);
        Assert.Equal(RunLifecycleAction.ReviewPending, build.LifecycleResult!.Action);
        Assert.Equal(ReviewGateOutcome.Approved, build.Review!.Outcome);
        Assert.Equal(ReviewVerdict.Approve, build.Review.Verdict!.Verdict);

        Guid runId;
        string branch;
        string commit;
        string worktree;
        await using (var db = Database.CreateDbContext())
        {
            // The same task ran once as the Orchestrator planner and once as the reassigned
            // specialist. The builder run is the one with the reviewed commit.
            var run = await db.Runs.AsNoTracking()
                .SingleAsync(row => row.Id == build.RunOutcome!.RunId!.Value);
            runId = run.Id;
            branch = run.BranchName!;
            commit = run.CommitSha!;
            worktree = run.WorktreePath!;

            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Equal(0, run.VerifyExitCode);
            Assert.Contains("verified", run.VerifyStdout, StringComparison.Ordinal);
            Assert.Equal(graph.Project.VerifyCommand, run.VerifyCommand);
            Assert.NotEqual(repo.Path, worktree);
            Assert.True(Directory.Exists(worktree), "The reviewed worktree must be retained.");

            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == goalId);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Null(task.CompletedAt);

            var session = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == sessionId);
            Assert.Equal(AutonomySessionStatus.WaitingForDecision, session.Status);

            var reviewer = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == runId && row.Kind == ReviewSchema.ReviewKind);
            Assert.Equal(ApprovalStatus.Approved, reviewer.Status);
            Assert.NotNull(reviewer.DecidedAt);
        }

        var decision = await reviewService.DecideAsync(
            sessionId,
            goalId,
            runId,
            AutonomyDecisionKind.Approve);
        Assert.True(decision.Succeeded, decision.Message);
        Assert.NotNull(decision.Review);
        var feature = Assert.Single(decision.Review!.Features);
        Assert.Equal(goalId, feature.TaskId);
        Assert.Equal(WorkItemStatus.Done, feature.TaskStatus);
        Assert.NotNull(feature.Decision);
        Assert.Equal(AutonomyDecisionKind.Approve, feature.Decision!.Decision);
        Assert.Equal(ReviewActors.Human, feature.Decision.Actor);
        Assert.True(feature.Decision.Merged);
        Assert.Equal(ToyRepoFixture.BaseBranch, feature.Decision.DefaultBranch);
        Assert.False(string.IsNullOrWhiteSpace(feature.Decision.MergeCommitSha));
        Assert.False(feature.CanDecide);

        // Real git: the reviewed commit landed on dev, the worktree/branch were pruned and no
        // main branch was created or merged.
        Assert.True(File.Exists(Path.Combine(repo.Path, "verified.marker")));
        Assert.Equal(
            ToyRepoFixture.BaseBranch,
            repo.RunGit("rev-parse", "--abbrev-ref", "HEAD").StandardOutput.Trim());
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/main").Succeeded,
            "Approving an autonomy proposal must never create or merge main.");
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{branch}").Succeeded,
            "The approved run branch must be pruned after the merge.");
        Assert.False(Directory.Exists(worktree), "The approved run worktree must be pruned.");
        Assert.Contains(commit, repo.RunGit("log", "--format=%H", "-n", "5").StandardOutput);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == goalId);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.NotNull(task.CompletedAt);

            var decisionApproval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == runId && row.Kind == ReviewSchema.DecisionKind);
            var decisionPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(decisionApproval.PayloadJson);
            Assert.NotNull(decisionPayload);
            Assert.True(decisionPayload.Merged);
            Assert.Equal(ToyRepoFixture.BaseBranch, decisionPayload.DefaultBranch);
            Assert.Equal(commit, decisionPayload.CommitSha);

            var autonomyApproval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == runId && row.Kind == AutonomyReviewSchema.DecisionKind);
            Assert.Equal(ApprovalStatus.Approved, autonomyApproval.Status);
            var autonomyPayload = ReviewJson.Deserialize<AutonomyReviewDecisionPayload>(autonomyApproval.PayloadJson);
            Assert.NotNull(autonomyPayload);
            Assert.Equal(AutonomyDecisionKind.Approve, autonomyPayload.Decision);
            Assert.True(autonomyPayload.Merged);
            Assert.Equal(WorkItemStatus.Done, autonomyPayload.TaskStatusAfter);
        }

        // End of the session window: the scheduler completes the session, and the hosted
        // window sweep writes the durable window_end report before any read. GetAsync then
        // returns the persisted row and RegenerateAsync appends the on-demand version.
        clock.Advance(TimeSpan.FromMinutes(61));
        var ended = await runner.TickAsync();
        Assert.Equal(0, ended.CreatedSessions);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == sessionId);
            Assert.Equal(AutonomySessionStatus.Completed, session.Status);
            Assert.Equal(AutonomyStopReason.EndTimeReached, session.StopReason);
            Assert.NotNull(session.EndedAt);
        }

        var evidence = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = Path.Combine(repo.Path, ".autonomy-evidence") }));
        var reports = new AutonomyReportService(
            Database.CreateFactory(),
            evidence,
            clock,
            NullLogger<AutonomyReportService>.Instance);

        Assert.Equal(1, await reports.GenerateDueWindowEndReportsAsync());
        Assert.Equal(1, await CountReportsAsync(sessionId));
        Assert.Equal(0, await reports.GenerateDueWindowEndReportsAsync());

        var generated = await reports.GetAsync(sessionId);
        Assert.True(generated.Succeeded, generated.Message);
        Assert.NotNull(generated.Report);
        Assert.Equal(1, generated.Report!.Version);
        Assert.Equal("window_end", generated.Report.Trigger);
        Assert.Equal(AutonomyReportSchema.Version, generated.Report.Report.Schema);
        Assert.Equal(sessionId, generated.Report.Report.SessionId);

        var completed = Assert.Single(generated.Report.Report.CompletedTasks);
        Assert.Equal(goalId.ToString(), completed.TaskId);
        Assert.Equal(runId.ToString(), completed.RunId);
        Assert.Equal("done", completed.Status);
        Assert.Equal("approve", completed.Review.Verdict);
        Assert.Equal(commit, completed.Commit);
        Assert.Equal(branch, completed.Branch);
        Assert.Equal("0", completed.VerifyExitCode);

        var test = Assert.Single(generated.Report.Report.Tests);
        Assert.Equal(graph.Project.VerifyCommand, test.Command);
        Assert.Equal("0", test.ExitCode);
        Assert.Equal("passed", test.Status);

        // The scripted pipeline writes no screenshots, so the report says so explicitly instead of
        // inventing evidence or a low-risk approve recommendation.
        Assert.Equal(AutonomyReportSchema.EvidenceMissing, generated.Report.Report.Evidence.Status);
        Assert.Equal(AutonomyReportSchema.RiskMedium, generated.Report.Report.Risk);
        Assert.Equal(AutonomyReportSchema.DecisionReview, generated.Report.Report.RecommendedDecision);

        var regenerated = await reports.RegenerateAsync(sessionId);
        Assert.True(regenerated.Succeeded, regenerated.Message);
        Assert.Equal(2, regenerated.Report!.Version);
        Assert.Equal("on_demand", regenerated.Report.Trigger);
        Assert.Equal(generated.Report.ContentHash, regenerated.Report.ContentHash);

        var reread = await reports.GetAsync(sessionId);
        Assert.True(reread.Succeeded);
        Assert.Equal(2, reread.Report!.Version);
        Assert.Equal(2, await CountReportsAsync(sessionId));
    }

    [Fact]
    public async Task Occurrence_StartsOnlyInsideTheWindow_OnlyInHumanMode_AndANewRunnerCreatesNoDuplicate()
    {
        using var repo = new ToyRepoFixture();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var graph = await SeedAsync(repo, now);

        var inside = await AddSessionAsync(
            graph.Project.Id,
            scheduledFor: now.AddMinutes(-5),
            endsAt: now.AddMinutes(30),
            status: AutonomySessionStatus.Planned);
        var future = await AddSessionAsync(
            graph.Project.Id,
            scheduledFor: now.AddMinutes(20),
            endsAt: now.AddMinutes(60),
            status: AutonomySessionStatus.Planned);
        var expired = await AddSessionAsync(
            graph.Project.Id,
            scheduledFor: now.AddHours(-2),
            endsAt: now.AddHours(-1),
            status: AutonomySessionStatus.Planned);

        var runner = CreateRunner(clock);
        await runner.TickAsync();

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(AutonomySessionStatus.WaitingForDecision,
                (await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == inside.Id)).Status);
            Assert.Equal(AutonomySessionStatus.Planned,
                (await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == future.Id)).Status);
            var stopped = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == expired.Id);
            Assert.Equal(AutonomySessionStatus.Skipped, stopped.Status);
            Assert.Equal(AutonomyStopReason.EndTimeReached, stopped.StopReason);

            Assert.Equal(1, await db.AutonomyProposals.AsNoTracking().CountAsync());
            Assert.Equal(1, await db.TaskItems.AsNoTracking().CountAsync());

            // The project mode is a gate, never changed by the scheduler.
            var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id);
            Assert.Equal(ReviewMode.Human, project.ReviewMode);
        }

        // A restarted runner replays the same window but creates no duplicate session or proposal.
        var restarted = CreateRunner(clock, "autonomy-e2e-restart");
        Assert.Equal(0, (await restarted.TickAsync()).CreatedSessions);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(1, await db.AutonomyProposals.AsNoTracking().CountAsync());
            Assert.Equal(1, await db.TaskItems.AsNoTracking().CountAsync());
            Assert.Equal(1, await db.AutonomySessions.AsNoTracking().CountAsync(session =>
                session.Status == AutonomySessionStatus.WaitingForDecision));
        }

        // The future occurrence starts only when the clock reaches it, exactly once.
        clock.Advance(TimeSpan.FromMinutes(20));
        await runner.TickAsync();

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(AutonomySessionStatus.WaitingForDecision,
                (await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == future.Id)).Status);
            Assert.Equal(2, await db.AutonomyProposals.AsNoTracking().CountAsync());
        }

        var restartedAgain = CreateRunner(clock, "autonomy-e2e-restart-again");
        Assert.Equal(0, (await restartedAgain.TickAsync()).CreatedSessions);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(2, await db.AutonomyProposals.AsNoTracking().CountAsync());
        }

        await SetReviewModeAsync(graph.Project.Id, ReviewMode.Autonomous);
        var blocked = await AddSessionAsync(
            graph.Project.Id,
            scheduledFor: now.AddMinutes(-1),
            endsAt: now.AddMinutes(30),
            status: AutonomySessionStatus.Planned);
        clock.Advance(TimeSpan.FromMinutes(1));
        await runner.TickAsync();

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == blocked.Id);
            Assert.Equal(AutonomySessionStatus.Skipped, session.Status);
            Assert.Equal(AutonomyStopReason.ReviewModeAutonomous, session.StopReason);
            Assert.Equal(
                ReviewMode.Autonomous,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
            Assert.Equal(2, await db.AutonomyProposals.AsNoTracking().CountAsync());
        }
    }

    private SupervisorLoop CreateLoop(
        FakeOpenCodeServer server,
        SeededAutonomy graph,
        ManualTimeProvider clock,
        out AutonomySessionReviewService reviewService)
    {
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 1,
            LeaseSeconds = 120,
            RunTimeoutSeconds = 60,
            VerifyTimeoutSeconds = 60,
            MaxLoopHours = 1,
            RetryBackoffSeconds = 0,
            MaxConsecutiveFailures = 10,
            RequireNonEmptyDiff = true,
            AutoCompleteReview = false,
            ReviewTimeoutSeconds = 60,
            ReviewerRoleName = graph.Reviewer.Name
        });

        var events = new RunEventStore(factory, clock);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var evidence = new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance);
        var api = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var executor = new RunExecutor(
            factory,
            queue,
            worktrees,
            api,
            new ProcessCommandRunner(),
            events,
            evidence,
            new WorkerPathMapper(factory),
            options,
            clock,
            NullLogger<RunExecutor>.Instance);
        var lifecycle = new RunLifecycle(
            factory,
            queue,
            events,
            options,
            clock,
            NullLogger<RunLifecycle>.Instance);
        var gate = new ReviewGate(
            factory,
            api,
            worktrees,
            events,
            evidence,
            new WorkerPathMapper(factory),
            options,
            clock,
            NullLogger<ReviewGate>.Instance);
        var coordinator = new ReviewDecisionCoordinator(
            factory,
            worktrees,
            new ProcessCommandRunner(),
            events,
            options,
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            NullLogger<ReviewDecisionCoordinator>.Instance);
        reviewService = new AutonomySessionReviewService(
            factory,
            coordinator,
            evidence,
            events,
            clock,
            NullLogger<AutonomySessionReviewService>.Instance);

        var state = new SupervisorState(clock);
        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, clock),
            queue,
            new QueueWorkSource(queue, options),
            executor,
            lifecycle,
            gate,
            state,
            options,
            clock,
            NullLogger<SupervisorLoop>.Instance);
    }

    private AutonomySessionRunner CreateRunner(ManualTimeProvider clock, string workerId = WorkerId)
    {
        var factory = Database.CreateFactory();
        return new AutonomySessionRunner(
            factory,
            new ProjectLoopStore(factory, clock),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions
            {
                WorkerId = workerId,
                MaxConsecutiveFailures = 3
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

    private async Task<SeededAutonomy> SeedAsync(ToyRepoFixture repo, DateTimeOffset now)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "autonomy-e2e-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            ReviewerRoleName = "Reviewer-e2e-" + suffix,
            ReviewMode = ReviewMode.Human,
            CreatedAt = now
        };
        var orchestrator = new Role
        {
            Name = "Orchestrator",
            AgentName = "orchestrator",
            Model = "fake/fake-model",
            SystemPrompt = "Plan one small task.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build one task.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };
        var reviewer = new Role
        {
            Name = project.ReviewerRoleName,
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review the diff. Read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };
        var orchestratorAgent = new AgentInstance
        {
            Project = project,
            Role = orchestrator,
            DisplayName = "Aria",
            Initials = "AR",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var programmerAgent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 1
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, orchestrator, programmer, reviewer, orchestratorAgent, programmerAgent);
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = project.Id,
                Status = LoopStatus.Running,
                StartedAt = now.AddHours(-1),
                UpdatedAt = now,
                UpdatedBy = ProjectLoopActors.Human
            });
            await db.SaveChangesAsync();
        }

        return new SeededAutonomy(project, orchestrator, programmer, reviewer, orchestratorAgent, programmerAgent);
    }

    private async Task AddOneOffScheduleAsync(Guid projectId, DateTimeOffset start)
    {
        await using var db = Database.CreateDbContext();
        db.AutonomySchedules.Add(new AutonomySchedule
        {
            ProjectId = projectId,
            Name = "autonomy-e2e-one-off-" + Guid.NewGuid().ToString("N"),
            Objective = "Propose one small, independently verifiable improvement.",
            Recurrence = AutonomyRecurrence.OneOff,
            TimeZoneId = "UTC",
            StartAt = start,
            DurationMinutes = 60,
            MaxProposals = 1,
            BudgetCapUsd = 25m,
            Enabled = true,
            CreatedAt = start
        });
        await db.SaveChangesAsync();
    }

    private async Task<AutonomySession> AddSessionAsync(
        Guid projectId,
        DateTimeOffset scheduledFor,
        DateTimeOffset endsAt,
        AutonomySessionStatus status)
    {
        var session = new AutonomySession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            ScheduleId = null,
            OccurrenceKey = "manual:" + Guid.NewGuid().ToString("N"),
            ScheduledFor = scheduledFor,
            Status = status,
            Objective = "Propose one small improvement.",
            EndsAt = endsAt,
            MaxProposals = 1,
            BudgetCapUsd = 25m,
            CreatedAt = scheduledFor
        };

        await using var db = Database.CreateDbContext();
        db.AutonomySessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    private async Task SetReviewModeAsync(Guid projectId, ReviewMode mode)
    {
        await using var db = Database.CreateDbContext();
        await db.Projects
            .Where(project => project.Id == projectId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(project => project.ReviewMode, mode));
    }

    private async Task<int> CountReportsAsync(Guid sessionId)
    {
        await using var db = Database.CreateDbContext();
        return await db.AutonomyReports.AsNoTracking().CountAsync(row => row.SessionId == sessionId);
    }

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private sealed record SeededAutonomy(
        Project Project,
        Role Orchestrator,
        Role Programmer,
        Role Reviewer,
        AgentInstance OrchestratorAgent,
        AgentInstance ProgrammerAgent);
}
