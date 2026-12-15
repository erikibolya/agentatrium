using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Tests.Worker;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using WorkerConfig = AgentAtrium.Worker.Core.WorkerConfig;
using WorkerGitExecutor = AgentAtrium.Worker.Core.WorkerGitExecutor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The human review decision against real git and PostgreSQL: approve merges then prunes; reject
/// returns the task to the queue with feedback and keeps the worktree; merge conflicts and prune
/// failures are typed and visible; a second decision is idempotent or a conflict, never a double
/// merge or double transition.
/// </summary>
[Collection(DatabaseCollectionB.Name)]
public sealed class ReviewDecisionServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Approve_MovesTaskToDone_AndPublishesOrchestratorAutoGuidelines()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);

        await using (var db = Database.CreateDbContext())
        {
            var programmer = await db.Roles.SingleAsync(role => role.Id == scenario.Programmer.Id);
            programmer.Name = "Programmer";
            var reviewer = await db.Roles.SingleAsync(role => role.Id == scenario.Reviewer.Id);
            reviewer.Name = "Reviewer";
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var autoCurator = new KnowledgeAutoCurator(
            Database.CreateFactory(),
            TimeProvider.System,
            Options.Create(new KnowledgeAutoCurationOptions
            {
                Enabled = true,
                MaxBodyBytes = 4 * 1024,
                MaxBullets = 12,
                MaxBulletLength = 320,
                MaxFindings = 6,
                MaxDocumentsPerPass = 4
            }),
            Options.Create(new KnowledgeOptions
            {
                ReviewIntervalDays = 30,
                MaxBodyBytes = 64 * 1024,
                CitationExcerptChars = 280
            }),
            NullLogger<KnowledgeAutoCurator>.Instance);
        var service = ReviewScenarioFactory.CreateService(
            Database,
            clock,
            knowledgeAutoCurator: autoCurator);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);

        await using (var db = Database.CreateDbContext())
        {
            var active = await db.KnowledgeDocuments
                .Where(document => document.ProjectId == scenario.Project.Id &&
                                   document.Status == KnowledgeStatus.Active)
                .ToListAsync();
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ProjectGuidelines &&
                document.Body.Contains("A reviewed task completed", StringComparison.Ordinal));
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ProgrammerGuidelines &&
                document.Body.Contains("Meet the acceptance criteria", StringComparison.Ordinal));
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ReviewerGuidelines &&
                document.Body.Contains("Keep review evidence", StringComparison.Ordinal));
            Assert.All(active, document => Assert.Equal(KnowledgeActors.Orchestrator, document.CreatedBy));
        }
    }

    [Fact]
    public async Task Approve_RunsTheSupersededTaskReconciliationAfterTheSuccessfulMerge()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        var recorder = new RecordingTaskSupersessionReconciler();
        var service = ReviewScenarioFactory.CreateService(
            Database,
            clock,
            supersededTasks: recorder);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal(scenario.Project.Id, call.ProjectId);
        Assert.Equal(scenario.Run.Id, call.MergedRunId);
        Assert.Equal(ToyRepoFixture.BaseBranch, call.DefaultBranch);
        Assert.False(string.IsNullOrWhiteSpace(call.MergeCommitSha));
    }

    [Fact]
    public async Task Approve_MergesIntoTheDefaultBranchTransitionsToDoneAndPrunes()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Review);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        Assert.NotNull(result.Review.Decision);
        Assert.Equal(ReviewDecisionKind.Approve, result.Review.Decision!.Decision);
        Assert.True(result.Review.Decision.Merged);
        Assert.True(result.Review.Decision.WorktreePruned);
        Assert.True(result.Review.Decision.BranchDeleted);
        Assert.Null(result.Review.Decision.PruneError);
        Assert.Equal(ToyRepoFixture.BaseBranch, result.Review.Decision.DefaultBranch);

        await using var db = Database.CreateDbContext();

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.NotNull(task.CompletedAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Approved, decision.Status);
        Assert.NotNull(decision.DecidedAt);

        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson);
        Assert.NotNull(payload);
        Assert.Equal(ReviewDecisionKind.Approve, payload.Decision);
        Assert.Equal("human", payload.Actor);
        Assert.True(payload.Merged);
        Assert.False(string.IsNullOrWhiteSpace(payload.MergeCommitSha));
        Assert.Equal(scenario.CommitSha, payload.CommitSha);
        Assert.Equal(scenario.Handle.Branch, payload.BranchName);
        Assert.True(payload.WorktreePruned);
        Assert.True(payload.BranchDeleted);

        // Real git: the change is on the default branch in a merge commit, the worktree is gone
        // and the branch is gone.
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.False(Directory.Exists(scenario.Handle.Path), "The worktree must be pruned after the merge.");
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "The merged branch must be deleted.");

        var parents = repo.RunGit("rev-list", "--parents", "-n", "1", "HEAD").StandardOutput.Trim();
        Assert.Equal(3, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains(ReviewDecisionCoordinator.TransitionedEventType, events);
        Assert.Contains("review.merged", events);
        Assert.Contains("review.pruned", events);
        Assert.DoesNotContain("review.prune_failed", events);

        // Idempotent second approve: no second merge, no second transition, no second approval.
        var headAfter = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var second = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(headAfter, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        // A different decision after the first is a conflict, not a second transition.
        var conflicting = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "too late");

        Assert.False(conflicting.Succeeded);
        Assert.Equal(ReviewDecisionError.Conflict, conflicting.Error);
        Assert.Equal(
            WorkItemStatus.Done,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
    }

    [Fact]
    public async Task Reject_ReturnsToReadyWithFeedbackKeepsTheWorktreeAndTheNextPromptCarriesIt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 30,
            ReviewerRoleName = "Reviewer"
        };
        var service = ReviewScenarioFactory.CreateService(Database, clock, options: options);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "Add the missing regression test.");

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Review);
        Assert.Equal(WorkItemStatus.Ready, result.Review!.TaskStatus);
        Assert.Equal(ReviewDecisionKind.Reject, result.Review.Decision!.Decision);
        Assert.False(result.Review.Decision.Merged);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(clock.GetUtcNow().AddSeconds(30), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);

        Assert.True(Directory.Exists(scenario.Handle.Path), "A rejected worktree must be kept.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "A rejected branch must be kept.");

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal("Add the missing regression test.", payload.Feedback);
        Assert.Equal(ReviewVerdict.Approve, payload.ReviewerVerdict);
        Assert.Equal("Ship it.", payload.ReviewerFeedback);
        Assert.Single(payload.ReviewerFindings);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => new { row.Type, row.PayloadJson })
            .ToListAsync();
        Assert.Contains(events, row => row.Type == ReviewDecisionCoordinator.TransitionedEventType);
        Assert.Contains(events, row => row.Type == "review.rejected");
        Assert.Contains(
            events,
            row => row.Type == ReviewDecisionCoordinator.TransitionedEventType &&
                   row.PayloadJson.Contains("Add the missing regression test.", StringComparison.Ordinal));

        // A second reject is idempotent: one decision, no second transition.
        var second = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "ignored");
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        // The next attempt claims the Ready task and its persisted prompt carries the rejection
        // evidence. This uses the real queue, worktree reuse, executor and fake OpenCode.
        clock.Advance(TimeSpan.FromSeconds(31));
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "retry-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(2, claim!.Attempt);

        var executor = new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, clock),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "retry-worker",
                LeaseSeconds = 120,
                RunTimeoutSeconds = 60,
                VerifyTimeoutSeconds = 60,
                RetryBackoffSeconds = 30,
                RequireNonEmptyDiff = true
            }),
            clock,
            NullLogger<RunExecutor>.Instance);

        var retry = await executor.ExecuteAsync(claim);
        Assert.True(retry.Succeeded, $"{retry.Status} {retry.FailureReason} {retry.Feedback}");
        Assert.NotNull(retry.RunId);
        var retryRun = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == retry.RunId!.Value);
        Assert.Equal(2, retryRun.Attempt);
        Assert.Contains("Human feedback: Add the missing regression test.", retryRun.PromptText);
        Assert.Contains("Reviewer verdict: Approve", retryRun.PromptText);
        Assert.Contains("Reviewer feedback: Ship it.", retryRun.PromptText);
    }

    [Fact]
    public async Task Reject_AtTheAttemptBudget_BlocksTheTaskAndKeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 3,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "The attempt budget is exhausted.");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Blocked, result.Review!.TaskStatus);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, task.StopReason);
        Assert.Contains("The attempt budget is exhausted.", task.StopDetail);
        Assert.True(Directory.Exists(scenario.Handle.Path));

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
    }

    [Fact]
    public async Task RequestChanges_RequeuesWithFeedbackAndRecordsTheDecisionKind()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.RequestChanges,
            ReviewService.HumanActor,
            "Add the missing regression test.");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Ready, result.Review!.TaskStatus);
        Assert.Equal(ReviewDecisionKind.RequestChanges, result.Review.Decision!.Decision);
        Assert.Equal(ReviewService.HumanActor, result.Review.Decision.Actor);
        Assert.Equal("Add the missing regression test.", result.Review.Decision.Feedback);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Contains("Add the missing regression test.", task.StopDetail);
        Assert.True(Directory.Exists(scenario.Handle.Path));

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.RequestChanges, payload.Decision);
        Assert.Equal("Add the missing regression test.", payload.Feedback);

        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.changes_requested");
    }

    [Fact]
    public async Task RequestChanges_WithoutFeedback_IsValidationAndChangesNothing()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.RequestChanges,
            ReviewService.HumanActor,
            feedback: null);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.Validation, result.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task AutonomousApprove_WithAMergeConflict_IntegratesAndLandsInTheDefaultBranch()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "the main branch version\n");
        var mainCommit = repo.Commit("test: conflicting main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(1, task.Attempts);
        Assert.Null(task.StopReason);

        var decision = await verify.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Approved, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Null(payload.AccountId);
        Assert.True(payload.Merged);
        Assert.True(payload.IntegrationRecovered);
        Assert.Equal(1, payload.IntegrationAttempts);
        Assert.False(string.IsNullOrWhiteSpace(payload.IntegrationCommitSha));
        Assert.Null(payload.ErrorCode);

        // The reviewed work won the content conflict and the default branch now contains both the
        // reviewed change and the conflicting main change.
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.Equal(
            "the run branch version\n",
            await File.ReadAllTextAsync(Path.Combine(repo.Path, ReviewScenarioFactory.ConflictFile)));
        Assert.False(Directory.Exists(scenario.Handle.Path), "A recovered merge must prune the worktree.");
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "A recovered merge must delete the branch.");

        var events = await verify.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains("review.merge_failed", events);
        Assert.Contains("review.integration_attempt", events);
        Assert.Contains("review.integration_succeeded", events);
        Assert.Contains("review.merged", events);
    }

    [Fact]
    public async Task AutonomousApprove_WithAnUnresolvableConflict_BlocksOnlyAfterTheIntegrationBudget()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");

        // A modify/delete conflict: the reviewed commit deletes README.md while the default branch
        // changes it. Git's strategy options cannot resolve it, so the automatic recovery must
        // exhaust its budget and block without touching the agent attempt counter.
        repo.WriteFile("README.md", "# the main branch version\n");
        var mainCommit = repo.Commit("test: change readme on the main branch");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 2,
            // This test pins the block-only path; the auto-repair policy is covered separately.
            AutoRepairSameFailureLimit = 0,
            MaxIntegrationRemediations = 0
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, result.Failure);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.Contains("2 automatic integration attempt(s)", task.StopDetail);
        Assert.Contains("could not merge", task.StopDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, task.Attempts);

        Assert.True(Directory.Exists(scenario.Handle.Path), "An unresolved conflict must keep the worktree.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "An unresolved conflict must keep the branch.");

        var decision = await verify.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.False(payload.Merged);
        Assert.Equal("AutoMergeFailed", payload.ErrorCode);
        Assert.Equal(2, payload.IntegrationAttempts);
        Assert.False(payload.IntegrationRecovered);

        var events = await verify.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Equal(2, events.Count(type => type == "review.integration_attempt"));
        Assert.Contains("review.integration_exhausted", events);
        Assert.Contains("review.auto_merge_failed", events);
    }

    [Fact]
    public async Task AutonomousApprove_WhenIntegrationVerifyFails_BlocksAfterTheBudgetAndRestoresTheRunBranch()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "the main branch version\n");
        var mainCommit = repo.Commit("test: conflicting main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;

            // A verify command that always fails proves the integration is gated on verify, not
            // just on git's conflict resolution.
            project.VerifyCommand = OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1";
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 2,
            // This test pins the block-only path; the auto-repair policy is covered separately.
            AutoRepairSameFailureLimit = 0,
            MaxIntegrationRemediations = 0
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, result.Failure);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.Contains("2 automatic integration attempt(s)", task.StopDetail);
        Assert.Equal(1, task.Attempts);

        // Every failed verify was reset, so the run branch is still exactly the reviewed commit.
        Assert.Equal(
            scenario.CommitSha,
            repo.RunGit("rev-parse", $"refs/heads/{scenario.Handle.Branch}").StandardOutput.Trim());
        Assert.True(Directory.Exists(scenario.Handle.Path));
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded);

        var events = await verify.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => new { row.Type, row.PayloadJson })
            .ToListAsync();
        Assert.Equal(2, events.Count(row => row.Type == "review.integration_attempt"));
        foreach (var attempt in events.Where(row => row.Type == "review.integration_attempt"))
        {
            using var payload = JsonDocument.Parse(attempt.PayloadJson);
            var verifyExitCode = payload.RootElement.EnumerateObject()
                .Single(property => string.Equals(
                    property.Name,
                    "verifyExitCode",
                    StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, verifyExitCode.Value.GetInt32());
        }
        Assert.Contains("review.integration_exhausted", events.Select(row => row.Type));
        Assert.Contains("review.auto_merge_failed", events.Select(row => row.Type));
    }

    [Fact]
    public async Task Approve_AfterACrashedIntegration_ReusesTheRecordedTipAndLandsTheReviewedWorkOnce()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        var integrationSha = await IntegrateConflictingDefaultBranchAsync(repo, scenario);

        // The integration succeeded and its verified attempt event was recorded, then the process
        // died before the merge retry. Only the attempt event names the integration tip.
        var clock = new ManualTimeProvider(ClockNow);
        await EmitIntegrationEventAsync(
            Database,
            clock,
            scenario,
            "review.integration_attempt",
            integrationSha,
            outcome: "Merged");

        var service = ReviewScenarioFactory.CreateService(Database, clock);
        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Review);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        Assert.True(result.Review.Decision!.Merged);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Null(task.StopReason);

        // The verified integration tip, not an arbitrary branch move, became the merge subject.
        Assert.Equal(
            integrationSha,
            repo.RunGit("rev-parse", "HEAD^2").StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.Equal(
            "the run branch version\n",
            await File.ReadAllTextAsync(Path.Combine(repo.Path, ReviewScenarioFactory.ConflictFile)));

        // Exactly one decision row records the approved merge.
        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.Approve, payload.Decision);
        Assert.True(payload.Merged);
        Assert.Equal(scenario.CommitSha, payload.CommitSha);
        Assert.Equal(1, await db.Approvals.CountAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        Assert.False(Directory.Exists(scenario.Handle.Path), "The approved worktree must be pruned.");
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "The approved branch must be deleted.");
    }

    [Fact]
    public async Task AutonomousApprove_AfterACrashedIntegration_RetriesTheRecordedTipOnce()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "the main branch version\n");
        var mainCommit = repo.Commit("test: conflicting main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());
        var defaultHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var events = new RunEventStore(Database.CreateFactory(), clock);

        // The first automatic pass recorded the conflict, then integrated and died before the merge
        // retry. The failure predates the verified integration, so the guard must count only
        // failures after it and let this retry merge the recorded tip once.
        await events.EmitAsync(
            scenario.Run.Id,
            "review.merge_failed",
            new
            {
                attemptKey = $"{scenario.Project.DefaultBranch}@{defaultHead}#{scenario.CommitSha}",
                reason = "MergeConflict"
            });

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var integration = await worktrees.IntegrateDefaultBranchAsync(
            scenario.Project,
            scenario.Handle,
            scenario.CommitSha,
            WorktreeIntegrationStrategy.Ours);
        Assert.True(integration.Succeeded, integration.Detail);
        Assert.NotNull(integration.CommitSha);

        await events.EmitAsync(
            scenario.Run.Id,
            "review.integration_attempt",
            new
            {
                reviewedCommitSha = scenario.CommitSha,
                integrationCommitSha = integration.CommitSha,
                outcome = "Merged",
                verifyExitCode = 0
            });

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(1, task.Attempts);

        Assert.Equal(
            integration.CommitSha,
            repo.RunGit("rev-parse", "HEAD^2").StandardOutput.Trim());
        Assert.True(
            await verify.Approvals.AnyAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task Approve_WhenTheRecordedIntegrationIsAlreadyMerged_RecoversAsAlreadyMergedOnce()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        var integrationSha = await IntegrateConflictingDefaultBranchAsync(repo, scenario);

        // The integration and its merge already landed, then the decision was lost. A later retry
        // must recognize the recorded integration as already merged instead of failing StaleCommit.
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var landed = await worktrees.MergeIntoDefaultBranchAsync(
            scenario.Project,
            scenario.Handle.Branch,
            integrationSha);
        Assert.Equal(WorktreeMergeKind.Merged, landed.Kind);
        var defaultHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.Equal(landed.CommitSha, defaultHead);

        var clock = new ManualTimeProvider(ClockNow);
        await EmitIntegrationEventAsync(
            Database,
            clock,
            scenario,
            "review.integration_succeeded",
            integrationSha);

        var service = ReviewScenarioFactory.CreateService(Database, clock);
        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Review);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        Assert.True(result.Review.Decision!.Merged);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.Equal(1, task.Attempts);

        // No second merge commit: the default branch stayed exactly where the first merge left it.
        Assert.Equal(defaultHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        var mergedEvent = await db.RunEvents.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Type == "review.merged");
        using var mergedPayload = JsonDocument.Parse(mergedEvent.PayloadJson);
        Assert.Equal(
            "AlreadyMerged",
            mergedPayload.RootElement.GetProperty("mergeKind").GetString());

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.True(payload.Merged);
        Assert.Equal(defaultHead, payload.MergeCommitSha);
        Assert.Equal(1, await db.Approvals.CountAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task Approve_WhenTheRunBranchMovedToAnUnrelatedCommit_IsStaleAndNeverMerges()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var defaultHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        // An unrelated commit moves the run branch after the review. A recorded integration exists,
        // but it names a different commit, so the stale-commit guard must still refuse the move.
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        await File.WriteAllTextAsync(
            Path.Combine(scenario.Handle.Path, "unreviewed.txt"),
            "not reviewed\n");
        var moved = await worktrees.CommitAllAsync(scenario.Handle, "chore: unrelated branch move");
        Assert.NotEqual(scenario.CommitSha, moved);

        var clock = new ManualTimeProvider(ClockNow);
        await EmitIntegrationEventAsync(
            Database,
            clock,
            scenario,
            "review.integration_succeeded",
            defaultHead);

        var service = ReviewScenarioFactory.CreateService(Database, clock);
        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.MergeFailed, result.Error);
        Assert.Contains("stale", result.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.StopReason);
        Assert.Equal(0, await db.Approvals.CountAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.Equal(defaultHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, "unreviewed.txt")));
        Assert.True(Directory.Exists(scenario.Handle.Path), "A refused merge keeps the worktree.");
    }

    private static async Task<string> IntegrateConflictingDefaultBranchAsync(
        ToyRepoFixture repo,
        ReviewScenario scenario)
    {
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "the main branch version\n");
        var mainCommit = repo.Commit("test: conflicting main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var integration = await worktrees.IntegrateDefaultBranchAsync(
            scenario.Project,
            scenario.Handle,
            scenario.CommitSha,
            WorktreeIntegrationStrategy.Ours);
        Assert.True(integration.Succeeded, integration.Detail);
        Assert.NotNull(integration.CommitSha);
        Assert.NotEqual(scenario.CommitSha, integration.CommitSha);
        return integration.CommitSha!;
    }

    private static Task EmitIntegrationEventAsync(
        DatabaseHarness database,
        TimeProvider time,
        ReviewScenario scenario,
        string eventType,
        string integrationCommitSha,
        string outcome = "Merged") =>
        new RunEventStore(database.CreateFactory(), time).EmitAsync(
            scenario.Run.Id,
            eventType,
            new
            {
                taskId = scenario.Task.Id,
                actor = ReviewActors.Supervisor,
                automatic = true,
                attempt = 1,
                strategy = WorktreeIntegrationStrategy.Ours.ToString(),
                outcome,
                verifyExitCode = 0,
                reviewedCommitSha = scenario.CommitSha,
                integrationCommitSha,
                defaultBranch = scenario.Project.DefaultBranch
            });

    [Theory]
    [InlineData("review.integration_succeeded", "Merged", true)]
    [InlineData("review.integration_attempt", "Merged", true)]
    [InlineData("review.integration_attempt", "AlreadyIntegrated", true)]
    [InlineData("review.integration_attempt", "UnresolvedConflicts", false)]
    [InlineData("review.integration_attempt", "Failed", false)]
    public void ReadVerifiedIntegrationTip_OnlyAcceptsAVerifiedLandedAttemptForTheReviewedCommit(
        string eventType,
        string outcome,
        bool accepted)
    {
        const string reviewed = "0123456789012345678901234567890123456789";
        const string integration = "abcdefabcdefabcdefabcdefabcdefabcdefabcd";
        var payload = JsonSerializer.Serialize(new
        {
            reviewedCommitSha = reviewed,
            integrationCommitSha = integration,
            outcome,
            verifyExitCode = 0
        });

        var tip = ReviewDecisionCoordinator.ReadVerifiedIntegrationTip(eventType, payload, reviewed);

        Assert.Equal(accepted, tip is not null);
        if (accepted)
        {
            Assert.Equal(integration, tip);
        }
    }

    [Fact]
    public void ReadVerifiedIntegrationTip_RejectsAnotherReviewedCommitAFailedVerifyAndMalformedPayloads()
    {
        const string reviewed = "0123456789012345678901234567890123456789";
        var otherCommit = JsonSerializer.Serialize(new
        {
            reviewedCommitSha = "ffffffffffffffffffffffffffffffffffffffff",
            integrationCommitSha = "abcdefabcdefabcdefabcdefabcdefabcdefabcd",
            outcome = "Merged",
            verifyExitCode = 0
        });
        var failedVerify = JsonSerializer.Serialize(new
        {
            reviewedCommitSha = reviewed,
            integrationCommitSha = "abcdefabcdefabcdefabcdefabcdefabcdefabcd",
            outcome = "Merged",
            verifyExitCode = 1
        });

        Assert.Null(ReviewDecisionCoordinator.ReadVerifiedIntegrationTip(
            "review.integration_succeeded",
            otherCommit,
            reviewed));
        Assert.Null(ReviewDecisionCoordinator.ReadVerifiedIntegrationTip(
            "review.integration_attempt",
            failedVerify,
            reviewed));
        Assert.Null(ReviewDecisionCoordinator.ReadVerifiedIntegrationTip(
            "review.integration_succeeded",
            "{not json",
            reviewed));
    }

    [Fact]
    public async Task Approve_WithAnUnresolvableConflict_IsTypedAndLeavesTheTaskInReviewAndTheCheckoutClean()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");

        repo.WriteFile("README.md", "# the main branch version\n");
        var mainCommit = repo.Commit("test: change readme on the main branch");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 2
        };
        var service = ReviewScenarioFactory.CreateService(Database, clock, options: options);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.MergeFailed, result.Error);
        Assert.Contains("conflict", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 time(s)", result.Message!);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        Assert.True(Directory.Exists(scenario.Handle.Path), "A failed merge must keep the worktree.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "A failed merge must keep the branch.");

        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            ToyRepoFixture.BaseBranch,
            repo.RunGit("rev-parse", "--abbrev-ref", "HEAD").StandardOutput.Trim());
        Assert.True(string.IsNullOrWhiteSpace(repo.RunGit("status", "--porcelain").StandardOutput));
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains("review.merge_failed", events);
        Assert.Equal(2, events.Count(type => type == "review.integration_attempt"));
        Assert.Contains("review.integration_exhausted", events);
    }

    [Fact]
    public async Task AutonomousApprove_WhenIntegrationFails_ReturnsToReadyWithRemediationEvidenceAndTheNextPrompt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");

        // A modify/delete conflict: the reviewed commit deletes README.md while the default branch
        // changes it. Git's strategy options cannot resolve it, so integration fails and the task
        // must come back to the programmer instead of blocking on the first failure.
        repo.WriteFile("README.md", "# the main branch version\n");
        var mainCommit = repo.Commit("test: change readme on the main branch");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            MaxIntegrationRemediations = 1
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using (var verify = Database.CreateDbContext())
        {
            var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Null(task.StopReason);
            Assert.Contains("bounded remediation attempt 1 of 1", task.StopDetail);

            var decision = await verify.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
            Assert.Equal(ApprovalStatus.Rejected, decision.Status);
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
            Assert.Equal(ReviewDecisionCoordinator.IntegrationRemediationCode, payload.ErrorCode);
            Assert.Equal(ReviewVerdict.Approve, payload.ReviewerVerdict);
            Assert.Contains("Rebase or merge the current default branch", payload.RemediationDetail);
            Assert.Contains("Integration evidence", payload.RemediationDetail);
            Assert.False(payload.Merged);
            Assert.Equal(1, payload.IntegrationAttempts);

            var events = await verify.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => new { row.Type, row.PayloadJson })
                .ToListAsync();
            Assert.Contains(events, row => row.Type == ReviewDecisionCoordinator.RemediationRequestedEventType);
            Assert.Contains(
                events,
                row => row.Type == ReviewDecisionCoordinator.TransitionedEventType &&
                       row.PayloadJson.Contains("review.integration_remediation", StringComparison.Ordinal));
        }

        Assert.True(Directory.Exists(scenario.Handle.Path), "A remediation must keep the worktree.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "A remediation must keep the branch.");

        // The next attempt is a real claim and run: its prompt must carry the reviewer findings and
        // the integration evidence, so the programmer can rebase and fix the merged tree.
        clock.Advance(TimeSpan.FromSeconds(1));
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "remediation-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);

        var executor = new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, clock),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "remediation-worker",
                LeaseSeconds = 120,
                RunTimeoutSeconds = 60,
                VerifyTimeoutSeconds = 60,
                RetryBackoffSeconds = 0,
                RequireNonEmptyDiff = true
            }),
            clock,
            NullLogger<RunExecutor>.Instance);

        var retry = await executor.ExecuteAsync(claim!);
        Assert.True(retry.Succeeded, $"{retry.Status} {retry.FailureReason} {retry.Feedback}");

        await using var retryDb = Database.CreateDbContext();
        var retryRun = await retryDb.Runs.AsNoTracking().SingleAsync(row => row.Id == retry.RunId!.Value);
        Assert.Contains("could not be integrated into the default branch", retryRun.PromptText);
        Assert.Contains("Rebase or merge the current default branch", retryRun.PromptText);
        Assert.Contains("Integration evidence", retryRun.PromptText);
        Assert.Contains("Reviewer findings:", retryRun.PromptText);
        Assert.DoesNotContain("Reviewer verdict: Approve", retryRun.PromptText);
    }

    [Fact]
    public async Task AutonomousApprove_WhenTheRemediationBudgetIsSpent_BlocksForAHuman()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");
        repo.WriteFile("README.md", "# the main branch version\n");
        var mainCommit = repo.Commit("test: change readme on the main branch");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            db.RunEvents.Add(new RunEvent
            {
                RunId = scenario.Run.Id,
                Type = ReviewDecisionCoordinator.RemediationRequestedEventType,
                PayloadJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            MaxRepeatedMergeFailures = 0,
            MaxIntegrationRemediations = 1
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(ReviewVerdict.Approve, "Ship it.", [], "Ship it."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, result.Failure);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.Contains("blocked for a human", task.StopDetail);

        var events = await verify.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .ToListAsync();
        Assert.Equal(
            1,
            events.Count(row => row.Type == ReviewDecisionCoordinator.RemediationRequestedEventType));
        Assert.True(Directory.Exists(scenario.Handle.Path), "A blocked remediation keeps the worktree.");
    }

    [Fact]
    public async Task Approve_WhenPruneFails_StillRecordsTheMergeAndLeavesTheFailureVisible()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        var real = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var dirtying = new DirtyingAfterMergeWorktreeService(real, scenario.Handle.Path);
        var service = ReviewScenarioFactory.CreateService(Database, clock, dirtying);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Done, result.Review!.TaskStatus);
        Assert.False(result.Review.Decision!.WorktreePruned);
        Assert.False(result.Review.Decision.BranchDeleted);
        Assert.Contains("DirtyWorktree", result.Review.Decision.PruneError);
        Assert.Contains("prune", result.Message!, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.True(payload.Merged);
        Assert.False(payload.WorktreePruned);
        Assert.Contains("DirtyWorktree", payload.PruneError);

        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.True(Directory.Exists(scenario.Handle.Path));
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains("review.prune_failed", events);
        Assert.DoesNotContain("review.pruned", events);

        // The retry of the same approve finishes the prune now that the checkout is clean again.
        File.Delete(Path.Combine(scenario.Handle.Path, DirtyingAfterMergeWorktreeService.BlockerFile));
        var retry = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.True(retry.Succeeded, retry.Message);
        Assert.True(retry.Review!.Decision!.WorktreePruned);
        Assert.True(retry.Review.Decision.BranchDeleted);
        Assert.False(Directory.Exists(scenario.Handle.Path));
        Assert.Contains("retry", retry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.pruned");
    }

    [Fact]
    public async Task Decide_WhenANewerRunExistsForTheTask_IsAConflictAndNeverMergesTheOldRun()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.Attempts = 2;
            task.AgentAttempts = 2;
            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = scenario.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 2,
                WorktreePath = scenario.Handle.Path,
                BranchName = scenario.Handle.Branch,
                CommitSha = scenario.CommitSha,
                StartedAt = ClockNow.AddMinutes(1),
                EndedAt = ClockNow.AddMinutes(2)
            });
            await db.SaveChangesAsync();
        }

        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.Conflict, result.Error);
        Assert.Contains("newer run", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            0,
            await verify.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task Decide_WhileTheReviewVerdictIsPending_IsReviewPendingAndChangesNothing()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using (var db = Database.CreateDbContext())
        {
            var approval = await db.Approvals.SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
            db.Approvals.Remove(approval);
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.ReviewPending, result.Error);
        Assert.Contains("review.completed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(scenario.Handle.Path));

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await verify.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task Reject_AfterReviewerApproveWithoutHumanFeedback_IsValidation()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "   ");

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.Validation, result.Error);
        Assert.Contains("explicit human feedback", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task ReviewerError_IsAutoRetriedWithTheTypedErrorInTheNextPrompt()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Error,
            reviewerFeedback: string.Empty,
            reviewerErrorCode: "MalformedVerdict",
            reviewerError: "The reviewer output was not a valid verdict.");
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer"
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Error,
            scenario.ReviewApproval.Id,
            null,
            "MalformedVerdict",
            "The reviewer output was not a valid verdict.",
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Equal("MalformedVerdict", payload.ReviewerErrorCode);
        Assert.Equal("The reviewer output was not a valid verdict.", payload.ReviewerError);

        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "retry-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);

        var executor = new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, clock),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "retry-worker",
                LeaseSeconds = 120,
                RunTimeoutSeconds = 60,
                VerifyTimeoutSeconds = 60,
                RetryBackoffSeconds = 0,
                RequireNonEmptyDiff = true
            }),
            clock,
            NullLogger<RunExecutor>.Instance);

        var retry = await executor.ExecuteAsync(claim!);
        Assert.True(retry.Succeeded, $"{retry.Status} {retry.FailureReason} {retry.Feedback}");
        var retryRun = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == retry.RunId!.Value);
        Assert.Contains("the reviewer failed", retryRun.PromptText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reviewer verdict: Error", retryRun.PromptText);
        Assert.Contains("Reviewer error: MalformedVerdict — The reviewer output was not a valid verdict.", retryRun.PromptText);
    }

    [Fact]
    public async Task UnreadableReviewApproval_BlocksTheTaskWithTheTypedCodeInsteadOfConflictForever()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerSummary: "The change meets the criteria.");

        await using (var db = Database.CreateDbContext())
        {
            // jsonb requires valid JSON; a JSON string is valid but cannot become a review payload.
            var approval = await db.Approvals.SingleAsync(row => row.Id == scenario.ReviewApproval.Id);
            approval.PayloadJson = "\"unreadable-review-payload\"";
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Error,
            scenario.ReviewApproval.Id,
            null,
            ReviewErrorCodes.MalformedApprovalPayload,
            "An existing review approval could not be parsed; no second reviewer session was started.",
            null);

        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(first.Succeeded, first.Message);
        Assert.True(first.Applied);
        Assert.NotEqual(ReviewDecisionFailure.Conflict, first.Failure);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
            Assert.Contains(ReviewErrorCodes.MalformedApprovalPayload, task.StopDetail, StringComparison.Ordinal);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Equal(1, task.Attempts);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

            var events = await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(ReviewDecisionCoordinator.TransitionedEventType, events);
            Assert.Contains("review.payload_unreadable", events);
        }

        // A second tick is an idempotent no-op, not another Conflict: the task has already left
        // Review and no decision or second transition is written.
        var second = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(second.Succeeded, second.Message);
        Assert.False(second.Applied);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                WorkItemStatus.Blocked,
                (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }
    }

    [Fact]
    public async Task MalformedReviewerVerdict_RemainsRetryableAfterTheUnreadablePayloadFix()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Error,
            reviewerFeedback: string.Empty,
            reviewerErrorCode: "MalformedVerdict",
            reviewerError: "The reviewer output was not a valid verdict.");
        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Error,
            scenario.ReviewApproval.Id,
            null,
            "MalformedVerdict",
            "The reviewer output was not a valid verdict.",
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal("MalformedVerdict", payload.ReviewerErrorCode);
    }

    [Fact]
    public async Task ReviewerConfigurationFailure_BlocksWithTheTypedReasonWithoutSpendingAnAgentAttempt()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Error,
            reviewerErrorCode: ReviewErrorCodes.ReviewerRoleMissing,
            reviewerError: "No role named 'Reviewer' exists; the reviewer session was not started.");
        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Error,
            scenario.ReviewApproval.Id,
            null,
            ReviewErrorCodes.ReviewerRoleMissing,
            "No role named 'Reviewer' exists; the reviewer session was not started.",
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
        Assert.Contains(ReviewErrorCodes.ReviewerRoleMissing, task.StopDetail, StringComparison.Ordinal);
        Assert.Equal(1, task.AgentAttempts);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task HumanDecision_CannotApproveOrRejectAReviewerRejectedRun()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "The regression test is missing.");
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        foreach (var decision in new[] { ReviewDecisionKind.Approve, ReviewDecisionKind.Reject })
        {
            var result = await service.DecideAsync(
                scenario.Run.Id,
                decision,
                ReviewService.HumanActor,
                "A human should not override an automatic retry.");

            Assert.False(result.Succeeded);
            Assert.Equal(ReviewDecisionError.InvalidState, result.Error);
            Assert.Contains("automatically", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task ReviewerReject_IsAutoRetriedWithoutHumanFeedbackAndKeepsReviewerEvidence()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "The regression test is missing.");
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer"
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Rejected,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(
                ReviewVerdict.Reject,
                "The change needs another test.",
                [new ReviewFinding("reviewed-change.txt", 1, ReviewFindingSeverity.Major, "The regression test is missing.")],
                "The regression test is missing."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Null(payload.Feedback);
        Assert.Equal("The regression test is missing.", payload.ReviewerFeedback);
        Assert.Equal(ReviewVerdict.Reject, payload.ReviewerVerdict);
        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.auto_retry");
        Assert.True(Directory.Exists(scenario.Handle.Path), "An automatic retry must keep the worktree.");

        // The policy is idempotent: the same gate result does not add a second decision.
        var repeat = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);
        Assert.True(repeat.Succeeded, repeat.Message);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        // The retry prompt labels the evidence as reviewer feedback, never as human feedback.
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "retry-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);

        var executor = new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, clock),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "retry-worker",
                LeaseSeconds = 120,
                RunTimeoutSeconds = 60,
                VerifyTimeoutSeconds = 60,
                RetryBackoffSeconds = 0,
                RequireNonEmptyDiff = true
            }),
            clock,
            NullLogger<RunExecutor>.Instance);

        var retry = await executor.ExecuteAsync(claim!);
        Assert.True(retry.Succeeded, $"{retry.Status} {retry.FailureReason} {retry.Feedback}");

        var retryRun = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == retry.RunId!.Value);
        Assert.Contains("Reviewer feedback: The regression test is missing.", retryRun.PromptText);
        Assert.Contains("Reviewer findings:", retryRun.PromptText);
        Assert.Contains("[Major] reviewed-change.txt:1", retryRun.PromptText);
        Assert.Contains("The regression test is missing.", retryRun.PromptText);
        Assert.DoesNotContain("Human feedback:", retryRun.PromptText);
    }

    [Fact]
    public async Task ReviewerReject_AfterInfrastructureRetries_RequeuesInsteadOfBlockingAtTheInflatedClaimCount()
    {
        // Infrastructure retries advance the monotonic claim counter (Attempts) but give the normal
        // agent attempt back. The reviewer rejection must compare the agent budget, not Attempts,
        // or a task with attempts left is blocked after a couple of infrastructure failures.
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 5,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "The regression test is missing.");
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer"
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);
        var review = new ReviewGateResult(
            ReviewGateOutcome.Rejected,
            scenario.ReviewApproval.Id,
            new ReviewVerdictResult(
                ReviewVerdict.Reject,
                "The change needs another test.",
                [new ReviewFinding("reviewed-change.txt", 1, ReviewFindingSeverity.Major, "The regression test is missing.")],
                "The regression test is missing."),
            null,
            null,
            null);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            review);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);
        Assert.Equal(5, task.Attempts);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(clock.GetUtcNow(), task.AvailableAt);

        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.auto_retry");

        // The requeued task is claimable on the agent budget even though Attempts is far above it.
        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        var claim = await queue.TryClaimAsync(scenario.Project.Id, "retry-worker", TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(6, claim!.Attempt);
        Assert.Equal(3, claim.Task.AgentAttempts);
    }

    [Fact]
    public async Task Decide_WhenTheTaskIsNotInReview_IsTypedAndChangesNothing()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            taskStatus: WorkItemStatus.Running,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.InvalidState, result.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Running,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task Decide_WithoutFeedbackOrReviewerEvidence_IsValidation()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: string.Empty,
            reviewerSummary: string.Empty);
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "   ");

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.Validation, result.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
    }

    [Fact]
    public async Task ConcurrentReject_WhileAnApproveMergeIsInFlight_IsConflictAndTheMergeIsStillRecorded()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var gated = new GatedWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));
        var service = ReviewScenarioFactory.CreateService(Database, clock, gated);
        var mainHeadBefore = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        // Hold the approve inside the real merge. The decision claim is committed before this
        // point, so the reject must see it rather than winning the TaskItems status CAS.
        var approve = service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);
        await gated.MergeEntered.WaitAsync(TimeSpan.FromSeconds(30));

        var reject = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "Do not ship this.");

        Assert.False(reject.Succeeded);
        Assert.Equal(ReviewDecisionError.Conflict, reject.Error);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.NotNull(task.DecisionClaimToken);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        gated.ReleaseMerge();
        var approved = await approve;

        Assert.True(approved.Succeeded, approved.Message);
        Assert.NotNull(approved.Review);
        Assert.Equal(WorkItemStatus.Done, approved.Review!.TaskStatus);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.Null(task.DecisionClaimToken);
            Assert.Null(task.DecisionClaimUntil);

            var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
            Assert.Equal(ApprovalStatus.Approved, decision.Status);
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
            Assert.Equal(ReviewDecisionKind.Approve, payload.Decision);
            Assert.True(payload.Merged);
            Assert.Equal(scenario.CommitSha, payload.CommitSha);

            var events = await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains("review.merged", events);
            Assert.DoesNotContain("review.rejected", events);
        }

        // The merge is on the default branch and recorded: no unrecorded merge, and the rejected
        // decision never created a second row or a second merge.
        Assert.NotEqual(mainHeadBefore, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        var parents = repo.RunGit("rev-list", "--parents", "-n", "1", "HEAD").StandardOutput.Trim();
        Assert.Equal(3, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.False(Directory.Exists(scenario.Handle.Path), "The approved worktree must be pruned.");
    }

    [Fact]
    public async Task MaintenanceStatus_WhileTheApprovedPruneIsInFlight_KeepsTheDecisionClaimLive()
    {
        // The task and decision row are already committed when the prune starts. The claim must
        // stay live through the prune; otherwise the drain would report Ready in exactly the
        // post-decision window where a restart can leave a half-removed worktree.
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var gated = new GatedWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            gateMerge: false,
            gatePrune: true);
        var service = ReviewScenarioFactory.CreateService(Database, clock, gated);

        var approve = service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);
        await gated.PruneEntered.WaitAsync(TimeSpan.FromSeconds(30));

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.NotNull(task.DecisionClaimToken);
            Assert.NotNull(task.DecisionClaimUntil);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        var coordinator = CreateMaintenanceCoordinator(clock);
        var started = await coordinator.BeginDrainAsync(
            new MaintenanceDrainRequest("ci-deploy", TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(1, started.DecisionClaimCount);
        Assert.False(started.HasDrainedWork);
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains("review decision", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains(scenario.Task.Title, StringComparison.Ordinal));

        gated.ReleasePrune();
        var approved = await approve;
        Assert.True(approved.Succeeded, approved.Message);

        var ready = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.DecisionClaimCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task MaintenanceStatus_WhileAnApproveMergeIsInFlight_ReportsTheLiveDecisionAndStaysDraining()
    {
        // The deploy drain must see the decision claim for the whole merge/prune window. The
        // decision row is committed before the prune, so counting only runs and reviewer sessions
        // would let a restart kill the checkout mutation after the task already looks Done.
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var gated = new GatedWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));
        var service = ReviewScenarioFactory.CreateService(Database, clock, gated);

        var approve = service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);
        await gated.MergeEntered.WaitAsync(TimeSpan.FromSeconds(30));

        var coordinator = CreateMaintenanceCoordinator(clock);
        var started = await coordinator.BeginDrainAsync(
            new MaintenanceDrainRequest("ci-deploy", TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(0, started.ActiveRunCount);
        Assert.Equal(0, started.ReviewerSessionCount);
        Assert.Equal(1, started.DecisionClaimCount);
        Assert.False(started.HasDrainedWork);
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains("review decision", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains(scenario.Task.Title, StringComparison.Ordinal));

        var status = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(1, status.DecisionClaimCount);
        Assert.False(status.HasDrainedWork);

        gated.ReleaseMerge();
        var approved = await approve;
        Assert.True(approved.Succeeded, approved.Message);

        // The approve released the claim only after the worktree prune; now the drain is ready.
        var ready = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.DecisionClaimCount);
        Assert.Equal(0, ready.WorkerCommandCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
        await using var db = Database.CreateDbContext();
        Assert.Equal(
            MaintenanceDrainState.Ready,
            (await db.MaintenanceDrains.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task ExpiredDecisionClaim_FromACrashedDecision_IsReclaimable()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var clock = new ManualTimeProvider(ClockNow);
        var service = ReviewScenarioFactory.CreateService(Database, clock);

        var crashedToken = Guid.NewGuid();
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.DecisionClaimToken = crashedToken;
            task.DecisionClaimUntil = ClockNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var result = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewService.HumanActor,
            "Start over after the crash.");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(WorkItemStatus.Ready, result.Review!.TaskStatus);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Null(task.DecisionClaimToken);
            Assert.Null(task.DecisionClaimUntil);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }
    }

    [Fact]
    public async Task AutonomousApprove_OnAWorkerProject_RepeatedSameHeadFailure_BlocksWithRepeatedMergeFailure()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var worker = await CreateWorkerAsync("merge-guard-worker", online: true);
        await AssignWorkerAsync(scenario, worker.Id);

        var clock = new ManualTimeProvider(ClockNow);
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        await new RunEventStore(Database.CreateFactory(), clock).EmitAsync(
            scenario.Run.Id,
            "review.auto_merge_failed",
            new
            {
                attemptKey = $"{scenario.Project.DefaultBranch}@{head}#{scenario.CommitSha}",
                reason = "AutoMergeFailed"
            });

        var factory = Database.CreateFactory();
        var commands = new WorkerCommandService(
            factory,
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(factory));
        using var stop = new CancellationTokenSource();
        var executor = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
        var loop = Task.Run(() => WorkerCommandPump.RunAsync(commands, worker.Id, executor, stop.Token));

        try
        {
            var worktrees = new WorkerGitWorktreeService(
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
                commands);
            var coordinator = ReviewScenarioFactory.CreateCoordinator(
                Database,
                clock,
                worktrees,
                new SupervisorOptions
                {
                    RetryBackoffSeconds = 0,
                    ReviewerRoleName = "Reviewer",
                    // This test pins the repeated-merge block path; auto-repair is covered separately.
                    AutoRepairSameFailureLimit = 0
                });

            var result = await coordinator.ApplyGateResultAsync(
                scenario.Run.Id,
                scenario.Task.Id,
                ApprovedGate(scenario));

            Assert.False(result.Succeeded);
            Assert.Equal(ReviewDecisionFailure.MergeFailed, result.Failure);
            Assert.True(result.Applied);
            Assert.Contains("RepeatedMergeFailure", result.Message);

            await using var db = Database.CreateDbContext();
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);

            var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
            Assert.Equal("RepeatedMergeFailure", payload.ErrorCode);
            Assert.False(payload.Merged);

            // The recorded attempt key names the worker's head, not a server-local clone.
            var failurePayloads = await db.RunEvents.AsNoTracking()
                .Where(row =>
                    row.RunId == scenario.Run.Id &&
                    row.Type == "review.auto_merge_failed")
                .OrderBy(row => row.Id)
                .Select(row => row.PayloadJson)
                .ToListAsync();
            var blockedPayload = failurePayloads
                .Select(payload => JsonDocument.Parse(payload))
                .First(document =>
                    document.RootElement.TryGetProperty("errorCode", out var errorCode) &&
                    errorCode.GetString() == "RepeatedMergeFailure");
            using (blockedPayload)
            {
                Assert.Equal(
                    $"{scenario.Project.DefaultBranch}@{head}#{scenario.CommitSha}",
                    blockedPayload.RootElement.GetProperty("attemptKey").GetString());
            }

            // The worker's actual head was read through the worker bridge, and the guard blocked
            // before any merge command could run.
            Assert.True(await db.WorkerCommands.AsNoTracking().AnyAsync(row =>
                row.WorkerId == worker.Id &&
                row.Kind == WorkerCommandKinds.GitResolveBranchHead &&
                row.Status == WorkerCommandStatus.Completed));
            Assert.False(await db.WorkerCommands.AsNoTracking().AnyAsync(row =>
                row.WorkerId == worker.Id && row.Kind == WorkerCommandKinds.GitMerge));

            Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
            Assert.True(Directory.Exists(scenario.Handle.Path), "The blocked worker merge must keep the worktree.");
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
    }

    [Fact]
    public async Task AutonomousApprove_OnAWorkerProject_AfterTheWorkerHeadMoved_AllowsOneRetry()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var worker = await CreateWorkerAsync("merge-guard-retry-worker", online: true);
        await AssignWorkerAsync(scenario, worker.Id);

        var clock = new ManualTimeProvider(ClockNow);
        var oldHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        await new RunEventStore(Database.CreateFactory(), clock).EmitAsync(
            scenario.Run.Id,
            "review.auto_merge_failed",
            new
            {
                attemptKey = $"{scenario.Project.DefaultBranch}@{oldHead}#{scenario.CommitSha}",
                reason = "AutoMergeFailed"
            });

        // Moving the default branch to a new head is the repair: the attempt key changes, so the
        // same reviewed commit may be retried deliberately.
        repo.WriteFile("repaired-default.txt", "the default branch moved\n");
        var repair = repo.Commit("chore: repair the default branch");
        Assert.True(repair.Succeeded, repair.ToString());
        var newHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.NotEqual(oldHead, newHead);

        var factory = Database.CreateFactory();
        var commands = new WorkerCommandService(
            factory,
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(factory));
        using var stop = new CancellationTokenSource();
        var executor = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
        var loop = Task.Run(() => WorkerCommandPump.RunAsync(commands, worker.Id, executor, stop.Token));

        try
        {
            var worktrees = new WorkerGitWorktreeService(
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
                commands);
            var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, worktrees);

            var result = await coordinator.ApplyGateResultAsync(
                scenario.Run.Id,
                scenario.Task.Id,
                ApprovedGate(scenario));

            Assert.True(result.Succeeded, result.Message);
            Assert.True(result.Applied);

            await using var db = Database.CreateDbContext();
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.Null(task.StopReason);

            Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
            Assert.Equal(
                newHead,
                repo.RunGit("rev-parse", "HEAD^1").StandardOutput.Trim());

            // Exactly one worker head read and one worker merge ran: the new key was counted as
            // zero prior failures and the retry was allowed once.
            Assert.Equal(
                1,
                await db.WorkerCommands.CountAsync(row =>
                    row.WorkerId == worker.Id &&
                    row.Kind == WorkerCommandKinds.GitResolveBranchHead &&
                    row.Status == WorkerCommandStatus.Completed));
            Assert.Equal(
                1,
                await db.WorkerCommands.CountAsync(row =>
                    row.WorkerId == worker.Id &&
                    row.Kind == WorkerCommandKinds.GitMerge &&
                    row.Status == WorkerCommandStatus.Completed));
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
    }

    [Fact]
    public async Task AutonomousApprove_OnAWorkerProject_WhenTheHeadCannotBeRead_FailsClosed()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var worker = await CreateWorkerAsync("merge-guard-offline-worker", online: false);
        await AssignWorkerAsync(scenario, worker.Id);

        var clock = new ManualTimeProvider(ClockNow);
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        await new RunEventStore(Database.CreateFactory(), clock).EmitAsync(
            scenario.Run.Id,
            "review.auto_merge_failed",
            new
            {
                attemptKey = $"{scenario.Project.DefaultBranch}@{head}#{scenario.CommitSha}",
                reason = "AutoMergeFailed"
            });

        var factory = Database.CreateFactory();
        var commands = new WorkerCommandService(
            factory,
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(factory));
        var worktrees = new WorkerGitWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            commands);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, worktrees);

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, result.Failure);
        Assert.True(result.Applied);
        Assert.Contains("DefaultBranchHeadUnavailable", result.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewCheckoutNotReady, task.StopReason);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal("DefaultBranchHeadUnavailable", payload.ErrorCode);
        Assert.False(payload.Merged);

        // A failed head read is checkout evidence, not a merge attempt, so it cannot permanently
        // refuse the retry after the worker is back. The seeded event is the only merge failure.
        Assert.Equal(
            1,
            await db.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == "review.auto_merge_failed"));
        Assert.Equal(
            0,
            await db.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == "review.merge_failed"));
        Assert.True(await db.RunEvents.AsNoTracking().AnyAsync(row =>
            row.RunId == scenario.Run.Id && row.Type == "review.preflight_failed"));
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task AutonomousApprove_OnAServerLocalProject_KeepsTheLocalHeadGuard()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);

        await using (var modeDb = Database.CreateDbContext())
        {
            var project = await modeDb.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            await modeDb.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        await new RunEventStore(Database.CreateFactory(), clock).EmitAsync(
            scenario.Run.Id,
            "review.auto_merge_failed",
            new
            {
                attemptKey = $"{scenario.Project.DefaultBranch}@{head}#{scenario.CommitSha}",
                reason = "AutoMergeFailed"
            });

        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions
            {
                RetryBackoffSeconds = 0,
                ReviewerRoleName = "Reviewer",
                // This test pins the repeated-merge block path; auto-repair is covered separately.
                AutoRepairSameFailureLimit = 0
            });
        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, result.Failure);
        Assert.Contains("RepeatedMergeFailure", result.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.Empty(await db.WorkerCommands.AsNoTracking().ToListAsync());
    }

    private async Task<WorkerNode> CreateWorkerAsync(string name, bool online)
    {
        var worker = new WorkerNode
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            TokenHash = new string('a', 64),
            LastSeenAt = online ? DateTimeOffset.UtcNow : null
        };

        await using var db = Database.CreateDbContext();
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task AssignWorkerAsync(ReviewScenario scenario, Guid workerId)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
        project.DefaultWorkerId = workerId;
        project.ReviewMode = ReviewMode.Autonomous;

        var run = await db.Runs.SingleAsync(row => row.Id == scenario.Run.Id);
        run.WorkerId = workerId;
        await db.SaveChangesAsync();
    }

    private static ReviewGateResult ApprovedGate(ReviewScenario scenario) => new(
        ReviewGateOutcome.Approved,
        scenario.ReviewApproval.Id,
        null,
        null,
        null,
        "The reviewer approved the change.");

    private MaintenanceCoordinator CreateMaintenanceCoordinator(TimeProvider time)
    {
        var factory = Database.CreateFactory();
        return new MaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, time),
            new MaintenanceDrainStore(factory, time),
            new MaintenanceGate(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            new AtriumInstance(time, "review-maintenance-test-instance"),
            Options.Create(new MaintenanceOptions
            {
                DrainTimeoutSeconds = 30,
                MaxDrainTimeoutSeconds = 60,
                PollMilliseconds = 25
            }),
            time,
            NullLogger<MaintenanceCoordinator>.Instance);
    }

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    /// <summary>
    /// Blocks the real merge and/or prune so a test can inspect the durable claim while the
    /// approve is genuinely in flight.
    /// </summary>
    private sealed class GatedWorktreeService(
        IWorktreeService inner,
        bool gateMerge = true,
        bool gatePrune = false) : IWorktreeService
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pruneEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pruneRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task MergeEntered => _entered.Task;

        public Task PruneEntered => _pruneEntered.Task;

        public void ReleaseMerge() => _release.TrySetResult();

        public void ReleasePrune() => _pruneRelease.TrySetResult();

        public Task<WorktreeHandle> ResolveHandleAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null) =>
            inner.ResolveHandleAsync(project, task, cancellationToken, workerId);

        public Task<WorktreeHandle> CreateAsync(Project project, TaskItem task, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(project, task, cancellationToken);

        public Task<WorktreeHandle> EnsureAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
            inner.EnsureAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public Task<WorktreeEnsureResult> EnsureWithResultAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
            inner.EnsureWithResultAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public Task<bool> IsDirtyAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.IsDirtyAsync(handle, cancellationToken);

        public Task<string> CommitAllAsync(WorktreeHandle handle, string message, CancellationToken cancellationToken = default) =>
            inner.CommitAllAsync(handle, message, cancellationToken);

        public async Task RemoveAsync(
            WorktreeHandle handle,
            bool force,
            CancellationToken cancellationToken = default)
        {
            if (gatePrune)
            {
                _pruneEntered.TrySetResult();
                await _pruneRelease.Task.WaitAsync(cancellationToken);
            }

            await inner.RemoveAsync(handle, force, cancellationToken);
        }

        public Task<string> DiffStatAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.DiffStatAsync(handle, cancellationToken);

        public Task<string> DiffStatAgainstBaseAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.DiffStatAgainstBaseAsync(handle, cancellationToken);

        public Task<string> ResolveHeadAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.ResolveHeadAsync(handle, cancellationToken);

        public Task<bool> HeadContainsPathAsync(
            WorktreeHandle handle,
            string repositoryRelativePath,
            CancellationToken cancellationToken = default) =>
            inner.HeadContainsPathAsync(handle, repositoryRelativePath, cancellationToken);

        public Task<string?> ResolveBranchHeadAsync(
            Project project,
            string branch,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            inner.ResolveBranchHeadAsync(project, branch, cancellationToken, workerId);

        public Task<bool> IsCommitAncestorOfDefaultBranchAsync(
            Project project,
            string commitSha,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            inner.IsCommitAncestorOfDefaultBranchAsync(project, commitSha, cancellationToken, workerId);

        public async Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
            Project project,
            string sourceBranch,
            string expectedCommitSha,
            string? message = null,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? integrationCommitSha = null)
        {
            _entered.TrySetResult();
            if (gateMerge)
            {
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await inner.MergeIntoDefaultBranchAsync(
                project,
                sourceBranch,
                expectedCommitSha,
                message,
                cancellationToken,
                workerId,
                integrationCommitSha);
        }

        public Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
            Project project,
            WorktreeHandle handle,
            string expectedCommitSha,
            WorktreeIntegrationStrategy strategy,
            CancellationToken cancellationToken = default) =>
            inner.IntegrateDefaultBranchAsync(project, handle, expectedCommitSha, strategy, cancellationToken);

        public Task ResetToCommitAsync(
            WorktreeHandle handle,
            string commitSha,
            CancellationToken cancellationToken = default) =>
            inner.ResetToCommitAsync(handle, commitSha, cancellationToken);

        public Task<bool> DeleteBranchAsync(Project project, string branch, bool force = false, CancellationToken cancellationToken = default, Guid? workerId = null) =>
            inner.DeleteBranchAsync(project, branch, force, cancellationToken, workerId);
    }

    /// <summary>Makes the worktree dirty right after a successful merge so the real prune is refused.</summary>
    private sealed class DirtyingAfterMergeWorktreeService(IWorktreeService inner, string worktreePath)
        : IWorktreeService
    {
        public const string BlockerFile = "prune-blocker.txt";

        public Task<WorktreeHandle> ResolveHandleAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null) =>
            inner.ResolveHandleAsync(project, task, cancellationToken, workerId);

        public Task<WorktreeHandle> CreateAsync(Project project, TaskItem task, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(project, task, cancellationToken);

        public Task<WorktreeHandle> EnsureAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
            inner.EnsureAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public Task<WorktreeEnsureResult> EnsureWithResultAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
            inner.EnsureWithResultAsync(project, task, cancellationToken, workerId, expectedCommitSha);

        public Task<bool> IsDirtyAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.IsDirtyAsync(handle, cancellationToken);

        public Task<string> CommitAllAsync(WorktreeHandle handle, string message, CancellationToken cancellationToken = default) =>
            inner.CommitAllAsync(handle, message, cancellationToken);

        public Task RemoveAsync(WorktreeHandle handle, bool force, CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(handle, force, cancellationToken);

        public Task<string> DiffStatAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.DiffStatAsync(handle, cancellationToken);

        public Task<string> DiffStatAgainstBaseAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.DiffStatAgainstBaseAsync(handle, cancellationToken);

        public Task<string> ResolveHeadAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
            inner.ResolveHeadAsync(handle, cancellationToken);

        public Task<bool> HeadContainsPathAsync(
            WorktreeHandle handle,
            string repositoryRelativePath,
            CancellationToken cancellationToken = default) =>
            inner.HeadContainsPathAsync(handle, repositoryRelativePath, cancellationToken);

        public Task<string?> ResolveBranchHeadAsync(
            Project project,
            string branch,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            inner.ResolveBranchHeadAsync(project, branch, cancellationToken, workerId);

        public Task<bool> IsCommitAncestorOfDefaultBranchAsync(
            Project project,
            string commitSha,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            inner.IsCommitAncestorOfDefaultBranchAsync(project, commitSha, cancellationToken, workerId);

        public async Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
            Project project,
            string sourceBranch,
            string expectedCommitSha,
            string? message = null,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? integrationCommitSha = null)
        {
            var result = await inner.MergeIntoDefaultBranchAsync(
                project,
                sourceBranch,
                expectedCommitSha,
                message,
                cancellationToken,
                workerId,
                integrationCommitSha);

            await File.WriteAllTextAsync(
                Path.Combine(worktreePath, BlockerFile),
                "uncommitted reviewer artifact\n",
                cancellationToken);
            return result;
        }

        public Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
            Project project,
            WorktreeHandle handle,
            string expectedCommitSha,
            WorktreeIntegrationStrategy strategy,
            CancellationToken cancellationToken = default) =>
            inner.IntegrateDefaultBranchAsync(project, handle, expectedCommitSha, strategy, cancellationToken);

        public Task ResetToCommitAsync(
            WorktreeHandle handle,
            string commitSha,
            CancellationToken cancellationToken = default) =>
            inner.ResetToCommitAsync(handle, commitSha, cancellationToken);

        public Task<bool> DeleteBranchAsync(Project project, string branch, bool force = false, CancellationToken cancellationToken = default, Guid? workerId = null) =>
            inner.DeleteBranchAsync(project, branch, force, cancellationToken, workerId);
    }

    private sealed class RecordingTaskSupersessionReconciler : ITaskSupersessionReconciler
    {
        public List<SupersessionCall> Calls { get; } = [];

        public Task<IReadOnlyList<SupersededTaskChange>> ReconcileAfterMergeAsync(
            Guid projectId,
            Guid mergedRunId,
            string mergeCommitSha,
            string defaultBranch,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new SupersessionCall(projectId, mergedRunId, mergeCommitSha, defaultBranch));
            return Task.FromResult<IReadOnlyList<SupersededTaskChange>>([]);
        }
    }

    private sealed record SupersessionCall(
        Guid ProjectId,
        Guid MergedRunId,
        string MergeCommitSha,
        string DefaultBranch);
}
