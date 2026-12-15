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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The deterministic supervisor auto-repair policy on the real review coordinator: a merge/verify
/// failure returns the task to Ready with builder guidance and durable evidence instead of blocking;
/// the same signature blocks after the configured limit, a new signature repairs again, and
/// preflight/configuration/protected-branch failures never auto-repair.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class ReviewAutoRepairTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 9, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FirstAutomaticVerifyFailure_RequeuesWithGuidanceInsteadOfBlocking()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedFailingIntegrationAsync(repo);
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            AutoRepairSameFailureLimit = 2,
            AutoRepairMaxAttempts = 8
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);

        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(outcome.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(3, task.MaxAttempts);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);
        Assert.Null(task.DecisionClaimToken);
        Assert.Null(task.DecisionClaimUntil);
        Assert.Null(task.StartedAt);
        Assert.Null(task.CompletedAt);
        Assert.Equal(ClockNow, task.AvailableAt);

        Assert.Contains(AutoRepairPolicy.GuidanceMarker, task.Description);
        Assert.Contains("conflict.txt", task.Description);
        Assert.Contains("the verify command exited with code 1", task.Description);
        Assert.Contains("Do not discard either side", task.Description);

        var repair = await db.RunEvents.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Type == AutoRepairPolicy.EventType);
        using (var payload = JsonDocument.Parse(repair.PayloadJson))
        {
            var root = payload.RootElement;
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("repairKey").GetString()));
            Assert.Equal(1, root.GetProperty("sameKeyAttempt").GetInt32());
            Assert.Equal(2, root.GetProperty("sameKeyLimit").GetInt32());
            Assert.Equal(1, root.GetProperty("globalAttempt").GetInt32());
            Assert.Equal(8, root.GetProperty("globalLimit").GetInt32());
            Assert.Equal("AutoMergeFailed", root.GetProperty("errorCode").GetString());
            Assert.Equal(ToyRepoFixture.BaseBranch, root.GetProperty("defaultBranch").GetString());
            Assert.Equal(1, root.GetProperty("verifyExitCode").GetInt32());
            Assert.Contains(
                root.GetProperty("conflictFiles").EnumerateArray(),
                item => item.GetString() == "conflict.txt");
        }

        Assert.False(await db.RunEvents.AnyAsync(row =>
            row.RunId == scenario.Run.Id && row.Type == "review.auto_merge_failed"));
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.True(Directory.Exists(scenario.Handle.Path), "An auto-repair must keep the worktree.");
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.Handle.Branch}").Succeeded,
            "An auto-repair must keep the branch.");
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    [Fact]
    public async Task SecondFailureWithTheSameSignatureAfterTheLimit_BlocksAndNamesTheRepeat()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedFailingIntegrationAsync(repo);
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            AutoRepairSameFailureLimit = 1,
            AutoRepairMaxAttempts = 8
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);

        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));
        Assert.True(first.Succeeded, first.Message);

        var secondRun = await OpenNextAttemptAsync(scenario, "fix: the builder made another change");
        var second = await coordinator.ApplyGateResultAsync(
            secondRun.Run.Id,
            secondRun.Task.Id,
            secondRun.Gate);

        Assert.False(second.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, second.Failure);
        Assert.Contains("same failure repeated 1 time(s)", second.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.Contains("same failure repeated", task.StopDetail);
        Assert.Contains("branch and worktree were kept", task.StopDetail);

        Assert.Equal(
            1,
            await db.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == AutoRepairPolicy.EventType));
        Assert.Equal(
            0,
            await db.RunEvents.CountAsync(row =>
                row.RunId == secondRun.Run.Id && row.Type == AutoRepairPolicy.EventType));
        Assert.True(await db.RunEvents.AnyAsync(row =>
            row.RunId == secondRun.Run.Id && row.Type == "review.auto_merge_failed"));

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == secondRun.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var decisionPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal("AutoMergeFailed", decisionPayload.ErrorCode);
        Assert.True(Directory.Exists(scenario.Handle.Path), "A blocked repair must keep the worktree.");
    }

    [Fact]
    public async Task DifferentDefaultHead_RepairsAgainAfterTheSameSignatureLimit()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedFailingIntegrationAsync(repo);
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1,
            AutoRepairSameFailureLimit = 1,
            AutoRepairMaxAttempts = 8
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);

        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));
        Assert.True(first.Succeeded, first.Message);

        // Another change landed on the default branch: the stale base changed, so the failure
        // signature is different and one more repair is allowed.
        repo.WriteFile("default-repair.txt", "a repaired default branch\n");
        Assert.True(repo.Commit("chore: repair the default branch").Succeeded);

        var secondRun = await OpenNextAttemptAsync(scenario, "fix: retry against the repaired base");
        var second = await coordinator.ApplyGateResultAsync(
            secondRun.Run.Id,
            secondRun.Task.Id,
            secondRun.Gate);

        Assert.True(second.Succeeded, second.Message);
        Assert.True(second.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);

        var repairs = await db.RunEvents.AsNoTracking()
            .Where(row => row.Type == AutoRepairPolicy.EventType &&
                          (row.RunId == scenario.Run.Id || row.RunId == secondRun.Run.Id))
            .OrderBy(row => row.CreatedAt)
            .Select(row => row.PayloadJson)
            .ToListAsync();
        Assert.Equal(2, repairs.Count);
        var keys = repairs
            .Select(payload => JsonDocument.Parse(payload))
            .Select(document =>
            {
                using (document)
                {
                    return document.RootElement.GetProperty("repairKey").GetString();
                }
            })
            .ToList();
        Assert.Equal(2, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task PreflightFailure_StillBlocksImmediatelyWithoutAutoRepair()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await SetProjectAsync(scenario.Project.Id, ReviewMode.Autonomous, verifyCommand: null);
        MakeCheckoutBehindRemote(repo);

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, new ManualTimeProvider(ClockNow));
        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(outcome.Succeeded);
        Assert.Equal(ReviewDecisionFailure.PreflightFailed, outcome.Failure);
        Assert.Contains("BehindRemote", outcome.Message);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewCheckoutNotReady, task.StopReason);
        Assert.Equal(
            0,
            await db.RunEvents.CountAsync(row => row.Type == AutoRepairPolicy.EventType));
    }

    [Fact]
    public async Task ProtectedBranchFailure_StillBlocksImmediatelyWithoutAutoRepair()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            project.DefaultBranch = "main";
            await db.SaveChangesAsync();
        }

        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, new ManualTimeProvider(ClockNow));
        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(outcome.Succeeded);
        Assert.Equal(ReviewDecisionFailure.MergeFailed, outcome.Failure);
        Assert.Contains("ProtectedBranch", outcome.Message);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewMergeFailed, task.StopReason);
        Assert.Equal(
            0,
            await verify.RunEvents.CountAsync(row => row.Type == AutoRepairPolicy.EventType));
    }

    [Fact]
    public async Task ReviewerConfigurationFailure_StillBlocksImmediatelyWithoutAutoRepair()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await SetProjectAsync(scenario.Project.Id, ReviewMode.Autonomous, verifyCommand: null);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, new ManualTimeProvider(ClockNow));

        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            new ReviewGateResult(
                ReviewGateOutcome.Error,
                null,
                null,
                ReviewErrorCodes.ReviewerRoleMissing,
                "The reviewer role is missing.",
                null));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(outcome.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewerConfigFailed, task.StopReason);
        Assert.Equal(
            0,
            await db.RunEvents.CountAsync(row => row.Type == AutoRepairPolicy.EventType));
    }

    [Fact]
    public async Task AConcurrentLiveDecisionClaim_PreventsTheAutoRepairRequeue()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedFailingIntegrationAsync(repo);
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 0,
            ReviewerRoleName = "Reviewer",
            IntegrationAttempts = 1
        };
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock, options: options);

        var foreignToken = Guid.NewGuid();
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.DecisionClaimToken = foreignToken;
            task.DecisionClaimUntil = ClockNow.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        var outcome = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            ApprovedGate(scenario));

        Assert.False(outcome.Succeeded);
        Assert.Equal(ReviewDecisionFailure.Conflict, outcome.Failure);

        await using var verify = Database.CreateDbContext();
        var unchanged = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Review, unchanged.Status);
        Assert.Equal(foreignToken, unchanged.DecisionClaimToken);
        Assert.Equal(
            0,
            await verify.RunEvents.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Type == AutoRepairPolicy.EventType));
    }

    private async Task<ReviewScenario> SeedFailingIntegrationAsync(ToyRepoFixture repo)
    {
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            includeConflictFile: true);
        repo.WriteFile(ReviewScenarioFactory.ConflictFile, "the main branch version\n");
        Assert.True(repo.Commit("test: conflicting main change").Succeeded);

        await SetProjectAsync(
            scenario.Project.Id,
            ReviewMode.Autonomous,
            FailingVerify("error: integration verify failed"));
        return scenario;
    }

    private async Task SetProjectAsync(Guid projectId, ReviewMode mode, string? verifyCommand)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == projectId);
        project.ReviewMode = mode;
        if (!string.IsNullOrWhiteSpace(verifyCommand))
        {
            project.VerifyCommand = verifyCommand;
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Simulates the next builder attempt after an auto-repair: the same task and deterministic
    /// branch/worktree, a new commit, a Succeeded run at the next attempt, a fresh reviewer
    /// approval and the task back in Review.
    /// </summary>
    private async Task<NextAttempt> OpenNextAttemptAsync(ReviewScenario scenario, string commitMessage)
    {
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        await File.WriteAllTextAsync(
            Path.Combine(scenario.Handle.Path, $"attempt-{Guid.NewGuid():N}.txt"),
            "the next builder attempt\n");
        var commitSha = await worktrees.CommitAllAsync(scenario.Handle, commitMessage);

        await using var db = Database.CreateDbContext();
        var now = ClockNow.AddMinutes(1);
        var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
        task.Status = WorkItemStatus.Review;
        task.Attempts = 2;
        task.AgentAttempts = 1;
        task.StartedAt = now.AddMinutes(-1);
        task.CompletedAt = null;
        task.AvailableAt = now;
        task.DecisionClaimToken = null;
        task.DecisionClaimUntil = null;

        var reviewerPayload = ReviewJson.Deserialize<ReviewApprovalPayload>(scenario.ReviewApproval.PayloadJson)!;
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = scenario.Agent.Id,
            OpenCodeSessionId = "ses_auto_repair_" + Guid.NewGuid().ToString("N"),
            Status = RunStatus.Succeeded,
            Attempt = 2,
            WorktreePath = scenario.Handle.Path,
            BranchName = scenario.Handle.Branch,
            CommitSha = commitSha,
            DiffStat = scenario.DiffStat,
            VerifyCommand = scenario.Project.VerifyCommand,
            VerifyExitCode = 0,
            VerifyStdout = "verified\n",
            VerifyStderr = string.Empty,
            VerifyDurationMs = 12,
            StartedAt = now.AddMinutes(-2),
            EndedAt = now.AddMinutes(-1),
            CostUsd = 0.01m,
            Tokens = 100,
            Summary = "The next builder attempt committed a change."
        };
        db.Runs.Add(run);
        var approval = new Approval
        {
            RunId = run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(reviewerPayload with
            {
                RunId = run.Id,
                TaskId = task.Id,
                Attempt = run.Attempt,
                CommitSha = commitSha
            }),
            Status = ApprovalStatus.Approved,
            CreatedAt = now.AddMinutes(-1),
            DecidedAt = now.AddMinutes(-1)
        };
        db.Approvals.Add(approval);
        await db.SaveChangesAsync();

        return new NextAttempt(
            run,
            task,
            new ReviewGateResult(
                ReviewGateOutcome.Approved,
                approval.Id,
                null,
                null,
                null,
                "The reviewer approved the next attempt."));
    }

    private static string FailingVerify(string message) =>
        OperatingSystem.IsWindows()
            ? $"echo {message} 1>&2 & exit /b 1"
            : $"echo \"{message}\" 1>&2; exit 1";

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

    private static ReviewGateResult ApprovedGate(ReviewScenario scenario) => new(
        ReviewGateOutcome.Approved,
        scenario.ReviewApproval.Id,
        null,
        null,
        null,
        "The reviewer approved the change.");

    private sealed record NextAttempt(Run Run, TaskItem Task, ReviewGateResult Gate);
}
