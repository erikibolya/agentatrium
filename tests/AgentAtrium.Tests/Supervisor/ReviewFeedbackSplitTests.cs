using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The feedback-aware reviewer retry: a new signature is progress, the same signature is a stall,
/// and a stalled task is split into one Orchestrator remediation goal or blocked with a typed reason
/// when a split is unsafe. The old reviewer retry/block tests continue to cover the un-stalled path.
/// </summary>
[Collection(DatabaseCollectionB.Name)]
public sealed class ReviewFeedbackSplitTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string ChangeFile = ReviewScenarioFactory.ChangeFile;
    private static readonly DateTimeOffset ClockNow = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SameFeedbackTwice_SplitsIntoOneOrchestratorGoalAndStopsTheOriginal()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing regression test.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing regression test.",
            reviewerSummary: "The change still misses the regression test.",
            reviewerFindings: findings,
            withOrchestrator: true);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The change still misses the regression test.",
            findings);

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackSplit, task.StopReason);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.ClaimedAgentId);
        Assert.Contains("split into smaller work", task.StopDetail, StringComparison.OrdinalIgnoreCase);

        var goal = await db.TaskItems.AsNoTracking().SingleAsync(row =>
            row.ProjectId == scenario.Project.Id &&
            row.Id != scenario.Task.Id &&
            row.Title.StartsWith("Split:"));
        Assert.Equal(WorkItemStatus.Ready, goal.Status);
        Assert.Equal(scenario.Orchestrator!.Id, goal.RoleId);
        Assert.Null(goal.ParentTaskId);
        Assert.Equal(0, goal.Attempts);
        Assert.Equal(0, goal.AgentAttempts);
        Assert.Contains(scenario.Task.Title, goal.Description, StringComparison.Ordinal);
        Assert.Contains(scenario.Task.AcceptanceCriteria, goal.Description, StringComparison.Ordinal);
        Assert.Contains("Add the missing regression test.", goal.Description, StringComparison.Ordinal);
        Assert.Contains(scenario.Handle.Branch, goal.Description, StringComparison.Ordinal);
        Assert.Contains(scenario.Handle.Path, goal.Description, StringComparison.Ordinal);
        Assert.Contains(ReviewSplitMarker.Token, goal.Description, StringComparison.Ordinal);
        Assert.True(ReviewSplitMarker.TryParse(goal.Description, out var marker));
        Assert.Equal(scenario.Task.Id, marker.SourceTaskId);
        Assert.Equal(1, marker.Depth);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Equal(ReviewDecisionKind.Reject, payload.Decision);
        Assert.NotNull(payload.ReviewFeedbackSignature);
        Assert.Equal(ReviewFeedbackSignature.Length, payload.ReviewFeedbackSignature!.Length);
        Assert.Equal(2, payload.ReviewFeedbackRepeat);
        Assert.Equal(1, payload.ReviewFeedbackDistinct);
        Assert.Equal(goal.Id, payload.SplitGoalTaskId);
        Assert.Equal(ReviewFeedbackPolicy.ReasonSameSignature, payload.SplitReason);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => new { row.Type, row.PayloadJson })
            .ToListAsync();
        Assert.DoesNotContain(events, row => row.Type == "review.auto_retry");
        var split = Assert.Single(events, row => row.Type == ReviewDecisionCoordinator.SplitEventType);
        using (var splitPayload = JsonDocument.Parse(split.PayloadJson))
        {
            Assert.Equal("goal_created", splitPayload.RootElement.GetProperty("stage").GetString());
            Assert.Equal(scenario.Task.Id, splitPayload.RootElement.GetProperty("sourceTaskId").GetGuid());
            Assert.Equal(goal.Id, splitPayload.RootElement.GetProperty("goalTaskId").GetGuid());
            Assert.Equal(payload.ReviewFeedbackSignature, splitPayload.RootElement.GetProperty("reviewFeedbackSignature").GetString());
        }

        Assert.Contains(events, row => row.Type == ReviewDecisionCoordinator.TransitionedEventType &&
            row.PayloadJson.Contains("review.split", StringComparison.Ordinal));
        Assert.True(Directory.Exists(scenario.Handle.Path), "A split must keep the original worktree.");

        // A repeat of the same gate result is an idempotent no-op: no second goal and no second
        // decision. The original is blocked, so it is not claimable while the goal plans the split.
        var goalCount = await db.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id);
        var repeat = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));
        Assert.True(repeat.Succeeded, repeat.Message);
        Assert.Equal(goalCount, await db.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id));
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task ChangedFeedback_RetriesWithTheNewSignatureInsteadOfSplitting()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing null guard.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 1,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing null guard.",
            reviewerSummary: "The null guard is still missing.",
            reviewerFindings: findings);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The regression test is still missing.",
            Findings("Add the missing regression test."));

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing null guard.", "The null guard is still missing."));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);
        Assert.Equal(1, await db.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id));

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.NotNull(payload.ReviewFeedbackSignature);
        Assert.Equal(1, payload.ReviewFeedbackRepeat);
        Assert.Equal(2, payload.ReviewFeedbackDistinct);
        Assert.Null(payload.SplitGoalTaskId);
        Assert.Null(payload.SplitReason);
        Assert.Contains(
            await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == scenario.Run.Id)
                .Select(row => row.Type)
                .ToListAsync(),
            type => type == "review.auto_retry");
        Assert.True(Directory.Exists(scenario.Handle.Path), "A changed-feedback retry keeps the worktree.");
    }

    [Fact]
    public async Task TwoDistinctRejectionsAutoRetryThenARepeatedSignatureSplitsOrBlocks()
    {
        using var repo = new ToyRepoFixture();
        var firstFindings = Findings("Add the missing regression test.");
        var secondFindings = Findings("Reject an empty queue before claiming the next task.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 1,
            agentAttempts: 1,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: firstFindings[0].Message,
            reviewerSummary: "The regression test is still missing.",
            reviewerFindings: firstFindings,
            withOrchestrator: true);
        // A rejecting reviewer may return structured findings with no separate free-text feedback
        // or summary. The first retry must still carry those findings as the persisted retry
        // guidance instead of collapsing to the generic "without feedback" detail.
        await using (var seedDb = Database.CreateDbContext())
        {
            var reviewApproval = await seedDb.Approvals.SingleAsync(row => row.Id == scenario.ReviewApproval.Id);
            var seededPayload = ReviewJson.Deserialize<ReviewApprovalPayload>(reviewApproval.PayloadJson)! with
            {
                Summary = null!,
                Feedback = null!,
                Findings = firstFindings
            };
            reviewApproval.PayloadJson = ReviewJson.Serialize(seededPayload);
            await seedDb.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });

        // First distinct signature: new feedback is progress, so the task returns to Ready.
        var first = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(firstFindings, firstFindings[0].Message, "The regression test is still missing."));
        Assert.True(first.Succeeded, first.Message);
        Assert.True(first.Applied);
        await AssertAutoRetriedAsync(scenario.Task.Id, scenario.Run.Id, expectedDistinct: 1, expectedRepeat: 1);
        await using (var detailDb = Database.CreateDbContext())
        {
            var retried = await detailDb.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Contains(firstFindings[0].Message, retried.StopDetail, StringComparison.Ordinal);
        }

        // Second distinct signature: also progress, another automatic retry instead of a split.
        var secondRunId = await PrepareNextRejectedReviewAsync(
            scenario,
            clock,
            secondFindings,
            "The empty queue is handled in the wrong place.");
        var second = await coordinator.ApplyGateResultAsync(
            secondRunId,
            scenario.Task.Id,
            Rejection(secondFindings, secondFindings[0].Message, "The empty queue is handled in the wrong place."));
        Assert.True(second.Succeeded, second.Message);
        Assert.True(second.Applied);
        await AssertAutoRetriedAsync(scenario.Task.Id, secondRunId, expectedDistinct: 2, expectedRepeat: 1);

        // The same signature again with no progress is a stall: the supervisor splits or blocks
        // instead of requeueing the same requirement blindly.
        var thirdRunId = await PrepareNextRejectedReviewAsync(
            scenario,
            clock,
            secondFindings,
            "The empty queue is handled in the wrong place.");
        var third = await coordinator.ApplyGateResultAsync(
            thirdRunId,
            scenario.Task.Id,
            Rejection(secondFindings, secondFindings[0].Message, "The empty queue is handled in the wrong place."));
        Assert.True(third.Succeeded, third.Message);
        Assert.True(third.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackSplit, task.StopReason);
        Assert.Equal(3, task.AgentAttempts);
        Assert.Equal(3, task.MaxAttempts);

        var goal = await db.TaskItems.AsNoTracking().SingleAsync(row =>
            row.ProjectId == scenario.Project.Id &&
            row.Id != scenario.Task.Id &&
            row.Title.StartsWith("Split:"));
        Assert.Equal(WorkItemStatus.Ready, goal.Status);
        Assert.Contains(secondFindings[0].Message, goal.Description, StringComparison.Ordinal);

        var thirdDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == thirdRunId && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(thirdDecision.PayloadJson)!;
        Assert.Equal(2, payload.ReviewFeedbackRepeat);
        Assert.Equal(2, payload.ReviewFeedbackDistinct);
        Assert.Equal(ReviewFeedbackPolicy.ReasonSameSignature, payload.SplitReason);
        Assert.Equal(goal.Id, payload.SplitGoalTaskId);

        var thirdEvents = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == thirdRunId)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.DoesNotContain("review.auto_retry", thirdEvents);
        Assert.Contains(ReviewDecisionCoordinator.SplitEventType, thirdEvents);
    }

    private async Task AssertAutoRetriedAsync(
        Guid taskId,
        Guid runId,
        int expectedDistinct,
        int expectedRepeat)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == runId && row.Kind == ReviewSchema.DecisionKind);
        Assert.Equal(ApprovalStatus.Rejected, decision.Status);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewActors.Supervisor, payload.Actor);
        Assert.Equal(expectedRepeat, payload.ReviewFeedbackRepeat);
        Assert.Equal(expectedDistinct, payload.ReviewFeedbackDistinct);
        Assert.Null(payload.SplitGoalTaskId);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == runId)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains("review.auto_retry", events);
        Assert.DoesNotContain(ReviewDecisionCoordinator.SplitEventType, events);
    }

    private async Task<Guid> PrepareNextRejectedReviewAsync(
        ReviewScenario scenario,
        ManualTimeProvider clock,
        IReadOnlyList<ReviewFinding> findings,
        string summary)
    {
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "feedback-chain-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(scenario.Task.Id, claim!.TaskId);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = scenario.Agent.Id,
            OpenCodeSessionId = "ses_feedback_chain_" + Guid.NewGuid().ToString("N"),
            Status = RunStatus.Succeeded,
            Attempt = claim.Attempt,
            WorktreePath = scenario.Handle.Path,
            BranchName = scenario.Handle.Branch,
            CommitSha = scenario.CommitSha,
            StartedAt = clock.GetUtcNow().AddMinutes(-2),
            EndedAt = clock.GetUtcNow().AddMinutes(-1),
            CostUsd = 0.01m,
            Tokens = 100,
            Summary = "A reviewed change was committed."
        };
        var reviewerPayload = new ReviewApprovalPayload
        {
            TaskId = task.Id,
            RunId = run.Id,
            Attempt = run.Attempt,
            Verdict = ReviewVerdict.Reject,
            Summary = summary,
            Findings = findings,
            Feedback = findings[0].Message,
            CommitSha = scenario.CommitSha,
            BranchName = scenario.Handle.Branch,
            WorktreePath = scenario.Handle.Path,
            CreatedAt = clock.GetUtcNow().AddMinutes(-1)
        };
        db.Runs.Add(run);
        db.Approvals.Add(new Approval
        {
            RunId = run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(reviewerPayload),
            Status = ApprovalStatus.Rejected,
            CreatedAt = clock.GetUtcNow().AddMinutes(-1),
            DecidedAt = clock.GetUtcNow().AddMinutes(-1)
        });
        task.Status = WorkItemStatus.Review;
        task.LeaseOwner = null;
        task.LeaseUntil = null;
        task.StartedAt = clock.GetUtcNow().AddMinutes(-1);
        await db.SaveChangesAsync();
        return run.Id;
    }

    [Fact]
    public async Task SameFeedbackWithoutAnOrchestrator_BlocksWithTheTypedStalledReasonAndDoesNotLoop()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing regression test.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing regression test.",
            reviewerSummary: "The change still misses the regression test.",
            reviewerFindings: findings,
            withOrchestrator: false);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The change still misses the regression test.",
            findings);

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackStalled, task.StopReason);
        Assert.Contains("no eligible Orchestrator", task.StopDetail, StringComparison.Ordinal);
        Assert.Equal(1, await db.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id));

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal("ReviewFeedbackStalled", payload.ErrorCode);
        Assert.Null(payload.SplitGoalTaskId);
        Assert.Equal(2, payload.ReviewFeedbackRepeat);

        var events = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == scenario.Run.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains(ReviewDecisionCoordinator.FeedbackStalledEventType, events);
        Assert.DoesNotContain(ReviewDecisionCoordinator.SplitEventType, events);

        // The blocked task is not claimable and the policy is idempotent: another tick cannot
        // create a goal or a second decision.
        var repeat = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));
        Assert.True(repeat.Succeeded, repeat.Message);
        Assert.Equal(1, await db.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id));
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task SplitGoalAtTheDepthLimit_BlocksInsteadOfCreatingAnInfiniteChain()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing regression test.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing regression test.",
            reviewerSummary: "The change still misses the regression test.",
            reviewerFindings: findings,
            withOrchestrator: true);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The change still misses the regression test.",
            findings);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.Description += "\n" + ReviewSplitMarker.Build(scenario.Task.Id, 1, "previous-signature");
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions
            {
                RetryBackoffSeconds = 0,
                ReviewerRoleName = "Reviewer",
                ReviewFeedbackMaxSplitDepth = 1
            });

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var verify = Database.CreateDbContext();
        var blocked = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackStalled, blocked.StopReason);
        Assert.Contains("split depth limit 1", blocked.StopDetail, StringComparison.Ordinal);
        Assert.Equal(
            1,
            await verify.TaskItems.CountAsync(row => row.ProjectId == scenario.Project.Id));
    }

    [Fact]
    public async Task TwoIndependentBlockers_SplitOnTheFirstFeedbackWithoutARetry()
    {
        using var repo = new ToyRepoFixture();
        var findings = new[]
        {
            new ReviewFinding("src/Parser.cs", 12, ReviewFindingSeverity.Blocker, "Null dereference in token parsing."),
            new ReviewFinding("src/Queue.cs", 44, ReviewFindingSeverity.Blocker, "A claimed lease can be overwritten.")
        };
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 1,
            agentAttempts: 1,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Two independent blockers remain.",
            reviewerSummary: "The parser and the queue are both unsafe.",
            reviewerFindings: findings,
            withOrchestrator: true);

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });

        var result = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Two independent blockers remain.", "The parser and the queue are both unsafe."));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Applied);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackSplit, task.StopReason);

        var goal = await db.TaskItems.AsNoTracking().SingleAsync(row =>
            row.ProjectId == scenario.Project.Id && row.Title.StartsWith("Split:"));
        Assert.Contains("src/Parser.cs", goal.Description, StringComparison.Ordinal);
        Assert.Contains("src/Queue.cs", goal.Description, StringComparison.Ordinal);

        var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
        Assert.Equal(ReviewFeedbackPolicy.ReasonMultipleBlockers, payload.SplitReason);
        Assert.Equal(1, payload.ReviewFeedbackRepeat);
        Assert.Equal(goal.Id, payload.SplitGoalTaskId);
    }

    [Fact]
    public async Task SplitGoalDelegation_CreatesReadyChildrenAndTheSplitChildrenEvent()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing regression test.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing regression test.",
            reviewerSummary: "The change still misses the regression test.",
            reviewerFindings: findings,
            withOrchestrator: true);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The change still misses the regression test.",
            findings);

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });
        var split = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));
        Assert.True(split.Succeeded, split.Message);

        await using (var db = Database.CreateDbContext())
        {
            var goal = await db.TaskItems.AsNoTracking().SingleAsync(row =>
                row.ProjectId == scenario.Project.Id && row.Title.StartsWith("Split:"));
            Assert.Equal(scenario.Run.BranchName, goal.BaseBranch);
            Assert.Equal(scenario.Run.CommitSha, goal.BaseCommit);

            var factory = Database.CreateFactory();
            var queue = new DapperTaskQueue(factory, clock);
            var claim = await queue.TryClaimAsync(
                scenario.Project.Id,
                "split-worker",
                TimeSpan.FromMinutes(1));
            Assert.NotNull(claim);
            Assert.Equal(goal.Id, claim!.TaskId);

            var run = new Run
            {
                TaskId = goal.Id,
                AgentInstanceId = scenario.OrchestratorAgent!.Id,
                OpenCodeSessionId = "ses_split_" + Guid.NewGuid().ToString("N"),
                Status = RunStatus.Succeeded,
                Attempt = claim.Attempt,
                WorktreePath = scenario.Handle.Path,
                BranchName = scenario.Handle.Branch,
                Summary = "The split can be two independent tasks.",
                StartedAt = clock.GetUtcNow().AddMinutes(-2),
                EndedAt = clock.GetUtcNow().AddMinutes(-1),
                CostUsd = 0.03m
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();

            var lifecycle = new RunLifecycle(
                factory,
                queue,
                new AgentAtrium.Infrastructure.Data.RunEventStore(factory, clock),
                Options.Create(new SupervisorOptions
                {
                    WorkerId = "split-worker",
                    LeaseSeconds = 300,
                    RetryBackoffSeconds = 0
                }),
                clock,
                NullLogger<RunLifecycle>.Instance);

            var result = await lifecycle.ApplyAsync(
                new AgentAtrium.Core.Runs.RunOutcome
                {
                    RunId = run.Id,
                    Status = RunStatus.Succeeded,
                    Summary = "The split can be two independent tasks.",
                    CompletesTask = true,
                    DelegatedTasks =
                    [
                        new AgentAtrium.Core.Delegation.DelegatedTaskSpec(
                            scenario.Programmer.Id,
                            scenario.Programmer.Name,
                            "Add the missing regression test",
                            "Write the regression test named by the reviewer.",
                            "The regression test covers the reviewed change.",
                            2,
                            3),
                        new AgentAtrium.Core.Delegation.DelegatedTaskSpec(
                            scenario.Programmer.Id,
                            scenario.Programmer.Name,
                            "Keep the parser guard",
                            "Keep the null guard and cover it with a test.",
                            "The guard and its test are committed.",
                            2,
                            3)
                    ]
                },
                claim);

            Assert.Equal(RunLifecycleAction.Delegated, result.Action);

            var goalAfter = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == goal.Id);
            Assert.Equal(WorkItemStatus.Backlog, goalAfter.Status);

            var children = await db.TaskItems.AsNoTracking()
                .Where(row => row.ParentTaskId == goal.Id)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .ToListAsync();
            Assert.Equal(2, children.Count);
            Assert.All(children, child =>
            {
                Assert.Equal(WorkItemStatus.Ready, child.Status);
                Assert.Equal(goal.BaseBranch, child.BaseBranch);
                Assert.Equal(goal.BaseCommit, child.BaseCommit);
            });

            var splitEvents = await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == run.Id && row.Type == ReviewDecisionCoordinator.SplitEventType)
                .Select(row => row.PayloadJson)
                .ToListAsync();
            var childrenEvent = Assert.Single(splitEvents);
            using var payload = JsonDocument.Parse(childrenEvent);
            Assert.Equal("children_created", payload.RootElement.GetProperty("stage").GetString());
            Assert.Equal(scenario.Task.Id, payload.RootElement.GetProperty("sourceTaskId").GetGuid());
            Assert.Equal(goal.Id, payload.RootElement.GetProperty("goalTaskId").GetGuid());
            var childIds = payload.RootElement.GetProperty("childTaskIds")
                .EnumerateArray()
                .Select(element => element.GetGuid())
                .ToArray();
            Assert.Equal(children.Select(child => child.Id).OrderBy(id => id), childIds.OrderBy(id => id));
        }
    }

    [Fact]
    public async Task OrchestratorPlanFailure_OnTheSplitGoal_BlocksWithTheStalledReasonAndCreatesNoChildren()
    {
        using var repo = new ToyRepoFixture();
        var findings = Findings("Add the missing regression test.");
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            attempts: 2,
            agentAttempts: 2,
            maxAttempts: 3,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "Add the missing regression test.",
            reviewerSummary: "The change still misses the regression test.",
            reviewerFindings: findings,
            withOrchestrator: true);
        await ReviewScenarioFactory.AddPriorReviewDecisionAsync(
            Database,
            scenario,
            "Add the missing regression test.",
            "The change still misses the regression test.",
            findings);

        var clock = new ManualTimeProvider(ClockNow);
        var coordinator = ReviewScenarioFactory.CreateCoordinator(
            Database,
            clock,
            options: new SupervisorOptions { RetryBackoffSeconds = 0, ReviewerRoleName = "Reviewer" });
        var split = await coordinator.ApplyGateResultAsync(
            scenario.Run.Id,
            scenario.Task.Id,
            Rejection(findings, "Add the missing regression test.", "The change still misses the regression test."));
        Assert.True(split.Succeeded, split.Message);

        await using var db = Database.CreateDbContext();
        var goal = await db.TaskItems.AsNoTracking().SingleAsync(row =>
            row.ProjectId == scenario.Project.Id && row.Title.StartsWith("Split:"));

        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, clock);
        var claim = await queue.TryClaimAsync(
            scenario.Project.Id,
            "split-worker",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(goal.Id, claim!.TaskId);

        var run = new Run
        {
            TaskId = goal.Id,
            AgentInstanceId = scenario.OrchestratorAgent!.Id,
            OpenCodeSessionId = "ses_split_failed_" + Guid.NewGuid().ToString("N"),
            Status = RunStatus.Failed,
            FailureReason = RunFailureReason.DelegationPlanInvalid.ToString(),
            Feedback = "The orchestrator returned an invalid plan.",
            Attempt = claim.Attempt,
            StartedAt = clock.GetUtcNow().AddMinutes(-2),
            EndedAt = clock.GetUtcNow().AddMinutes(-1)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var lifecycle = new RunLifecycle(
            factory,
            queue,
            new AgentAtrium.Infrastructure.Data.RunEventStore(factory, clock),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "split-worker",
                LeaseSeconds = 300,
                RetryBackoffSeconds = 0
            }),
            clock,
            NullLogger<RunLifecycle>.Instance);

        var result = await lifecycle.ApplyAsync(
            new AgentAtrium.Core.Runs.RunOutcome
            {
                RunId = run.Id,
                Status = RunStatus.Failed,
                FailureReason = RunFailureReason.DelegationPlanInvalid,
                Feedback = "The orchestrator returned an invalid plan."
            },
            claim);

        Assert.Equal(RunLifecycleAction.Blocked, result.Action);
        Assert.Equal(TaskStopReason.ReviewFeedbackStalled, result.StopReason);

        var blockedGoal = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == goal.Id);
        Assert.Equal(WorkItemStatus.Blocked, blockedGoal.Status);
        Assert.Equal(TaskStopReason.ReviewFeedbackStalled, blockedGoal.StopReason);
        Assert.Contains("valid Orchestrator plan", blockedGoal.StopDetail, StringComparison.Ordinal);
        Assert.Equal(
            0,
            await db.TaskItems.CountAsync(row => row.ParentTaskId == goal.Id));
        Assert.Equal(
            TaskStopReason.ReviewFeedbackSplit,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).StopReason);
    }

    private static IReadOnlyList<ReviewFinding> Findings(string message) =>
    [
        new ReviewFinding(ChangeFile, 1, ReviewFindingSeverity.Major, message)
    ];

    private static ReviewGateResult Rejection(
        IReadOnlyList<ReviewFinding> findings,
        string feedback,
        string summary) =>
        new(
            ReviewGateOutcome.Rejected,
            null,
            new ReviewVerdictResult(
                ReviewVerdict.Reject,
                summary,
                findings,
                feedback),
            null,
            null,
            summary);
}
