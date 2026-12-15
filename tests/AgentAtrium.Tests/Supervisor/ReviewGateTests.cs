using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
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
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using AgentAtrium.Worker.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkerPathMapper = AgentAtrium.Supervisor.WorkerPathMapper;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The M3 review gate: a successful run stays in Review, a read-only reviewer session records a
/// structured verdict, and no reviewer approval can auto-complete the task. These tests use the
/// real queue, executor, lifecycle, reviewer gate, git worktree service and a scripted OpenCode
/// server against PostgreSQL.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class ReviewGateTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "review-gate-worker";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(120);

    private const string ApproveJson = """
        {
          "verdict": "approve",
          "summary": "The acceptance criteria are met and verify passed.",
          "findings": [
            { "file": "verified.marker", "line": 1, "severity": "nit", "message": "The marker is a fixture artifact." }
          ],
          "feedback": "The work is ready for the human merge decision."
        }
        """;

    private const string RejectJson = """
        {
          "verdict": "reject",
          "summary": "The change is missing a regression test.",
          "findings": [
            { "file": "verified.marker", "line": 1, "severity": "major", "message": "Add the regression test." }
          ],
          "feedback": "Add a test and re-run verify."
        }
        """;

    [Fact]
    public async Task ExecuteOnce_Success_LeavesTheTaskInReviewAndPersistsTheReviewerVerdict()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-m3-approve");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out var state, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.True(outcome.RunOutcome!.Succeeded);
        Assert.Equal(RunLifecycleAction.ReviewPending, outcome.LifecycleResult!.Action);
        Assert.NotNull(outcome.Review);
        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);
        Assert.NotNull(outcome.Review.ApprovalId);
        Assert.Equal(ReviewVerdict.Approve, outcome.Review.Verdict!.Verdict);

        await using var db = Database.CreateDbContext();

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.CompletedAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.NotNull(run.CommitSha);
        Assert.False(string.IsNullOrWhiteSpace(run.DiffStat));
        Assert.True(Directory.Exists(run.WorktreePath), "The review worktree must be retained.");

        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Approved, approval.Status);
        Assert.NotNull(approval.DecidedAt);

        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson);
        Assert.NotNull(payload);
        Assert.Equal(ReviewVerdict.Approve, payload.Verdict);
        Assert.Equal(run.CommitSha, payload.CommitSha);
        Assert.Equal(run.BranchName, payload.BranchName);
        Assert.Equal(run.WorktreePath, payload.WorktreePath);
        Assert.Equal(run.VerifyExitCode, payload.Verify!.ExitCode);
        Assert.True(payload.Reviewer.ReadOnly);
        Assert.Equal("reviewer", payload.Reviewer.AgentName);
        Assert.Single(payload.Findings);

        var events = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains(RunLifecycle.ReviewPendingEventType, events);
        Assert.Contains(ReviewGate.CompletedEventType, events);
        Assert.DoesNotContain(RunLifecycle.TransitionedEventType, events);
        Assert.DoesNotContain("review.merged", events);

        // Two sessions: the builder and the reviewer. The reviewer ran in the run worktree and
        // selected the read-only role from the project's Reviewer role definition.
        Assert.Equal(2, server.Sessions.Count);
        var reviewerSession = Assert.Single(server.Sessions, session =>
            session.Title.StartsWith("Review:", StringComparison.Ordinal));
        Assert.Equal(run.WorktreePath, reviewerSession.RequestedDirectory);
        Assert.Equal("reviewer", reviewerSession.Agent);
        Assert.Contains("You are the Reviewer", reviewerSession.Prompt);
        Assert.Contains("read-only", reviewerSession.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(run.CommitSha, reviewerSession.Prompt);
        Assert.Contains("verified", reviewerSession.Prompt, StringComparison.OrdinalIgnoreCase);

        // A second pass is idempotent: no new approval, no new session, no task change.
        var gate = CreateReviewGate(server, seeded);
        var storedRun = RunOutcome.FromRun(run);
        var claim = new TaskClaim(task, task.Attempts, WorkerId, DateTimeOffset.UtcNow.AddMinutes(1));
        var second = await gate.ReviewAsync(storedRun, claim, timeout.Token);

        Assert.Equal(ReviewGateOutcome.Approved, second.Outcome);
        Assert.Equal(approval.Id, second.ApprovalId);
        Assert.Equal(2, server.Sessions.Count);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row => row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind));

        var waiting = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.NoWork, waiting.Kind);
        Assert.Contains("review", waiting.NoWorkDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Null(state.Snapshot().ActiveTaskId);

        var loopRow = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == seeded.Project.Id);
        Assert.Equal(LoopStatus.Running, loopRow.Status);
    }

    [Fact]
    public async Task ExecuteOnce_ReviewerApproves_ThenHumanApproves_MergesAndPrunes()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-m3-end-to-end");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var worktreePath = run.WorktreePath!;

        var decision = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        var result = await decision.DecideAsync(
            run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        Assert.True(result.Review.Decision!.Merged);
        Assert.True(result.Review.Decision.WorktreePruned);
        Assert.True(result.Review.Decision.BranchDeleted);

        Assert.True(File.Exists(Path.Combine(repo.Path, "verified.marker")));
        Assert.False(Directory.Exists(worktreePath));
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{run.BranchName}").Succeeded);

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
    }

    [Fact]
    public async Task HumanApprove_ADesignTaskIsRefusedAndTheBranchIsNeverMerged()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.Kind = TaskKind.DesignStudy;
            await db.SaveChangesAsync();
        }

        var reviews = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        var decision = await reviews.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(decision.Succeeded);
        Assert.Equal(ReviewDecisionError.InvalidState, decision.Error);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await verify.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        // The design branch is retained for the handoff; its change never reaches the default
        // branch through a review decision.
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Run.BranchName}").Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task ExecuteOnce_UsesTheProjectReviewerRoleInsteadOfTheSupervisorDefault()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-default");
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seeded.Project.Id);
            project.ReviewerRoleName = "Reviewer-project";
            db.Roles.Add(new Role
            {
                Name = "Reviewer-project",
                AgentName = "reviewer-project",
                Model = "fake/fake-model",
                SystemPrompt = "Review read only.",
                PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
            });
            await db.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);
        var reviewerSession = Assert.Single(server.Sessions, session =>
            session.Title.StartsWith("Review:", StringComparison.Ordinal));
        Assert.Equal("reviewer-project", reviewerSession.Agent);
    }

    [Fact]
    public async Task ExecuteOnce_WithPolicy_ReviewerReject_AutoRetriesTheTask()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? RejectJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-policy-reject");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(ReviewGateOutcome.Rejected, outcome.Review!.Outcome);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.True(Directory.Exists(run.WorktreePath), "The automatic retry keeps the worktree.");

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Equal(ReviewVerdict.Reject, payload.ReviewerVerdict);
        Assert.Null(payload.Feedback);
        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.auto_retry");
    }

    [Fact]
    public async Task ExecuteOnce_WithPolicy_ReviewerConfigurationError_BlocksForAHumanWithoutRerunningTheBuilder()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-policy-missing");
        await using (var deleteDb = Database.CreateDbContext())
        {
            var reviewerRole = await deleteDb.Roles.SingleAsync(row => row.Id == seeded.ReviewerRole.Id);
            deleteDb.Roles.Remove(reviewerRole);
            await deleteDb.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(ReviewGateOutcome.Error, outcome.Review!.Outcome);
        Assert.Equal(ReviewErrorCodes.ReviewerRoleMissing, outcome.Review.ErrorCode);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);

        // A configuration failure blocks for a human instead of returning the completed run to the
        // builder. No normal agent attempt is spent and no decision is invented.
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
        Assert.Contains(ReviewErrorCodes.ReviewerRoleMissing, task.StopDetail, StringComparison.Ordinal);
        Assert.Equal(1, task.AgentAttempts);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(
            1,
            await db.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == run.Id && row.Kind == ReviewSchema.DecisionKind));

        var eventTypes = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains("review.configuration_failed", eventTypes);
        Assert.DoesNotContain("review.auto_retry", eventTypes);
    }

    [Fact]
    public async Task ExecuteReviewOnce_CorruptReviewApproval_BlocksForAHumanAndDoesNotRetryForever()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-corrupt-payload");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var built = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(ReviewGateOutcome.Approved, built.Review!.Outcome);

        Guid runId;
        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
            runId = run.Id;
            var approval = await db.Approvals.SingleAsync(row =>
                row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);

            // jsonb requires valid JSON; a JSON string is valid but cannot become a review payload.
            approval.PayloadJson = "\"unreadable-review-payload\"";
            await db.SaveChangesAsync();
        }

        var first = await loop.ExecuteReviewOnceAsync(seeded.Project.Id, timeout.Token);

        Assert.Equal(LoopOutcomeKind.NoWork, first.Kind);
        Assert.NotNull(first.Review);
        Assert.Equal(ReviewGateOutcome.Error, first.Review!.Outcome);
        Assert.Equal(ReviewErrorCodes.MalformedApprovalPayload, first.Review.ErrorCode);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
            Assert.Contains(
                ReviewErrorCodes.MalformedApprovalPayload,
                task.StopDetail,
                StringComparison.Ordinal);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.Attempts);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == runId && row.Kind == ReviewSchema.DecisionKind));
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == runId && row.Kind == ReviewSchema.ReviewKind));

            var events = await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == runId)
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(ReviewDecisionCoordinator.TransitionedEventType, events);
            Assert.Contains("review.payload_unreadable", events);
        }

        // The blocked row has left Review and no second reviewer session was started for it.
        Assert.Equal(2, server.Sessions.Count);

        // The next tick no longer sees a due review: no endless Conflict and no repeated block.
        var second = await loop.ExecuteReviewOnceAsync(seeded.Project.Id, timeout.Token);
        Assert.Equal(LoopOutcomeKind.NoWork, second.Kind);
        Assert.Null(second.Review);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
            Assert.Equal(2, server.Sessions.Count);
        }
    }

    [Fact]
    public async Task ExecuteOnce_WithAutonomousMode_ReviewerApproves_AutoMergesAndPrunes()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(
            repo,
            reviewerRoleName: "Reviewer-policy-autonomous",
            reviewMode: ReviewMode.Autonomous);
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.True(File.Exists(Path.Combine(repo.Path, "verified.marker")));
        Assert.False(Directory.Exists(run.WorktreePath));
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{run.BranchName}").Succeeded);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.True(payload.Merged);
        Assert.True(payload.WorktreePruned);
        Assert.True(payload.BranchDeleted);
        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.merged");
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheReviewVerdictIsMissing_RecoversItWithoutANewBuilderRun()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-m3-recovery");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var first = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(ReviewGateOutcome.Approved, first.Review!.Outcome);

        await using (var db = Database.CreateDbContext())
        {
            var approval = await db.Approvals.SingleAsync(row =>
                row.RunId == first.RunOutcome!.RunId && row.Kind == ReviewSchema.ReviewKind);
            db.Approvals.Remove(approval);
            await db.SaveChangesAsync();
        }

        var recovered = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.NoWork, recovered.Kind);
        Assert.Contains("review gate advanced", recovered.NoWorkDetail, StringComparison.OrdinalIgnoreCase);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind));
            Assert.Equal(
                WorkItemStatus.Review,
                (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).Status);
            Assert.Equal(1, await db.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
        }

        Assert.Equal(3, server.Sessions.Count);
        Assert.Equal(2, server.Sessions.Count(session =>
            session.Title.StartsWith("Review:", StringComparison.Ordinal)));
        Assert.Equal(1, server.Sessions.Count(session =>
            !session.Title.StartsWith("Review:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReviewGate_RejectVerdict_IsPersistedAsRejectedEvidence()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = _ => """
            {
              "verdict": "reject",
              "summary": "The change is missing a regression test.",
              "findings": [
                { "file": "reviewed-change.txt", "line": 1, "severity": "major", "message": "Add the regression test." }
              ],
              "feedback": "Add a test and re-run verify."
            }
            """;

        var gate = CreateStandaloneGate(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            scenario,
            reviewTimeoutSeconds: 30);
        var result = await gate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Rejected, result.Outcome);
        Assert.Equal(ReviewVerdict.Reject, result.Verdict!.Verdict);
        Assert.NotNull(result.ApprovalId);

        await using var db = Database.CreateDbContext();
        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Rejected, approval.Status);
        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson)!;
        Assert.Equal(ReviewVerdict.Reject, payload.Verdict);
        Assert.Single(payload.Findings);
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
    }

    [Fact]
    public async Task ReviewGate_Timeout_InterruptsTheReviewerAndRecordsATypedError()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var api = new ReviewerWaitHangOpenCode(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance));
        var gate = CreateStandaloneGate(api, scenario, reviewTimeoutSeconds: 1);

        var result = await gate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Error, result.Outcome);
        Assert.Equal("ReviewTimeout", result.ErrorCode);

        await using var db = Database.CreateDbContext();
        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);
        Assert.Equal(
            "ReviewTimeout",
            ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson)!.ErrorCode);
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Contains(server.Requests, request =>
            request.Method == "POST" &&
            request.Path.EndsWith("/interrupt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HumanDecision_WhileTheReviewerIsRunning_IsReviewPending()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var api = new ReviewerWaitBlockingOpenCode(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance));
        var gate = CreateStandaloneGate(api, scenario, reviewTimeoutSeconds: 60);

        using var confirmation = new CancellationTokenSource();
        var reviewTask = gate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id,
            confirmation.Token);

        await api.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var reviews = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        var decision = await reviews.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            AgentAtrium.Web.Services.ReviewService.HumanActor);

        Assert.False(decision.Succeeded);
        Assert.Equal(ReviewDecisionError.ReviewPending, decision.Error);

        await confirmation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reviewTask);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id &&
                (row.Kind == ReviewSchema.ReviewKind || row.Kind == ReviewSchema.DecisionKind)));
    }

    [Fact]
    public async Task ReviewGate_CallerCancellation_InterruptsAndWritesNoApproval()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var api = new ReviewerWaitBlockingOpenCode(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance));
        var gate = CreateStandaloneGate(api, scenario, reviewTimeoutSeconds: 60);

        using var cancellation = new CancellationTokenSource();
        var task = gate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id,
            cancellation.Token);

        await api.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Contains(server.Requests, request =>
            request.Method == "POST" &&
            request.Path.EndsWith("/interrupt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteOnce_MalformedReviewerOutput_RecordsATypedErrorAndNoApproval()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? "I looked at it and it seems fine. Ship it."
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-m3-malformed");
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(RunLifecycleAction.ReviewPending, outcome.LifecycleResult!.Action);
        Assert.NotNull(outcome.Review);
        Assert.Equal(ReviewGateOutcome.Error, outcome.Review!.Outcome);
        Assert.Equal("MalformedVerdict", outcome.Review.ErrorCode);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Equal(RunStatus.Succeeded, run.Status);

        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);
        Assert.Null(approval.DecidedAt);

        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson);
        Assert.NotNull(payload);
        Assert.Equal(ReviewVerdict.Error, payload.Verdict);
        Assert.Equal("MalformedVerdict", payload.ErrorCode);
        Assert.Contains("JSON", payload.Error);
        Assert.False(string.IsNullOrWhiteSpace(payload.RawOutput));

        var completed = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == run.Id && row.Type == ReviewGate.CompletedEventType)
            .Select(row => row.PayloadJson)
            .SingleAsync();
        Assert.Contains("error", completed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("approved", completed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteOnce_ReviewerThatWritesTheWorktree_InvalidatesTheVerdict()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-m3-writes");
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktrees.ResolveHandleAsync(seeded.Project, seeded.Task);
        var api = new ReviewEditingOpenCode(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            handle.Path);

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _, openCode: api);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(ReviewGateOutcome.Error, outcome.Review!.Outcome);
        Assert.Equal("ReviewerModifiedWorktree", outcome.Review.ErrorCode);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);
        Assert.Equal(
            "ReviewerModifiedWorktree",
            ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson)!.ErrorCode);
        Assert.True(Directory.Exists(run.WorktreePath), "The worktree must stay for inspection.");
    }

    [Fact]
    public async Task ExecuteOnce_WithoutAReviewerRole_RecordsATypedErrorAndKeepsTheTaskInReview()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-that-does-not-exist");
        await using (var deleteDb = Database.CreateDbContext())
        {
            var reviewerRole = await deleteDb.Roles.SingleAsync(row => row.Id == seeded.ReviewerRole.Id);
            deleteDb.Roles.Remove(reviewerRole);
            await deleteDb.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(ReviewGateOutcome.Error, outcome.Review!.Outcome);
        Assert.Equal("ReviewerRoleMissing", outcome.Review.ErrorCode);

        await using var db = Database.CreateDbContext();
        Assert.Equal(WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).Status);
        Assert.Single(server.Sessions);

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);
    }

    [Fact]
    public async Task ExecuteOnce_ReviewerCost_CountsTowardTheProjectBudgetAndStopsTheNextTick()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-budget-" + Guid.NewGuid().ToString("N"));
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seeded.Project.Id);
            project.BudgetUsd = 0.02m;
            await db.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var first = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, first.Kind);
        Assert.Equal(ReviewGateOutcome.Approved, first.Review!.Outcome);

        Guid runId;
        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
            runId = run.Id;
            Assert.Equal(0.01m, run.CostUsd);
            Assert.Equal(0.01m, run.ReviewCostUsd);

            var ledger = Assert.Single(await db.RunReviewCosts
                .AsNoTracking()
                .Where(row => row.RunId == run.Id)
                .ToListAsync());
            Assert.Equal(0.01m, ledger.CostUsd);
            var reviewerSession = Assert.Single(server.Sessions, session =>
                session.Title.StartsWith("Review:", StringComparison.Ordinal));
            Assert.Equal(reviewerSession.Id, ledger.SessionId);

            // The approval payload still carries the per-session evidence.
            var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
            var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson);
            Assert.Equal(0.01m, payload!.CostUsd);
        }

        // The builder's 0.01 and the reviewer's 0.01 now reach the project gate. The next tick must
        // stop before claiming another task.
        var second = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.Stopped, second.Kind);
        Assert.Equal(LoopStopReason.BudgetExhausted, second.StopReason);
        Assert.Contains("project budget", second.StopDetail, StringComparison.Ordinal);
        Assert.Contains("$0.02", second.StopDetail, StringComparison.Ordinal);

        await using var verify = Database.CreateDbContext();
        var loopRow = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == seeded.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loopRow.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, loopRow.StopReason);
        Assert.Equal(
            1,
            await verify.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheBuilderExhaustsTheProjectBudget_DoesNotStartTheReviewer()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-no-budget-" + Guid.NewGuid().ToString("N"));
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seeded.Project.Id);
            project.BudgetUsd = 0.01m;
            await db.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(RunLifecycleAction.ReviewPending, outcome.LifecycleResult!.Action);
        Assert.Equal(ReviewGateOutcome.Skipped, outcome.Review!.Outcome);

        // Only the builder session exists; the reviewer was never created, so no review cost burns.
        var builderSession = Assert.Single(server.Sessions);
        Assert.DoesNotContain("Review:", builderSession.Title, StringComparison.Ordinal);

        await using var verify = Database.CreateDbContext();
        var run = await verify.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        Assert.Equal(0.01m, run.CostUsd);
        Assert.Equal(0m, run.ReviewCostUsd);
        Assert.Equal(0, await verify.RunReviewCosts.CountAsync(row => row.RunId == run.Id));
        Assert.Equal(
            0,
            await verify.Approvals.CountAsync(row => row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind));

        var loopRow = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == seeded.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loopRow.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, loopRow.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheBuilderExhaustsTheTaskBudget_DoesNotStartTheReviewerAndBlocksOnlyTheTask()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-task-budget-" + Guid.NewGuid().ToString("N"));
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seeded.Project.Id);
            project.BudgetUsd = 100m;
            var budgetedTask = await db.TaskItems.SingleAsync(row => row.Id == seeded.Task.Id);
            budgetedTask.BudgetUsd = 0.01m;
            await db.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, seeded, out _);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(ReviewGateOutcome.Skipped, outcome.Review!.Outcome);
        Assert.Single(server.Sessions);

        await using var verify = Database.CreateDbContext();
        var run = await verify.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        Assert.Equal(0.01m, run.CostUsd);
        Assert.Equal(0m, run.ReviewCostUsd);
        Assert.Equal(0, await verify.RunReviewCosts.CountAsync(row => row.RunId == run.Id));

        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, task.StopReason);
        Assert.Contains("task budget", task.StopDetail, StringComparison.Ordinal);

        // A task-only cap blocks that task; the project loop stays running for other work.
        var loopRow = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == seeded.Project.Id);
        Assert.Equal(LoopStatus.Running, loopRow.Status);
        Assert.Null(loopRow.StopReason);
    }

    [Fact]
    public async Task ReviewerCost_AccumulatesAcrossDistinctAttempts_AndARepeatedPassDoesNotDoubleCount()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var flaky = new ReviewerStatsFailsOnceOpenCode(healthy);
        var policy = CreatePolicyGate(flaky, scenario);

        var first = await policy.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);
        Assert.Equal(ReviewGateOutcome.Error, first.Outcome);
        Assert.Equal(ReviewErrorCodes.OpenCodeFailed, first.ErrorCode);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == scenario.Run.Id);
            Assert.Equal(0.01m, run.ReviewCostUsd);
            Assert.Single(await db.RunReviewCosts.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .ToListAsync());
        }

        // The infrastructure retry gets a new reviewer session, so its cost accumulates.
        var second = await policy.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);
        Assert.Equal(ReviewGateOutcome.Approved, second.Outcome);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == scenario.Run.Id);
            Assert.Equal(0.02m, run.ReviewCostUsd);

            var ledger = await db.RunReviewCosts.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .ToListAsync();
            Assert.Equal(2, ledger.Count);
            Assert.Equal(0.02m, ledger.Sum(row => row.CostUsd));
            Assert.Equal(2, ledger.Select(row => row.SessionId).Distinct().Count());
            Assert.Equal(2, server.Sessions.Count);
        }

        // A repeated pass returns the existing approval without a third session or another cost write.
        var third = await policy.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);
        Assert.Equal(ReviewGateOutcome.Approved, third.Outcome);
        Assert.Equal(2, server.Sessions.Count);

        await using var verify = Database.CreateDbContext();
        var stored = await verify.Runs.AsNoTracking().SingleAsync(row => row.Id == scenario.Run.Id);
        Assert.Equal(0.02m, stored.ReviewCostUsd);
        Assert.Equal(
            2,
            await verify.RunReviewCosts.CountAsync(row => row.RunId == scenario.Run.Id));
    }

    [Fact]
    public async Task ReviewerCreateSessionTimeout_KeepsCompletedWorkInReviewAndRetries()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var flaky = new ReviewerCreateFailsOnceOpenCode(healthy);
        var policy = CreatePolicyGate(flaky, scenario);

        var first = await policy.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Error, first.Outcome);
        Assert.Equal(ReviewErrorCodes.InfrastructureFailed, first.ErrorCode);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.InfrastructureAttempts);

            // The completed run stays Reviewable; it is never returned to the builder queue and no
            // human decision is invented.
            Assert.Equal(RunStatus.Succeeded,
                (await db.Runs.AsNoTracking().SingleAsync(row => row.Id == scenario.Run.Id)).Status);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        // The next pass retries the reviewer session instead of reporting the existing error.
        var second = await policy.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Approved, second.Outcome);
        Assert.NotEqual(first.ApprovalId, second.ApprovalId);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.InfrastructureAttempts);

            var approvals = await db.Approvals.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .ToListAsync();
            Assert.Equal(2, approvals.Count);
            Assert.Equal(ReviewVerdict.Approve,
                ReviewJson.Deserialize<ReviewApprovalPayload>(approvals[^1].PayloadJson)!.Verdict);
        }
    }

    [Fact]
    public async Task ReviewerWaitTimeout_KeepsCompletedWorkInReviewAndRecoversOnTheNextPass()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var policy = CreatePolicyGate(
            new ReviewerWaitHangOpenCode(healthy),
            scenario,
            reviewTimeoutSeconds: 1);

        var timedOut = await policy.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Error, timedOut.Outcome);
        Assert.Equal(ReviewErrorCodes.Timeout, timedOut.ErrorCode);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.InfrastructureAttempts);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        var recovered = await CreatePolicyGate(healthy, scenario).ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Approved, recovered.Outcome);
    }

    [Fact]
    public async Task RepeatedReviewerInfrastructureFailure_BlocksWithAClearReason()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var policy = CreatePolicyGate(
            new ReviewerWaitHangOpenCode(healthy),
            scenario,
            maxInfrastructureFailures: 1,
            reviewTimeoutSeconds: 1);

        var result = await policy.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Error, result.Outcome);
        Assert.Equal(ReviewErrorCodes.Timeout, result.ErrorCode);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.InfrastructureFailed, task.StopReason);
        Assert.Contains("1 of 1", task.StopDetail, StringComparison.Ordinal);
        Assert.Contains("ReviewTimeout", task.StopDetail, StringComparison.Ordinal);

        // The completed run is kept as evidence; only the task is blocked.
        Assert.Equal(RunStatus.Succeeded,
            (await db.Runs.AsNoTracking().SingleAsync(row => row.Id == scenario.Run.Id)).Status);
    }

    [Fact]
    public async Task ActiveRunAndReviewerSession_BothGetSessionsWhenTheOnlyRunLaneIsBusy()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        // A real worker with one roster agent: one run lane and the reserved reviewer lane.
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var commands = new WorkerCommandService(Database.CreateFactory(), TimeProvider.System, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("review-starvation-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token!,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.SingleAsync(row => row.Id == scenario.Run.Id);
            run.WorkerId = created.Worker!.Id;
            await db.SaveChangesAsync();
        }

        var config = new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = created.Token!,
            RepoRoot = repo.Path,
            OpenCodeUrl = server.BaseAddress.ToString(),
            HeartbeatSeconds = 5,
            OpenCodeConcurrency = 1
        };
        var runGate = new RunSessionGate();
        using var dispatcher = new WorkerCommandDispatcher(config);
        var runtimeOptions = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1,
            OpenCodeReviewConcurrency = 1
        };

        await using var runtime = new WorkerRuntime(
            _ => new DatabaseWorkerApiClient(registry, commands, created.Token!, created.Worker.Id),
            _ => new RunGatedExecutor(dispatcher, runGate),
            runtimeOptions);
        await runtime.StartAsync(config, runtimeOptions);

        Assert.Equal(1, runtime.OpenCodeLaneWidth);
        Assert.Equal(1, runtime.OpenCodeReviewLaneWidth);

        var router = new WorkerOpenCodeRouter(
            Database.CreateFactory(),
            commands,
            new TestHttpClientFactory(server.BaseAddress),
            NullLogger<OpenCodeRunApi>.Instance,
            Options.Create(new SupervisorOptions { OpenCodeCommandTimeoutSeconds = 30 }));

        // One active run creates its session, then holds the only run-lane consumer with its wait
        // for the whole reviewer pass.
        var activeRun = await router.CreateSessionAsync(
            scenario.Run.WorktreePath,
            "Active builder run",
            OpenCodeSessionKind.Run).WaitAsync(TimeSpan.FromSeconds(10));
        var activeWait = router.WaitAsync(
            activeRun.Id,
            DateTimeOffset.UtcNow.AddMinutes(5));
        await runGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(activeWait.IsCompleted);

        var gate = CreatePolicyGate(router, scenario, reviewTimeoutSeconds: 10);
        var startedAt = DateTimeOffset.UtcNow;
        var result = await gate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id).WaitAsync(TimeSpan.FromSeconds(40));
        var elapsed = DateTimeOffset.UtcNow - startedAt;

        // Active run and reviewer both have sessions: the reviewer created one, prompted, waited
        // and finished well inside the timeout while the run lane was still held by the active
        // run's wait.
        Assert.Equal(ReviewGateOutcome.Approved, result.Outcome);
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"The review took {elapsed}.");
        Assert.False(activeWait.IsCompleted);
        Assert.Contains(
            server.Sessions,
            session => session.Title == "Active builder run");
        Assert.Contains(
            server.Sessions,
            session => session.Title.StartsWith("Review: ", StringComparison.Ordinal));

        await using (var db = Database.CreateDbContext())
        {
            var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
            Assert.Equal(ApprovalStatus.Approved, approval.Status);
        }

        runGate.Release();
        await activeWait.WaitAsync(TimeSpan.FromSeconds(10));
        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ReviewGate_ConcurrentPasses_CreateOneDurableAttemptSessionAndApproval()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var blocking = new BlockingReviewerCreateOpenCode(healthy);

        var firstGate = CreateStandaloneGate(blocking, scenario, reviewTimeoutSeconds: 30);
        var secondGate = CreateStandaloneGate(healthy, scenario, reviewTimeoutSeconds: 30);

        var first = firstGate.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);
        await blocking.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The first pass holds the durable claim while it creates its session. A second pass over
        // the same database must conflict instead of creating another reviewer session.
        var second = await secondGate.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ReviewGateOutcome.Conflict, second.Outcome);
        Assert.Equal(ReviewErrorCodes.InProgress, second.ErrorCode);
        Assert.Null(second.ApprovalId);

        blocking.Release();
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(ReviewGateOutcome.Approved, firstResult.Outcome);

        await using var db = Database.CreateDbContext();
        var attempt = await db.ReviewAttempts.AsNoTracking()
            .SingleAsync(row => row.RunId == scenario.Run.Id);
        Assert.Equal(ReviewAttemptStatus.Completed, attempt.Status);
        Assert.Equal(1, attempt.Attempt);
        Assert.False(string.IsNullOrWhiteSpace(attempt.OpenCodeSessionId));
        Assert.NotNull(attempt.CompletedAt);

        Assert.Single(server.Sessions);
        Assert.Equal(
            attempt.OpenCodeSessionId,
            Assert.Single(server.Sessions).Id);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
    }

    [Fact]
    public async Task ReviewGate_CrashAfterPrompt_ResumesTheDurableSessionWithoutDuplicatingIt()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var healthy = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var crashing = new CrashAfterPromptOpenCode(healthy);

        var crashedGate = CreateStandaloneGate(crashing, scenario, reviewTimeoutSeconds: 30);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            crashedGate.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id));

        string sessionId;
        Guid attemptId;
        await using (var db = Database.CreateDbContext())
        {
            // The worker died after the prompt was sent: the session id is durable, no verdict
            // exists, and the attempt still holds the run's reviewer lane.
            var attempt = await db.ReviewAttempts.AsNoTracking()
                .SingleAsync(row => row.RunId == scenario.Run.Id);
            Assert.Equal(ReviewAttemptStatus.Prompted, attempt.Status);
            Assert.False(string.IsNullOrWhiteSpace(attempt.OpenCodeSessionId));
            Assert.Equal(0, await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
            sessionId = attempt.OpenCodeSessionId!;
            attemptId = attempt.Id;
        }

        Assert.Single(server.Sessions);

        // A restart finds the expired claim and must resume the recorded session, not start a
        // second reviewer.
        await using (var db = Database.CreateDbContext())
        {
            var attempt = await db.ReviewAttempts.SingleAsync(row => row.Id == attemptId);
            attempt.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var resumedGate = CreateStandaloneGate(healthy, scenario, reviewTimeoutSeconds: 30);
        var resumed = await resumedGate.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(ReviewGateOutcome.Approved, resumed.Outcome);

        await using (var db = Database.CreateDbContext())
        {
            var attempt = await db.ReviewAttempts.AsNoTracking().SingleAsync(row => row.Id == attemptId);
            Assert.Equal(ReviewAttemptStatus.Completed, attempt.Status);
            Assert.Equal(sessionId, attempt.OpenCodeSessionId);

            var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
            Assert.Equal(ApprovalStatus.Approved, approval.Status);
            Assert.Equal(sessionId, ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson)!
                .Reviewer.SessionId);
        }

        // One reviewer session and one verdict, even though the first process died mid-review.
        Assert.Single(server.Sessions);
        Assert.Equal(
            1,
            server.Requests.Count(request =>
                request.Method == "POST" &&
                request.Path == "/api/session"));
    }

    [Fact]
    public async Task ReviewGate_StalePendingAttempt_IsReclaimedInPlace()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        var attemptId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var seedDb = Database.CreateDbContext())
        {
            seedDb.ReviewAttempts.Add(new ReviewAttempt
            {
                Id = attemptId,
                RunId = scenario.Run.Id,
                TaskId = scenario.Task.Id,
                WorkerId = scenario.Run.WorkerId,
                Status = ReviewAttemptStatus.Pending,
                Attempt = 1,
                LeaseOwner = "dead-process",
                LeaseExpiresAt = now.AddMinutes(-1),
                CreatedAt = now.AddMinutes(-2),
                UpdatedAt = now.AddMinutes(-2)
            });
            await seedDb.SaveChangesAsync();
        }

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";
        var gate = CreateStandaloneGate(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            scenario,
            reviewTimeoutSeconds: 30);

        var result = await gate.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Approved, result.Outcome);

        await using var db = Database.CreateDbContext();
        var reclaimed = await db.ReviewAttempts.AsNoTracking()
            .SingleAsync(row => row.RunId == scenario.Run.Id);
        Assert.Equal(attemptId, reclaimed.Id);
        Assert.Equal(1, reclaimed.Attempt);
        Assert.Equal(ReviewAttemptStatus.Completed, reclaimed.Status);
        Assert.False(string.IsNullOrWhiteSpace(reclaimed.OpenCodeSessionId));
        Assert.Single(server.Sessions);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
    }

    [Fact]
    public async Task ReviewGate_UnresumableOrphan_IsInterruptedAndChargedToTheInfrastructureBudget()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await DeleteReviewApprovalAsync(scenario.Run.Id);

        var attemptId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var db = Database.CreateDbContext())
        {
            db.ReviewAttempts.Add(new ReviewAttempt
            {
                Id = attemptId,
                RunId = scenario.Run.Id,
                TaskId = scenario.Task.Id,
                WorkerId = scenario.Run.WorkerId,
                OpenCodeSessionId = "ses_orphaned_missing",
                Directory = scenario.Run.WorktreePath,
                Status = ReviewAttemptStatus.Prompted,
                Attempt = 1,
                LeaseOwner = "dead-process",
                LeaseExpiresAt = now.AddMinutes(-1),
                CreatedAt = now.AddMinutes(-2),
                UpdatedAt = now.AddMinutes(-2)
            });
            await db.SaveChangesAsync();
        }

        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var policy = CreatePolicyGate(
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            scenario);

        var result = await policy.ReviewAsync(
            RunOutcome.FromRun(scenario.Run),
            scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Error, result.Outcome);
        Assert.Equal(ReviewErrorCodes.OpenCodeFailed, result.ErrorCode);

        await using (var db = Database.CreateDbContext())
        {
            var attempt = await db.ReviewAttempts.AsNoTracking().SingleAsync(row => row.Id == attemptId);
            Assert.Equal(ReviewAttemptStatus.Failed, attempt.Status);

            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.InfrastructureAttempts);

            var approval = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
            Assert.Equal(ApprovalStatus.Pending, approval.Status);
            var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson)!;
            Assert.Equal(ReviewVerdict.Error, payload.Verdict);
            Assert.Equal(ReviewErrorCodes.OpenCodeFailed, payload.ErrorCode);
        }

        // No second reviewer session was created; the orphan was interrupted where possible.
        Assert.Empty(server.Sessions);
        Assert.Contains(server.Requests, request =>
            request.Method == "POST" &&
            request.Path == "/api/session/ses_orphaned_missing/interrupt");
    }

    [Fact]
    public async Task DefaultOptions_UseTheReviewGateInsteadOfAutoComplete()
    {
        var options = new SupervisorOptions();
        Assert.False(options.AutoCompleteReview);
        Assert.Equal(900, options.ReviewTimeoutSeconds);
        Assert.Equal("Reviewer", options.ReviewerRoleName);
    }

    private IReviewGate CreatePolicyGate(
        IOpenCodeRunApi api,
        ReviewScenario scenario,
        int maxInfrastructureFailures = 5,
        int reviewTimeoutSeconds = 60)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var options = Options.Create(new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            MaxInfrastructureFailures = maxInfrastructureFailures,
            ReviewTimeoutSeconds = reviewTimeoutSeconds,
            ReviewerRoleName = scenario.Reviewer.Name
        });

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var events = new RunEventStore(factory, time);
        var gate = new ReviewGate(
            factory,
            api,
            worktrees,
            events,
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            options,
            time,
            NullLogger<ReviewGate>.Instance);
        var coordinator = new ReviewDecisionCoordinator(
            factory,
            worktrees,
            new ProcessCommandRunner(),
            events,
            options,
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time,
            NullLogger<ReviewDecisionCoordinator>.Instance);

        return new ReviewPolicyGate(gate, coordinator, NullLogger<ReviewPolicyGate>.Instance);
    }

    /// <summary>Fails the first reviewer session creation with the worker command timeout message.</summary>
    private sealed class ReviewerCreateFailsOnceOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private int _failures;

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _failures) == 1
                ? throw new OpenCodeUnavailableException(
                    "The worker did not finish 'opencode.createSession' in 120 seconds.")
                : inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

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

    /// <summary>Marks the first reviewer session outcome as failed, then behaves normally.</summary>
    private sealed class ReviewerStatsFailsOnceOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private int _statsCalls;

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
            inner.WaitAsync(sessionId, deadline, cancellationToken);

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public async Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            var stats = await inner.GetStatsAsync(sessionId, cancellationToken);
            return Interlocked.Increment(ref _statsCalls) == 1
                ? new OpenCodeStats(
                    stats.Total,
                    stats.SessionCount,
                    new OpenCodeSessionUsage(stats.Session.SessionId, stats.Session.Usage, "failed"))
                : stats;
        }

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    private ReviewGate CreateStandaloneGate(
        IOpenCodeRunApi api,
        ReviewScenario scenario,
        int reviewTimeoutSeconds)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var options = Options.Create(new SupervisorOptions
        {
            ReviewTimeoutSeconds = reviewTimeoutSeconds,
            ReviewerRoleName = "Reviewer"
        });

        return new ReviewGate(
            factory,
            api,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            options,
            time,
            NullLogger<ReviewGate>.Instance);
    }

    private async Task DeleteReviewApprovalAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        var approvals = await db.Approvals
            .Where(row => row.RunId == runId && row.Kind == ReviewSchema.ReviewKind)
            .ToListAsync();
        db.Approvals.RemoveRange(approvals);
        await db.SaveChangesAsync();
    }

    /// <summary>Holds the first reviewer session creation open so a second gate can race it.</summary>
    private sealed class BlockingReviewerCreateOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CreateStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default)
        {
            if (sessionKind == OpenCodeSessionKind.Review)
            {
                CreateStarted.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);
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

    /// <summary>
    /// Simulates a process that dies after prompting the reviewer but before collecting the
    /// verdict. The prompt reached the fake server; the first wait throws a non-OpenCode exception
    /// so the gate's normal error handling does not close the attempt.
    /// </summary>
    private sealed class CrashAfterPromptOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private readonly HashSet<string> _reviewerSessions = new(StringComparer.Ordinal);
        private int _crashed;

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
            if (text.Contains("You are the Reviewer", StringComparison.Ordinal))
            {
                _reviewerSessions.Add(sessionId);
            }
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            if (_reviewerSessions.Contains(sessionId) &&
                Interlocked.Exchange(ref _crashed, 1) == 0)
            {
                throw new InvalidOperationException(
                    "Simulated process crash after the reviewer prompt.");
            }

            return inner.WaitAsync(sessionId, deadline, cancellationToken);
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

    private sealed class ReviewerWaitHangOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private readonly HashSet<string> _reviewerSessions = new(StringComparer.Ordinal);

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
            if (text.Contains("You are the Reviewer", StringComparison.Ordinal))
            {
                _reviewerSessions.Add(sessionId);
            }
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            _reviewerSessions.Contains(sessionId)
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                : inner.WaitAsync(sessionId, deadline, cancellationToken);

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

    private sealed class ReviewerWaitBlockingOpenCode(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        private readonly HashSet<string> _reviewerSessions = new(StringComparer.Ordinal);

        public TaskCompletionSource WaitStarted { get; } =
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
            await inner.PromptAsync(sessionId, text, cancellationToken);
            if (text.Contains("You are the Reviewer", StringComparison.Ordinal))
            {
                _reviewerSessions.Add(sessionId);
            }
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            if (!_reviewerSessions.Contains(sessionId))
            {
                return inner.WaitAsync(sessionId, deadline, cancellationToken);
            }

            WaitStarted.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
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

    private SupervisorLoop CreateLoop(
        FakeOpenCodeServer server,
        SeededReview seeded,
        out SupervisorState state,
        IOpenCodeRunApi? openCode = null,
        bool applyReviewPolicy = false,
        IReviewEvidenceStore? evidenceStore = null)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var queue = new DapperTaskQueue(factory, time);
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
            ReviewerRoleName = seeded.ReviewerRole.Name
        });

        var events = new RunEventStore(factory, time);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var evidence = evidenceStore ?? new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance);
        var api = openCode ?? new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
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
            time,
            NullLogger<RunExecutor>.Instance);
        var lifecycle = new RunLifecycle(
            factory,
            queue,
            events,
            options,
            time,
            NullLogger<RunLifecycle>.Instance);
        var gate = new ReviewGate(
            factory,
            api,
            worktrees,
            events,
            evidence,
            new WorkerPathMapper(factory),
            options,
            time,
            NullLogger<ReviewGate>.Instance);

        IReviewGate reviewGate = gate;
        if (applyReviewPolicy)
        {
            var coordinator = new ReviewDecisionCoordinator(
                factory,
                worktrees,
                new ProcessCommandRunner(),
                events,
                options,
                new SupervisorSignal(time),
                new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                time,
                NullLogger<ReviewDecisionCoordinator>.Instance);
            reviewGate = new ReviewPolicyGate(gate, coordinator, NullLogger<ReviewPolicyGate>.Instance);
        }

        state = new SupervisorState(time);

        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue,
            new QueueWorkSource(queue, options),
            executor,
            lifecycle,
            reviewGate,
            state,
            options,
            time,
            NullLogger<SupervisorLoop>.Instance);
    }

    private ReviewGate CreateReviewGate(FakeOpenCodeServer server, SeededReview seeded)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            ReviewTimeoutSeconds = 60,
            ReviewerRoleName = seeded.ReviewerRole.Name
        });

        return new ReviewGate(
            factory,
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            options,
            time,
            NullLogger<ReviewGate>.Instance);
    }

    private async Task<SeededReview> SeedAsync(
        ToyRepoFixture repo,
        string reviewerRoleName,
        int maxAttempts = 3,
        ReviewMode reviewMode = ReviewMode.Human)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        var project = new Project
        {
            Name = "review-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            ReviewMode = reviewMode,
            CreatedAt = now
        };

        var programmer = new Role
        {
            Name = "programmer-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build one task.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };

        var reviewer = new Role
        {
            Name = reviewerRoleName,
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review the diff. Read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Review Builder",
            Initials = "RB",
            Color = "#67e8f9",
            DeskIndex = 0
        };

        var task = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Build the reviewed change",
            Description = "Write verified.marker so the toy verify command passes.",
            AcceptanceCriteria = "The verify command exits zero and the change is committed.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            MaxAttempts = maxAttempts,
            CreatedAt = now,
            AvailableAt = now.AddMinutes(-1)
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, programmer, reviewer, agent, task);
            await db.SaveChangesAsync();
        }

        return new SeededReview(project, programmer, reviewer, agent, task);
    }

    private async Task StartLoopAsync(Guid projectId)
    {
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.StartAsync(projectId, "review-gate-test", TimeProvider.System.GetUtcNow());
        Assert.True(result.Succeeded, $"the loop did not start: {result.Outcome}");
    }

    [Fact]
    public async Task WorkerEvidenceFailure_DoesNotFailTheReviewAndRecordsAVisibleNotice()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake builder completed the task.";

        var seeded = await SeedAsync(repo, reviewerRoleName: "Reviewer-evidence-" + Guid.NewGuid().ToString("N"));
        var workerId = Guid.NewGuid();
        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(new WorkerNode
            {
                Id = workerId,
                Name = "evidence-worker-" + Guid.NewGuid().ToString("N"),
                TokenHash = WorkerTokens.Hash(WorkerTokens.Create()),
                LastSeenAt = DateTimeOffset.UtcNow,
                PathMappingsJson = "[]"
            });
            var agent = await db.Agents.SingleAsync(row => row.Id == seeded.Agent.Id);
            agent.WorkerId = workerId;
            await db.SaveChangesAsync();
        }

        await StartLoopAsync(seeded.Project.Id);
        var store = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = Path.Combine(repo.Path, "server-evidence") }),
            new FailingWorkerEvidenceFiles());
        var loop = CreateLoop(server, seeded, out _, applyReviewPolicy: true, evidenceStore: store);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await loop.ExecuteOnceAsync(timeout.Token);

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.NotNull(outcome.Review);
        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);

        await using var verify = Database.CreateDbContext();
        var approval = await verify.Approvals
            .AsNoTracking()
            .SingleAsync(row => row.RunId == outcome.RunOutcome!.RunId && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Approved, approval.Status);
        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(approval.PayloadJson);
        Assert.NotNull(payload);
        Assert.NotNull(payload!.EvidenceNotice);
        Assert.Contains("worker", payload.EvidenceNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("visual evidence", payload.EvidenceNotice, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private sealed record SeededReview(
        Project Project,
        Role Programmer,
        Role ReviewerRole,
        AgentInstance Agent,
        TaskItem Task);

    private sealed class FailingWorkerEvidenceFiles : IWorkerEvidenceFiles
    {
        public Task PrepareAsync(
            Guid workerId,
            string evidencePath,
            CancellationToken cancellationToken = default) =>
            throw new WorkerCommandFailedException("The worker 'erik-pc' stopped responding.");

        public Task<AgentAtrium.Core.Workers.WorkerEvidenceSnapshot?> CaptureAsync(
            Guid workerId,
            string evidencePath,
            CancellationToken cancellationToken = default) =>
            throw new WorkerCommandFailedException("The worker 'erik-pc' stopped responding.");
    }

    /// <summary>
    /// Drives the real worker runtime from the persisted worker command queue, so the review-gate
    /// test exercises the router, leases and lanes instead of an in-memory fake.
    /// </summary>
    private sealed class DatabaseWorkerApiClient(
        WorkerRegistryService registry,
        WorkerCommandService commands,
        string token,
        Guid workerId) : IWorkerApiClient
    {
        public async Task<WorkerHeartbeatResponse> HeartbeatAsync(
            WorkerHeartbeatRequest request,
            CancellationToken cancellationToken = default)
        {
            var response = await registry.HeartbeatAsync(token, request, cancellationToken)
                ?? throw new InvalidOperationException("The test worker token was rejected.");
            await commands.ExtendLeasesAsync(
                workerId,
                request.WorkerInstanceId,
                request.ActiveCommandIds,
                cancellationToken);
            return response;
        }

        public async Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default) =>
            await registry.GetAsync(workerId, cancellationToken)
                ?? throw new InvalidOperationException("The test worker disappeared.");

        public Task<WorkerCommandView?> NextCommandAsync(
            IReadOnlyList<WorkerCommandLane>? availableLanes = null,
            CancellationToken cancellationToken = default) =>
            commands.NextAsync(
                workerId,
                availableLanes?.Select(lane => lane.ToString()).ToArray(),
                cancellationToken);

        public async Task<WorkerCommandCompletionResult> CompleteCommandAsync(
            Guid commandId,
            WorkerCommandResultRequest result,
            CancellationToken cancellationToken = default) =>
            await commands.CompleteAsync(workerId, commandId, result, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The test worker command disappeared before its result was posted.");

        public void Dispose()
        {
        }
    }

    /// <summary>Holds the active run's wait until the reviewer test releases it.</summary>
    private sealed class RunSessionGate
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public Task WaitAsync(CancellationToken cancellationToken = default) =>
            _release.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Holds the first builder wait (a run command) and forwards every other command, including all
    /// reviewer commands.
    /// </summary>
    private sealed class RunGatedExecutor(
        IWorkerCommandExecutor inner,
        RunSessionGate gate) : IWorkerCommandExecutor, IDisposable
    {
        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (kind == WorkerCommandKinds.OpenCodeWait &&
                !WorkerCommandLanes.IsReviewerPayload(payloadJson))
            {
                gate.Started.TrySetResult();
                await gate.WaitAsync(cancellationToken);
            }

            return await inner.ExecuteAsync(kind, payloadJson, cancellationToken);
        }

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }

    private sealed class TestHttpClientFactory(Uri baseAddress) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { BaseAddress = baseAddress };
    }

    /// <summary>
    /// Decorator that writes a file into the reviewer's worktree when the reviewer prompt is sent.
    /// The real gate must notice the dirty checkout and reject the verdict.
    /// </summary>
    private sealed class ReviewEditingOpenCode(IOpenCodeRunApi inner, string worktreePath) : IOpenCodeRunApi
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

        public async Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            await inner.PromptAsync(sessionId, text, cancellationToken);

            if (text.Contains("You are the Reviewer", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(worktreePath);
                await File.WriteAllTextAsync(
                    Path.Combine(worktreePath, "reviewer-wrote-this.txt"),
                    "a reviewer must not edit\n",
                    cancellationToken);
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
}
