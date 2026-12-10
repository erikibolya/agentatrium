using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The Needs Attention explanation is a real persisted read: it must identify each stop cause,
/// bound output, redact secrets, scope itself to the requested project and never expose another
/// project's run to a viewer without access.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskFailureExplanationServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task VerifyFailure_ReturnsTheCodeCauseWithExitCodeAndBoundedRedactedStderr()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.VerifyFailed,
            "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.");
        var run = await AddRunAsync(
            graph,
            RunStatus.Failed,
            nameof(RunFailureReason.VerifyFailed),
            verifyCommand: "dotnet test AgentAtrium.slnx",
            verifyExitCode: 1,
            verifyStdout: "Passed! - Failed: 0",
            verifyStderr: "fatal: token=supersecret\nFailed! - Failed: 1, Passed: 10");
        await AddEventAsync(run.Id, "verify.failed", "{\"exit\":1,\"token\":\"supersecret\"}", Now.AddMinutes(-4));
        await AddEventAsync(run.Id, "tool.read", "{\"path\":\"secret.txt\"}", Now.AddMinutes(-3));

        var lookup = await CreateService().GetAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);

        Assert.Equal(FailureExplanationStatus.Found, lookup.Status);
        var explanation = Assert.IsType<TaskFailureExplanation>(lookup.Explanation);
        Assert.Equal(FailureClassification.Code, explanation.Classification);
        Assert.Equal("verify_failed", explanation.Cause);
        Assert.Contains("exit 1", explanation.Summary, StringComparison.Ordinal);
        Assert.Contains("dotnet test AgentAtrium.slnx", explanation.Summary + string.Join(" ", explanation.EvidenceBullets), StringComparison.Ordinal);
        Assert.Contains(explanation.EvidenceBullets, line => line.Contains("[redacted]", StringComparison.Ordinal));
        Assert.DoesNotContain(explanation.EvidenceBullets, line => line.Contains("supersecret", StringComparison.Ordinal));
        Assert.DoesNotContain(explanation.RecentEvents, line => line.PayloadExcerpt.Contains("supersecret", StringComparison.Ordinal));
        Assert.DoesNotContain(explanation.RecentEvents, line => line.Type == "tool.read");
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.FixVerify);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.RetryWithGuidance);
        Assert.Equal(run.Id, explanation.LatestRun?.Id);
        Assert.Equal(0.4m, explanation.Budget.TotalTaskCostUsd);
    }

    [Fact]
    public async Task ReviewerRejection_ReturnsTheReviewFeedbackAndFindings()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.MaxAttempts,
            "Review rejected at attempt 3 of 3; the task is blocked and needs a human.");
        var run = await AddRunAsync(graph, RunStatus.Succeeded, failureReason: null);
        await AddReviewAsync(
            run.Id,
            graph.Task.Id,
            ReviewVerdict.Reject,
            summary: "The change is incomplete.",
            feedback: "Add the missing null check in the parser.",
            [new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference in token=supersecret")]);

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Review, explanation.Classification);
        Assert.Equal("review_rejected", explanation.Cause);
        Assert.Contains("missing null check", explanation.Summary, StringComparison.Ordinal);
        Assert.Contains(explanation.EvidenceBullets, line => line.Contains("src/Parser.cs:42", StringComparison.Ordinal));
        Assert.Contains(explanation.EvidenceBullets, line => line.Contains("[redacted]", StringComparison.Ordinal));
        Assert.DoesNotContain(explanation.EvidenceBullets, line => line.Contains("supersecret", StringComparison.Ordinal));
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.AddressReview);
    }

    [Fact]
    public async Task WrongBranchCheckout_ReturnsTheBranchDiagnosticAndRepairActions()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.ReviewCheckoutNotReady,
            "Autonomous review could not merge: the project checkout '/repo' is on 'feature', not the default branch 'dev'.");
        await AddRunAsync(graph, RunStatus.Succeeded, failureReason: null);

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Branch, explanation.Classification);
        Assert.Equal("branch_wrong_branch", explanation.Cause);
        Assert.Equal(FailureBranchState.WrongBranch, explanation.Branch.State);
        Assert.Contains("wrong branch", explanation.Summary, StringComparison.Ordinal);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.ResetWorktree);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.MergeCurrentBase);
    }

    [Fact]
    public async Task DirtyCheckout_ReturnsTheDirtyDiagnostic()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.ReviewCheckoutNotReady,
            "The project checkout '/repo' has uncommitted changes; the merge was not attempted.");
        await AddRunAsync(graph, RunStatus.Succeeded, failureReason: null);

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal("branch_dirty", explanation.Cause);
        Assert.Equal(FailureBranchState.Dirty, explanation.Branch.State);
        Assert.Contains("uncommitted", explanation.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_ReturnsTheTimeoutCause()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.Timeout, "Attempt 3 of 3 ended TimedOut.");
        await AddRunAsync(graph, RunStatus.TimedOut, nameof(RunFailureReason.Timeout));

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Timeout, explanation.Classification);
        Assert.Equal("timeout", explanation.Cause);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.SplitTimeout);
    }

    [Fact]
    public async Task BudgetStop_ReturnsTheBudgetCauseAndNeverAPlainRetry()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.BudgetExhausted, "The task budget is exhausted.");
        await AddRunAsync(graph, RunStatus.Failed, nameof(RunFailureReason.BudgetExhausted), costUsd: 2.4m);

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Budget, explanation.Classification);
        Assert.Equal("budget", explanation.Cause);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.RaiseBudget);
        Assert.DoesNotContain(explanation.NextSteps, step => step.Kind == FailureNextStepKind.Retry);
    }

    [Fact]
    public async Task RepeatedInfrastructureFailure_ReturnsTheInfrastructureCause()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.InfrastructureFailed,
            "The task is blocked after 3 of 3 infrastructure failures (Failed / Infrastructure).");
        await AddRunAsync(graph, RunStatus.Failed, nameof(RunFailureReason.Infrastructure));

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Infrastructure, explanation.Classification);
        Assert.Equal("infrastructure", explanation.Cause);
        Assert.True(explanation.IsInfrastructureFailure);
        Assert.False(explanation.IsCodeFailure);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.FixInfrastructure);
    }

    [Fact]
    public async Task MissingRunAndVerifyOutput_AreReportedHonestly()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts, "The attempt budget is exhausted.");

        var noRun = await GetExplanationAsync(graph);

        Assert.Equal("no_run", noRun.Cause);
        Assert.Equal(FailureClassification.Unknown, noRun.Classification);
        Assert.Null(noRun.LatestRun);
        Assert.Contains(noRun.EvidenceBullets, line => line.Contains("No run is recorded", StringComparison.Ordinal));

        var run = await AddRunAsync(
            graph,
            RunStatus.Failed,
            nameof(RunFailureReason.VerifyFailed),
            verifyCommand: "dotnet test AgentAtrium.slnx",
            verifyExitCode: 1);

        var noOutput = await GetExplanationAsync(graph);

        Assert.Equal("verify_failed", noOutput.Cause);
        Assert.Contains(noOutput.EvidenceBullets, line => line.Contains("No verify output was recorded.", StringComparison.Ordinal));
        Assert.DoesNotContain(noOutput.EvidenceBullets, line => line.Contains("stderr:", StringComparison.Ordinal));
        Assert.Equal(run.Id, noOutput.LatestRun?.Id);
    }

    [Fact]
    public async Task AnotherProjectsTask_IsNotFoundAndCarriesNoRun()
    {
        var first = await SeedGraphAsync();
        var second = await SeedGraphAsync();
        await BlockTaskAsync(second.Task.Id, TaskStopReason.VerifyFailed, "Blocked elsewhere.");
        await AddRunAsync(second, RunStatus.Failed, nameof(RunFailureReason.VerifyFailed));

        var lookup = await CreateService().GetAsync(
            second.Task.Id,
            first.Project.Id,
            FailureViewer.LocalAdmin);

        Assert.Equal(FailureExplanationStatus.NotFound, lookup.Status);
        Assert.Null(lookup.Explanation);
    }

    [Fact]
    public async Task ViewerWithoutTheProject_IsForbiddenAndCarriesNoRun()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed, "Blocked.");
        await AddRunAsync(graph, RunStatus.Failed, nameof(RunFailureReason.VerifyFailed));

        var lookup = await CreateService().GetAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.ForProjects(Guid.NewGuid()));

        Assert.Equal(FailureExplanationStatus.Forbidden, lookup.Status);
        Assert.Null(lookup.Explanation);
    }

    [Fact]
    public async Task AdminAndGrantedProjectViewers_CanReadTheExplanation()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed, "Blocked.");
        await AddRunAsync(graph, RunStatus.Failed, nameof(RunFailureReason.VerifyFailed));

        var admin = await CreateService().GetAsync(graph.Task.Id, graph.Project.Id, FailureViewer.LocalAdmin);
        var member = await CreateService().GetAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.ForProjects(graph.Project.Id));

        Assert.Equal(FailureExplanationStatus.Found, admin.Status);
        Assert.Equal(FailureExplanationStatus.Found, member.Status);
        Assert.NotNull(member.Explanation);
    }

    [Fact]
    public async Task StaleEvents_AreBoundedToTheLatestMeaningfulRunEvents()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed, "Blocked.");
        var run = await AddRunAsync(graph, RunStatus.Failed, nameof(RunFailureReason.VerifyFailed));

        for (var index = 0; index < 10; index++)
        {
            await AddEventAsync(
                run.Id,
                index % 2 == 0 ? "run.started" : "verify.failed",
                "{\"detail\":\"event " + index + "\"}",
                Now.AddMinutes(-20 + index));
        }

        await AddEventAsync(run.Id, "session.output", "{\"chunk\":\"noise\"}", Now.AddSeconds(-1));

        var explanation = await GetExplanationAsync(graph);

        Assert.True(explanation.RecentEvents.Count <= 6);
        Assert.All(explanation.RecentEvents, line => Assert.NotEqual("session.output", line.Type));
        Assert.Equal("event 9", System.Text.Json.JsonDocument.Parse(explanation.RecentEvents[^1].PayloadExcerpt)
            .RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ReviewFeedbackSplit_ReturnsTheSignatureGoalAndChildProgress()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(
            graph.Task.Id,
            TaskStopReason.ReviewFeedbackSplit,
            "The reviewer feedback stopped changing; the task was split into smaller work.");
        var run = await AddRunAsync(graph, RunStatus.Succeeded, failureReason: null);
        var findings = new[]
        {
            new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference")
        };
        await AddReviewAsync(
            run.Id,
            graph.Task.Id,
            ReviewVerdict.Reject,
            summary: "The parser is still unsafe.",
            feedback: "Add the missing null guard in the parser.",
            findings);

        var signature = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Reject,
            null,
            "The parser is still unsafe.",
            findings,
            null,
            "Add the missing null guard in the parser.")!;
        var goalId = Guid.CreateVersion7();
        var goal = new TaskItem
        {
            Id = goalId,
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "Split: Keep the parser guard",
            Description = "Split goal",
            AcceptanceCriteria = "The child work resolves the parser finding.",
            Status = WorkItemStatus.Ready,
            CreatedAt = Now.AddMinutes(-2),
            AvailableAt = Now.AddMinutes(-2)
        };
        var child = new TaskItem
        {
            ProjectId = graph.Project.Id,
            ParentTaskId = goalId,
            RoleId = graph.Role.Id,
            Title = "Add the parser null guard",
            Description = "Child work",
            AcceptanceCriteria = "The guard is tested.",
            Status = WorkItemStatus.Ready,
            CreatedAt = Now.AddMinutes(-1),
            AvailableAt = Now.AddMinutes(-1)
        };

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.AddRange(goal, child);
            db.Approvals.Add(new Approval
            {
                RunId = run.Id,
                Kind = ReviewSchema.DecisionKind,
                Status = ApprovalStatus.Rejected,
                CreatedAt = Now.AddMinutes(-1),
                DecidedAt = Now.AddMinutes(-1),
                PayloadJson = ReviewJson.Serialize(new ReviewDecisionPayload
                {
                    TaskId = graph.Task.Id,
                    RunId = run.Id,
                    Decision = ReviewDecisionKind.Reject,
                    Actor = ReviewActors.Supervisor,
                    ReviewerVerdict = ReviewVerdict.Reject,
                    ReviewerSummary = "The parser is still unsafe.",
                    ReviewerFeedback = "Add the missing null guard in the parser.",
                    ReviewerFindings = findings,
                    ReviewFeedbackSignature = signature,
                    ReviewFeedbackRepeat = 2,
                    ReviewFeedbackDistinct = 1,
                    SplitReason = ReviewFeedbackPolicy.ReasonSameSignature,
                    SplitGoalTaskId = goalId,
                    DecidedAt = Now.AddMinutes(-1)
                })
            });
            await db.SaveChangesAsync();
        }

        var explanation = await GetExplanationAsync(graph);

        Assert.Equal(FailureClassification.Review, explanation.Classification);
        Assert.Equal("review_feedback_split", explanation.Cause);
        Assert.Contains("same feedback", explanation.Summary, StringComparison.OrdinalIgnoreCase);
        var split = Assert.IsType<FailureSplitEvidence>(explanation.Split);
        Assert.Equal(signature, split.Signature);
        Assert.Equal(2, split.RepeatCount);
        Assert.Equal(goalId, split.GoalTaskId);
        Assert.Equal("Split: Keep the parser guard", split.GoalTitle);
        Assert.Equal(WorkItemStatus.Ready, split.GoalStatus);
        Assert.Equal(ReviewFeedbackPolicy.ReasonSameSignature, split.Reason);
        var splitChild = Assert.Single(split.Children);
        Assert.Equal(child.Id, splitChild.TaskId);
        Assert.Equal("Add the parser null guard", splitChild.Title);
        Assert.Equal(WorkItemStatus.Ready, splitChild.Status);
        Assert.Contains(explanation.NextSteps, step => step.Kind == FailureNextStepKind.ReviewChildren);
        Assert.Contains(explanation.EvidenceBullets, line => line.Contains(signature[..12], StringComparison.Ordinal));
    }

    private TaskFailureExplanationService CreateService() =>
        new(Database.CreateFactory(), new ManualTimeProvider(Now));

    private async Task<TaskFailureExplanation> GetExplanationAsync(TaskGraph graph)
    {
        var lookup = await CreateService().GetAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);

        Assert.Equal(FailureExplanationStatus.Found, lookup.Status);
        return Assert.IsType<TaskFailureExplanation>(lookup.Explanation);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task BlockTaskAsync(Guid taskId, TaskStopReason reason, string detail)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == taskId);
        task.Status = WorkItemStatus.Blocked;
        task.Attempts = 3;
        task.AgentAttempts = 3;
        task.StopReason = reason;
        task.StopDetail = detail;
        await db.SaveChangesAsync();
    }

    private async Task<Run> AddRunAsync(
        TaskGraph graph,
        RunStatus status,
        string? failureReason,
        string? verifyCommand = null,
        int? verifyExitCode = null,
        string? verifyStdout = null,
        string? verifyStderr = null,
        decimal costUsd = 0.4m)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = status,
            Attempt = 3,
            StartedAt = Now.AddMinutes(-20),
            EndedAt = Now.AddMinutes(-5),
            FailureReason = failureReason,
            VerifyCommand = verifyCommand,
            VerifyExitCode = verifyExitCode,
            VerifyStdout = verifyStdout,
            VerifyStderr = verifyStderr,
            VerifyDurationMs = 4321,
            BranchName = "atrium/task-42",
            WorktreePath = "/tmp/worktrees/task-42",
            CommitSha = "0123456789abcdef0123456789abcdef01234567",
            CostUsd = costUsd,
            Tokens = 18400
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task AddReviewAsync(
        Guid runId,
        Guid taskId,
        ReviewVerdict verdict,
        string summary,
        string feedback,
        IReadOnlyList<ReviewFinding> findings)
    {
        await using var db = Database.CreateDbContext();
        var payload = new ReviewApprovalPayload
        {
            TaskId = taskId,
            RunId = runId,
            Attempt = 3,
            Verdict = verdict,
            Summary = summary,
            Feedback = feedback,
            Findings = findings,
            Reviewer = new ReviewReviewerInfo { AgentName = "Nova", RoleName = "Reviewer" },
            CreatedAt = Now.AddMinutes(-3)
        };
        db.Approvals.Add(new Approval
        {
            RunId = runId,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = verdict == ReviewVerdict.Approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected,
            CreatedAt = Now.AddMinutes(-3)
        });
        await db.SaveChangesAsync();
    }

    private async Task AddEventAsync(Guid runId, string type, string payloadJson, DateTimeOffset createdAt)
    {
        await using var db = Database.CreateDbContext();
        db.RunEvents.Add(new RunEvent
        {
            RunId = runId,
            Type = type,
            PayloadJson = payloadJson,
            CreatedAt = createdAt
        });
        await db.SaveChangesAsync();
    }

}
