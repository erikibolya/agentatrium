using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The review gate's checkout preflight and its no-loop guard: a wrong, dirty, behind or diverged
/// project checkout is a typed refusal, and an automatic retry of the exact same stale merge is
/// blocked until the default branch is repaired.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class ReviewCheckoutPreflightTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task HumanApprove_WhenTheCheckoutIsDirtyOrOnTheWrongBranch_IsTypedAndKeepsReview()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var service = ReviewScenarioFactory.CreateService(Database, new ManualTimeProvider(ClockNow));
        var headBefore = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        repo.WriteFile("dirty-main.txt", "dirty\n");
        var dirty = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(dirty.Succeeded);
        Assert.Equal(ReviewDecisionError.PreflightFailed, dirty.Error);
        Assert.Contains("DirtyRepository", dirty.Message);
        File.Delete(Path.Combine(repo.Path, "dirty-main.txt"));

        var checkout = repo.RunGit("checkout", "-b", "release");
        Assert.True(checkout.Succeeded, checkout.StandardError);
        var wrong = await service.DecideAsync(
            scenario.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(wrong.Succeeded);
        Assert.Equal(ReviewDecisionError.PreflightFailed, wrong.Error);
        Assert.Contains("WrongBranch", wrong.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Equal(headBefore, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        Assert.Equal(
            2,
            await db.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == "review.preflight_failed"));

        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task AutonomousApprove_WhenTheCheckoutIsBehind_BlocksWithTheTypedPreflightReason()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        await SetAutonomousAsync(scenario.Project.Id);
        MakeCheckoutBehindRemote(repo);

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(outcome.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, outcome.Failure);
        Assert.True(outcome.Applied);
        Assert.Contains("BehindRemote", outcome.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewCheckoutNotReady, task.StopReason);
        Assert.Contains("BehindRemote", task.StopDetail);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson);
        Assert.NotNull(payload);
        Assert.Equal("BehindRemote", payload.ErrorCode);
        Assert.False(payload.Merged);

        var preflight = await db.RunEvents.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Type == "review.preflight_failed");
        using var json = JsonDocument.Parse(preflight.PayloadJson);
        Assert.Equal("BehindRemote", json.RootElement.GetProperty("reason").GetString());
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task AutonomousApprove_RepeatedPreflightFailure_StaysBlockedUntilTheCheckoutIsRepaired()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var clock = new ManualTimeProvider(ClockNow);
        await SetAutonomousAsync(scenario.Project.Id);
        MakeCheckoutBehindRemote(repo);

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, first.Failure);

        // Simulate the external watchdog putting the same run back into Review without repairing
        // the checkout. A preflight failure is not a merge/build failure, so it is re-evaluated
        // and blocked again instead of being reported as a repeated merge.
        await ReopenTheSameRunAsync(scenario);

        var second = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(second.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, second.Failure);
        Assert.Contains("BehindRemote", second.Message);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.RunEvents.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Type == "review.preflight_failed"));

            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.ReviewCheckoutNotReady, task.StopReason);
        }

        // Repair the stale checkout, reopen the same reviewed run and retry. The default-branch
        // head moved, so the merge now succeeds.
        var local = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == scenario.Project.Id);
            var sync = await local.SyncCheckoutAsync(project);
            Assert.True(sync.Succeeded, sync.Message);
        }

        await ReopenTheSameRunAsync(scenario);

        var repaired = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.True(repaired.Succeeded, repaired.Message);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Done, task.Status);
        }

        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task AutonomousApprove_AfterADirtyCheckoutIsCleaned_RetriesTheSameReviewedCommit()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await SetAutonomousAsync(scenario.Project.Id);
        var headBefore = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("dirty-main.txt", "dirty\n");

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, new ManualTimeProvider(ClockNow));
        var denied = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(denied.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, denied.Failure);
        Assert.Contains("DirtyRepository", denied.Message);

        // Cleaning the checkout repairs the merge target without moving its head.
        File.Delete(Path.Combine(repo.Path, "dirty-main.txt"));
        Assert.Equal(headBefore, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        await ReopenTheSameRunAsync(scenario);

        var retried = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.True(retried.Succeeded, retried.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task AutonomousApprove_AfterTheWrongBranchIsRepaired_RetriesTheSameReviewedCommit()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await SetAutonomousAsync(scenario.Project.Id);
        var headBefore = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("checkout", "-b", "release").Succeeded);

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, new ManualTimeProvider(ClockNow));
        var denied = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(denied.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, denied.Failure);
        Assert.Contains("WrongBranch", denied.Message);

        // Checking out the configured default repairs the merge target without moving its head.
        Assert.True(repo.RunGit("checkout", ToyRepoFixture.BaseBranch).Succeeded);
        Assert.Equal(headBefore, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        await ReopenTheSameRunAsync(scenario);

        var retried = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.True(retried.Succeeded, retried.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task AutonomousApprove_RepeatedBuildFailure_DoesNotRetryTheSameBase()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "# the main branch version\n");
        Assert.True(repo.Commit("test: change the conflict file on the main branch").Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            // The integration merge resolves the conflict, but the project build always fails.
            project.VerifyCommand = OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1";
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            // This test pins the block-only path; the auto-repair policy is covered separately.
            AutoRepairSameFailureLimit = 0,
            MaxIntegrationRemediations = 0
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);

        // The integration merge succeeds and the verify command fails; the task blocks instead of
        // requeueing the same reviewed branch against the same stale base. Remediation is disabled
        // so this test isolates the repeated-base guard.
        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));
        Assert.Equal(ReviewDecisionFailure.MergeFailed, first.Failure);
        Assert.Contains("AutoMergeFailed", first.Message);

        await ReopenTheSameRunAsync(scenario);

        var second = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(second.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, second.Failure);
        Assert.Contains("RepeatedMergeFailure", second.Message);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);

        // The first attempt ran the integration and its verify once; the retry never touched git
        // again, so the same stale base cannot loop.
        var integrationAttempts = await verify.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id && row.Type == "review.integration_attempt")
            .ToListAsync();
        Assert.Single(integrationAttempts);
        using (var payload = JsonDocument.Parse(integrationAttempts[0].PayloadJson))
        {
            var verifyExitCode = payload.RootElement.EnumerateObject()
                .Single(property => string.Equals(
                    property.Name,
                    "verifyExitCode",
                    StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, verifyExitCode.Value.GetInt32());

            // A build/test failure usually explains itself on stdout (MSBuild errors, test names);
            // stderr is often empty, so both streams are durable evidence.
            var verifyStdout = payload.RootElement.EnumerateObject()
                .Single(property => string.Equals(
                    property.Name,
                    "verifyStdout",
                    StringComparison.OrdinalIgnoreCase));
            Assert.Equal(JsonValueKind.String, verifyStdout.Value.ValueKind);
        }

        Assert.Equal(
            1,
            await verify.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == "review.integration_exhausted"));
        Assert.True(Directory.Exists(scenario.Handle.Path), "A failed merge keeps the worktree.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "A failed merge keeps the branch.");
    }

    private async Task SetAutonomousAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == projectId);
        project.ReviewMode = ReviewMode.Autonomous;
        await db.SaveChangesAsync();
    }

    private static void MakeCheckoutBehindRemote(ToyRepoFixture repo)
    {
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);

        var remote = repo.RunGit("remote", "add", "origin", repo.Path);
        Assert.True(remote.Succeeded, remote.StandardError);
        var update = repo.RunGit("update-ref", "refs/remotes/origin/dev", remoteSha);
        Assert.True(update.Succeeded, update.StandardError);
    }

    private async Task ReopenTheSameRunAsync(ReviewScenario scenario)
    {
        await using var db = Database.CreateDbContext();
        var decisions = await db.Approvals
            .Where(row => row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind)
            .ToListAsync();
        db.Approvals.RemoveRange(decisions);

        var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
        task.Status = WorkItemStatus.Review;
        task.StopReason = null;
        task.StopDetail = null;
        task.CompletedAt = null;

        await db.SaveChangesAsync();
    }

    private static ReviewGateResult ApprovedGate(ReviewScenario scenario) => new(
        ReviewGateOutcome.Approved,
        scenario.ReviewApproval.Id,
        null,
        null,
        null,
        "The reviewer approved the change.");
}
