using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The autonomy session review decisions against real git and PostgreSQL. Approve merges only into
/// the project default branch and records the human decision, reject blocks with a note, request
/// changes requeues the same task with feedback, repeats are idempotent and stale or conflicting
/// actions are typed conflicts.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class AutonomySessionReviewServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Get_ReturnsThePersistedReportFeaturesEvidenceVerifyRiskAndRecommendation()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            features: 2,
            includeEvidence: true);
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var view = await service.GetAsync(scenario.Session.Id);

        Assert.NotNull(view);
        Assert.Equal(scenario.Project.Name, view!.ProjectName);
        Assert.Equal(ToyRepoFixture.BaseBranch, view.DefaultBranch);
        Assert.Equal(AutonomySessionStatus.WaitingForDecision, view.Status);
        Assert.Equal(scenario.Schedule.Name, view.ScheduleName);
        Assert.Equal("Ship the next reviewed feature slice.", view.Objective);
        Assert.True(view.CanMergeToDefaultBranch);

        Assert.Equal(2, view.Reports.Count);
        var outcome = view.Reports[0];
        Assert.Equal(AutonomyReportKind.Outcome, outcome.Kind);
        Assert.Equal(AutonomyReviewScenarioFactory.SessionReportTitle, outcome.Title);
        Assert.Equal(AutonomyReviewScenarioFactory.SessionReportBody, outcome.Body);

        Assert.Equal(2, view.Features.Count);
        foreach (var feature in view.Features)
        {
            Assert.True(feature.CanDecide);
            Assert.Equal(WorkItemStatus.Review, feature.TaskStatus);
            Assert.Equal(RunStatus.Succeeded, feature.RunStatus);
            Assert.Equal(AutonomyFeatureRisk.Low, feature.Risk);
            Assert.Equal(AutonomyDecisionKind.Approve, feature.RecommendedDecision);
            Assert.Contains("reviewer approved", feature.RecommendationReason, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(feature.Review);
            Assert.Equal(ReviewVerdict.Approve, feature.Review!.Verdict);
            Assert.Single(feature.Review.Findings);
            Assert.Equal(ReviewFindingSeverity.Nit, feature.Review.Findings[0].Severity);
            Assert.Equal(0, feature.VerifyExitCode);
            Assert.Equal(14, feature.VerifyDurationMs);
            Assert.Contains("tests passed", feature.VerifyStdout);
            Assert.StartsWith("atrium/", feature.BranchName);
            Assert.False(string.IsNullOrWhiteSpace(feature.CommitSha));
            Assert.Single(feature.Screenshots);
            Assert.Contains("Feature", feature.Screenshots[0].Title);
        }
    }

    [Fact]
    public async Task Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(outcome.Review);
        var decided = Assert.Single(outcome.Review!.Features);
        Assert.Equal(WorkItemStatus.Done, decided.TaskStatus);
        Assert.NotNull(decided.Decision);
        Assert.Equal(AutonomyDecisionKind.Approve, decided.Decision!.Decision);
        Assert.Equal(ReviewActors.Human, decided.Decision.Actor);
        Assert.True(decided.Decision.Merged);
        Assert.Equal(ToyRepoFixture.BaseBranch, decided.Decision.DefaultBranch);
        Assert.False(string.IsNullOrWhiteSpace(decided.Decision.MergeCommitSha));
        Assert.False(decided.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
        Assert.Equal(WorkItemStatus.Done, task.Status);

        var reviewDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var reviewPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(reviewDecision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.Approve, reviewPayload.Decision);
        Assert.Equal(ReviewActors.Human, reviewPayload.Actor);
        Assert.True(reviewPayload.Merged);
        Assert.Equal(ToyRepoFixture.BaseBranch, reviewPayload.DefaultBranch);
        Assert.False(string.IsNullOrWhiteSpace(reviewPayload.MergeCommitSha));

        var autonomyDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Approved, autonomyDecision.Status);
        var autonomyPayload = ReviewJson.Deserialize<AutonomyReviewDecisionPayload>(autonomyDecision.PayloadJson)!;
        Assert.Equal(AutonomyDecisionKind.Approve, autonomyPayload.Decision);
        Assert.Equal(ReviewActors.Human, autonomyPayload.Actor);
        Assert.True(autonomyPayload.Merged);
        Assert.Equal(ToyRepoFixture.BaseBranch, autonomyPayload.DefaultBranch);
        Assert.Equal(WorkItemStatus.Done, autonomyPayload.TaskStatusAfter);

        // Real git: the commit landed on dev, the worktree was pruned and no main branch exists.
        Assert.True(File.Exists(Path.Combine(repo.Path, feature.FileName)));
        Assert.False(Directory.Exists(feature.Handle.Path));
        Assert.Equal(
            ToyRepoFixture.BaseBranch,
            repo.RunGit("rev-parse", "--abbrev-ref", "HEAD").StandardOutput.Trim());
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/main").Succeeded,
            "Approve must never create or merge main.");
        Assert.NotEqual(feature.CommitSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        var parents = repo.RunGit("rev-list", "--parents", "-n", "1", "HEAD").StandardOutput.Trim();
        Assert.Equal(3, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        // A repeated approve is an idempotent no-op, never a second merge or transition.
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var repeated = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);
        Assert.True(repeated.Succeeded, repeated.Message);
        Assert.Contains("already applied", repeated.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));

        // A different decision after the first is a conflict and leaves the persisted state alone.
        var conflicting = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Reject,
            "too late");
        Assert.False(conflicting.Succeeded);
        Assert.Equal(AutonomyReviewError.Conflict, conflicting.Error);
        Assert.NotNull(conflicting.Review);
        Assert.Equal(WorkItemStatus.Done, Assert.Single(conflicting.Review!.Features).TaskStatus);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
    }

    [Fact]
    public async Task Approve_WhenTheDefaultBranchIsMain_IsAConflictAndNoPathMergesMain()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == scenario.Project.Id);
            project.DefaultBranch = "main";
            await db.SaveChangesAsync();
        }

        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);
        var view = await service.GetAsync(scenario.Session.Id);
        Assert.NotNull(view);
        Assert.False(view!.CanMergeToDefaultBranch);
        Assert.Equal("main", view.DefaultBranch);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);

        Assert.False(outcome.Succeeded);
        Assert.Equal(AutonomyReviewError.Conflict, outcome.Error);
        Assert.Contains("never merges main", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(outcome.Review);
        Assert.Equal(WorkItemStatus.Review, Assert.Single(outcome.Review!.Features).TaskStatus);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row =>
                    row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));
        }

        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            ToyRepoFixture.BaseBranch,
            repo.RunGit("rev-parse", "--abbrev-ref", "HEAD").StandardOutput.Trim());
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/main").Succeeded,
            "The refused approve must not create main.");
        Assert.False(File.Exists(Path.Combine(repo.Path, feature.FileName)));
        Assert.True(Directory.Exists(feature.Handle.Path));
    }

    [Fact]
    public async Task Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);
        const string note = "The visual evidence does not match this feature.";

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Reject,
            note);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(outcome.Review);
        var decided = Assert.Single(outcome.Review!.Features);
        Assert.Equal(WorkItemStatus.Blocked, decided.TaskStatus);
        Assert.NotNull(decided.Decision);
        Assert.Equal(AutonomyDecisionKind.Reject, decided.Decision!.Decision);
        Assert.Equal(note, decided.Decision.Note);
        Assert.False(decided.Decision.Merged);
        Assert.False(decided.Decision.Requeued);
        Assert.Equal(WorkItemStatus.Blocked, decided.Decision.TaskStatusAfter);
        Assert.False(decided.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.HumanBlocked, task.StopReason);
        Assert.Contains(note, task.StopDetail);

        var autonomyDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, autonomyDecision.Status);
        var payload = ReviewJson.Deserialize<AutonomyReviewDecisionPayload>(autonomyDecision.PayloadJson)!;
        Assert.Equal(AutonomyDecisionKind.Reject, payload.Decision);
        Assert.Equal(ReviewActors.Human, payload.Actor);
        Assert.Equal(note, payload.Note);
        Assert.False(payload.Merged);
        Assert.Equal(WorkItemStatus.Blocked, payload.TaskStatusAfter);

        // Reject never merges: the default branch and the kept branch are unchanged.
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(feature.Handle.Path));
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{feature.Handle.Branch}").Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, feature.FileName)));
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        // A repeated reject is idempotent; a different decision is a typed conflict.
        var repeated = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Reject,
            "a different note is ignored on a repeat");
        Assert.True(repeated.Succeeded, repeated.Message);
        Assert.Contains("already applied", repeated.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));
        Assert.Equal(
            WorkItemStatus.Blocked,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id)).Status);

        var conflicting = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);
        Assert.False(conflicting.Succeeded);
        Assert.Equal(AutonomyReviewError.Conflict, conflicting.Error);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
    }

    [Fact]
    public async Task RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var clock = new ManualTimeProvider(ClockNow);
        var options = new SupervisorOptions
        {
            RetryBackoffSeconds = 30,
            ReviewerRoleName = "Reviewer"
        };
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario, options: options);
        const string note = "Add the regression test for the empty state.";

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.RequestChanges,
            note);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(outcome.Review);
        var decided = Assert.Single(outcome.Review!.Features);
        Assert.Equal(WorkItemStatus.Ready, decided.TaskStatus);
        Assert.NotNull(decided.Decision);
        Assert.Equal(AutonomyDecisionKind.RequestChanges, decided.Decision!.Decision);
        Assert.Equal(note, decided.Decision.Note);
        Assert.True(decided.Decision.Requeued);
        Assert.Equal(WorkItemStatus.Ready, decided.Decision.TaskStatusAfter);
        Assert.False(decided.Decision.Merged);
        Assert.False(decided.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(clock.GetUtcNow().AddSeconds(30), task.AvailableAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);
        Assert.Equal(1, task.Attempts);
        Assert.Equal(1, task.AgentAttempts);
        Assert.Contains(note, task.StopDetail);

        var reviewDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var reviewPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(reviewDecision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.Reject, reviewPayload.Decision);
        Assert.Equal(ReviewActors.Human, reviewPayload.Actor);
        Assert.Equal(note, reviewPayload.Feedback);
        Assert.False(reviewPayload.Merged);
        Assert.Equal(feature.Handle.Branch, reviewPayload.BranchName);
        Assert.Equal(feature.CommitSha, reviewPayload.CommitSha);

        var autonomyDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind);
        var autonomyPayload = ReviewJson.Deserialize<AutonomyReviewDecisionPayload>(autonomyDecision.PayloadJson)!;
        Assert.Equal(AutonomyDecisionKind.RequestChanges, autonomyPayload.Decision);
        Assert.Equal(note, autonomyPayload.Note);
        Assert.True(autonomyPayload.Requeued);
        Assert.Equal(WorkItemStatus.Ready, autonomyPayload.TaskStatusAfter);
        // The branch and worktree survive; nothing was merged.
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(feature.Handle.Path));
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{feature.Handle.Branch}").Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, feature.FileName)));

        // A repeated request changes is idempotent.
        var repeated = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.RequestChanges,
            "ignored repeat");
        Assert.True(repeated.Succeeded, repeated.Message);
        Assert.Contains("already applied", repeated.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));

        // The same task is claimable again after the backoff, not a new task or attempt counter.
        clock.Advance(TimeSpan.FromSeconds(31));
        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "autonomy-retry-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(feature.Task.Id, claim!.Task.Id);
        Assert.Equal(2, claim.Attempt);
    }

    [Theory]
    [InlineData(AutonomySessionStatus.Completed, AutonomyStopReason.EndTimeReached)]
    [InlineData(AutonomySessionStatus.Cancelled, AutonomyStopReason.StoppedByHuman)]
    [InlineData(AutonomySessionStatus.Failed, AutonomyStopReason.RepeatedFailure)]
    public async Task RequestChanges_WhenTheSessionEnded_IsATypedConflictAndTheTaskCannotBeClaimed(
        AutonomySessionStatus sessionStatus,
        AutonomyStopReason stopReason)
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var endedAt = new DateTimeOffset(2026, 12, 1, 9, 25, 0, TimeSpan.Zero);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.SingleAsync(row => row.Id == scenario.Session.Id);
            session.Status = sessionStatus;
            session.StopReason = stopReason;
            session.EndedAt = endedAt;
            session.Error = "the persisted end reason";
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.RequestChanges,
            "Send this back after the session ended.");

        Assert.False(outcome.Succeeded);
        Assert.Equal(AutonomyReviewError.SessionEnded, outcome.Error);
        Assert.Contains("session", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nothing was changed", outcome.Message, StringComparison.Ordinal);
        Assert.NotNull(outcome.Review);
        var unchanged = Assert.Single(outcome.Review!.Features);
        Assert.Equal(WorkItemStatus.Review, unchanged.TaskStatus);
        Assert.True(unchanged.CanDecide);
        Assert.False(unchanged.CanRequestChanges);
        Assert.Null(unchanged.Decision);

        await using (var db = Database.CreateDbContext())
        {
            // The feature never returned to Ready and no decision or review marker was written.
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Equal(1, task.Attempts);
            Assert.Equal(1, task.AgentAttempts);
            Assert.Null(task.StopReason);
            Assert.Null(task.StopDetail);
            Assert.False(await db.Approvals.AnyAsync(row =>
                row.RunId == feature.Run.Id &&
                (row.Kind == ReviewSchema.DecisionKind ||
                 row.Kind == AutonomyReviewSchema.DecisionKind)));

            // The terminal session row is the audit record and was not rewritten by the refusal.
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == scenario.Session.Id);
            Assert.Equal(sessionStatus, session.Status);
            Assert.Equal(stopReason, session.StopReason);
            Assert.Equal(endedAt, session.EndedAt);
            Assert.Equal("the persisted end reason", session.Error);
            Assert.Equal(scenario.Session.Summary, session.Summary);
        }

        // A Review task is never claimable; the refusal did not create a Ready row either.
        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        Assert.Null(await queue.TryClaimAsync(
            scenario.Project.Id,
            "ended-session-worker",
            TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task RequestChanges_WhenTheSessionIsRunning_StillRequeuesTheSameTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.SingleAsync(row => row.Id == scenario.Session.Id);
            session.Status = AutonomySessionStatus.Running;
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.RequestChanges,
            "Keep the session envelope and try again.");

        Assert.True(outcome.Succeeded, outcome.Message);
        var decided = Assert.Single(outcome.Review!.Features);
        Assert.Equal(WorkItemStatus.Ready, decided.TaskStatus);
        Assert.True(decided.Decision!.Requeued);
        Assert.Equal(AutonomyDecisionKind.RequestChanges, decided.Decision.Decision);
        Assert.True(decided.CanRequestChanges);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(1, await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));
            Assert.Equal(1, await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));
            Assert.Equal(
                AutonomySessionStatus.Running,
                (await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == scenario.Session.Id)).Status);
        }
    }

    [Fact]
    public async Task CoordinatorReject_WhenTheSessionEnded_IsTypedAndNeverRequeuesTheFeature()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.SingleAsync(row => row.Id == scenario.Session.Id);
            session.Status = AutonomySessionStatus.Cancelled;
            session.StopReason = AutonomyStopReason.StoppedByHuman;
            session.EndedAt = ClockNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        // This is the reviewer-reject/request-changes path the review policy uses. It must refuse
        // before the decision claim or any Review -> Ready write.
        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(Database, clock);
        var outcome = await coordinator.DecideAsync(
            feature.Run.Id,
            ReviewDecisionKind.Reject,
            ReviewActors.Human,
            "Return this after the session was stopped.");

        Assert.False(outcome.Succeeded);
        Assert.Equal(ReviewDecisionFailure.SessionEnded, outcome.Failure);
        Assert.False(outcome.Applied);
        Assert.Contains("Autonomy session", outcome.Message, StringComparison.Ordinal);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id);
            Assert.Equal(WorkItemStatus.Review, task.Status);
            Assert.Null(task.DecisionClaimToken);
            Assert.Null(task.DecisionClaimUntil);
            Assert.False(await db.Approvals.AnyAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == ReviewSchema.DecisionKind));
            Assert.Equal(
                AutonomySessionStatus.Cancelled,
                (await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == scenario.Session.Id)).Status);
        }
    }

    [Fact]
    public async Task Decide_WhenANewerRunExists_IsAConflictAndNeverMergesTheStaleRun()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = feature.Task.Id,
                AgentInstanceId = scenario.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 2,
                WorktreePath = feature.Handle.Path,
                BranchName = feature.Handle.Branch,
                CommitSha = feature.CommitSha,
                StartedAt = ClockNow.AddMinutes(2),
                EndedAt = ClockNow.AddMinutes(3)
            });
            await db.SaveChangesAsync();
        }

        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var view = await service.GetAsync(scenario.Session.Id);
        Assert.NotNull(view);
        Assert.False(Assert.Single(view!.Features).CanDecide);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);

        Assert.False(outcome.Succeeded);
        Assert.Equal(AutonomyReviewError.Conflict, outcome.Error);
        Assert.Contains("newer run", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            0,
            await verify.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id &&
                (row.Kind == ReviewSchema.DecisionKind || row.Kind == AutonomyReviewSchema.DecisionKind)));
    }

    [Fact]
    public async Task Decide_WhenTheReviewerDidNotApprove_IsNotEligible()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            features: 1,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "The regression test is missing.");
        var feature = scenario.Features[0];
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        var view = await service.GetAsync(scenario.Session.Id);
        Assert.NotNull(view);
        var read = Assert.Single(view!.Features);
        Assert.False(read.CanDecide);
        Assert.Equal(AutonomyFeatureRisk.High, read.Risk);
        Assert.Null(read.RecommendedDecision);

        var outcome = await service.DecideAsync(
            scenario.Session.Id,
            feature.Task.Id,
            feature.Run.Id,
            AutonomyDecisionKind.Approve);

        Assert.False(outcome.Succeeded);
        Assert.Equal(AutonomyReviewError.Conflict, outcome.Error);
        Assert.Contains("reviewer-approved", outcome.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.Kind == ReviewSchema.DecisionKind || row.Kind == AutonomyReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task RejectAndRequestChanges_WithoutANote_AreValidationAndChangeNothing()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, scenario);

        foreach (var decision in new[]
        {
            AutonomyDecisionKind.Reject,
            AutonomyDecisionKind.RequestChanges
        })
        {
            var outcome = await service.DecideAsync(
                scenario.Session.Id,
                feature.Task.Id,
                feature.Run.Id,
                decision,
                "   ");
            Assert.False(outcome.Succeeded);
            Assert.Equal(AutonomyReviewError.Validation, outcome.Error);
            Assert.Contains("needs a note", outcome.Message, StringComparison.OrdinalIgnoreCase);
        }

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));
        Assert.True(Directory.Exists(feature.Handle.Path));
    }

    [Fact]
    public async Task RunReviewSurface_RefusesAnAutonomyFeatureAndPointsToTheSessionPage()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var feature = scenario.Features[0];
        var clock = new ManualTimeProvider(ClockNow);
        var reviewService = ReviewScenarioFactory.CreateService(Database, clock);
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var result = await reviewService.DecideAsync(
            feature.Run.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);

        Assert.False(result.Succeeded);
        Assert.Equal(ReviewDecisionError.Conflict, result.Error);
        Assert.Contains($"/autonomy/sessions/{scenario.Session.Id}", result.Message);

        var detail = await new RunQueryService(Database.CreateFactory()).GetAsync(feature.Run.Id);
        Assert.NotNull(detail);
        Assert.Equal(scenario.Session.Id, detail!.AutonomySessionId);
        Assert.False(detail.CanDecide);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(feature.Handle.Path));

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == feature.Run.Id &&
                (row.Kind == ReviewSchema.DecisionKind || row.Kind == AutonomyReviewSchema.DecisionKind)));
    }

    [Fact]
    public async Task Decide_ForAFeatureFromAnotherSession_IsTaskNotFound()
    {
        using var repo = new ToyRepoFixture();
        var first = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var second = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var clock = new ManualTimeProvider(ClockNow);
        var service = AutonomyReviewScenarioFactory.CreateService(Database, clock, first);

        var outcome = await service.DecideAsync(
            first.Session.Id,
            second.Features[0].Task.Id,
            second.Features[0].Run.Id,
            AutonomyDecisionKind.Approve);

        Assert.False(outcome.Succeeded);
        Assert.Equal(AutonomyReviewError.TaskNotFound, outcome.Error);
        Assert.Equal(
            AutonomyReviewError.SessionNotFound,
            (await service.DecideAsync(
                Guid.NewGuid(),
                first.Features[0].Task.Id,
                first.Features[0].Run.Id,
                AutonomyDecisionKind.Approve)).Error);
    }
}
