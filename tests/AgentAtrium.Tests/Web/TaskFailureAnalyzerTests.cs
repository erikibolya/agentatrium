using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The "Why this stopped" sentence and actions are derived from persisted facts only. Each stopped
/// cause must produce its own classification, evidence and next steps, and an absent record must
/// never be turned into an invented cause.
/// </summary>
public sealed class TaskFailureAnalyzerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void VerifyFailure_IsACodeFailureWithTheExitCodeAndStderr()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.VerifyFailed, "Attempt 3 of 3 ended Failed (VerifyFailed)."),
            Run(
                RunStatus.Failed,
                nameof(RunFailureReason.VerifyFailed),
                verifyCommand: "dotnet test AgentAtrium.slnx",
                verifyExitCode: 1,
                verifyStderr: "Failed! - Failed: 1, Passed: 10")));

        Assert.Equal(FailureClassification.Code, analysis.Classification);
        Assert.Equal("verify_failed", analysis.Cause);
        Assert.Contains("exit 1", analysis.Summary);
        Assert.Contains(analysis.EvidenceBullets, line => line.Contains("dotnet test AgentAtrium.slnx", StringComparison.Ordinal));
        Assert.Contains(analysis.EvidenceBullets, line => line.Contains("Failed! - Failed: 1", StringComparison.Ordinal));
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.FixVerify);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.RetryWithGuidance);

        var explanation = Explain(analysis);
        Assert.True(explanation.IsCodeFailure);
        Assert.False(explanation.IsInfrastructureFailure);
    }

    [Fact]
    public void VerifyFailureWithoutOutput_SaysSoInsteadOfInventingLogs()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.VerifyFailed, "Verify failed."),
            Run(RunStatus.Failed, nameof(RunFailureReason.VerifyFailed))));

        Assert.Equal("verify_failed", analysis.Cause);
        Assert.Contains("without a recorded exit code", analysis.Summary, StringComparison.Ordinal);
        Assert.Contains(analysis.EvidenceBullets, line => line.Contains("No verify output was recorded.", StringComparison.Ordinal));
    }

    [Fact]
    public void ReviewerRejection_IsAReviewFailureAndCarriesTheFeedback()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.MaxAttempts, "Review rejected at attempt 3 of 3."),
            Run(
                RunStatus.Succeeded,
                review: new FailureReviewEvidence(
                    ReviewVerdict.Reject,
                    "The change is incomplete.",
                    "Add the missing null check in the parser.",
                    [new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference")],
                    "Nova",
                    null,
                    null))));

        Assert.Equal(FailureClassification.Review, analysis.Classification);
        Assert.Equal("review_rejected", analysis.Cause);
        Assert.Contains("missing null check", analysis.Summary);
        Assert.Contains(analysis.EvidenceBullets, line => line.Contains("src/Parser.cs:42", StringComparison.Ordinal));
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.AddressReview);
    }

    [Theory]
    [InlineData("The project checkout '/repo' is on 'feature', not the default branch 'dev'.", FailureBranchState.WrongBranch, "branch_wrong_branch")]
    [InlineData("The project checkout '/repo' has uncommitted changes; the merge was not attempted.", FailureBranchState.Dirty, "branch_dirty")]
    [InlineData("The project checkout '/repo' is behind 'origin/dev' by 2 commit(s).", FailureBranchState.Behind, "branch_behind")]
    [InlineData("The project checkout '/repo' and 'origin/dev' have diverged (1 ahead, 2 behind).", FailureBranchState.Diverged, "branch_diverged")]
    public void CheckoutNotReady_DistinguishesTheBranchDiagnostic(
        string detail,
        FailureBranchState state,
        string cause)
    {
        var facts = Facts(
            Stop(TaskStopReason.ReviewCheckoutNotReady, detail),
            Run(RunStatus.Succeeded, branch: "atrium/task-1"));
        var analysis = TaskFailureAnalyzer.Analyze(facts);

        Assert.Equal(FailureClassification.Branch, analysis.Classification);
        Assert.Equal(cause, analysis.Cause);
        Assert.Equal(state, TaskFailureAnalyzer.DescribeBranch(facts).State);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.ResetWorktree);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.MergeCurrentBase);
    }

    [Fact]
    public void Timeout_IsItsOwnCauseAndSuggestsSplittingTheWork()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.Timeout, "Attempt 3 of 3 ended TimedOut."),
            Run(RunStatus.TimedOut, nameof(RunFailureReason.Timeout))));

        Assert.Equal(FailureClassification.Timeout, analysis.Classification);
        Assert.Equal("timeout", analysis.Cause);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.SplitTimeout);
    }

    [Fact]
    public void BudgetStop_IsABudgetFailureAndNeverSuggestsAPlainRetry()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.BudgetExhausted, "The task budget is exhausted."),
            Run(RunStatus.Failed, nameof(RunFailureReason.BudgetExhausted), costUsd: 2.5m),
            taskBudgetUsd: 2.5m));

        Assert.Equal(FailureClassification.Budget, analysis.Classification);
        Assert.Equal("budget", analysis.Cause);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.RaiseBudget);
        Assert.DoesNotContain(analysis.NextSteps, step => step.Kind == FailureNextStepKind.Retry);
    }

    [Fact]
    public void RepeatedInfrastructureFailure_IsAnInfrastructureFailure()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.InfrastructureFailed, "Blocked after 3 of 3 infrastructure failures."),
            Run(RunStatus.Failed, nameof(RunFailureReason.Infrastructure)),
            agentAttempts: 1,
            infrastructureAttempts: 3));

        Assert.Equal(FailureClassification.Infrastructure, analysis.Classification);
        Assert.Equal("infrastructure", analysis.Cause);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.FixInfrastructure);

        var explanation = Explain(analysis);
        Assert.True(explanation.IsInfrastructureFailure);
        Assert.False(explanation.IsCodeFailure);
    }

    [Fact]
    public void ReviewerError_IsInfrastructureRatherThanACodeFailure()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.MaxAttempts, "Review did not pass."),
            Run(
                RunStatus.Succeeded,
                review: new FailureReviewEvidence(
                    ReviewVerdict.Error,
                    "The model returned malformed JSON.",
                    string.Empty,
                    [],
                    "Nova",
                    "MalformedVerdict",
                    "The model returned malformed JSON."))));

        Assert.Equal(FailureClassification.Infrastructure, analysis.Classification);
        Assert.Equal("review_error", analysis.Cause);
        Assert.Contains(analysis.NextSteps, step => step.Kind == FailureNextStepKind.FixInfrastructure);
    }

    [Fact]
    public void ReviewerConfigurationFailure_IsAConfigurationAttentionState()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(
                TaskStopReason.ReviewerConfigFailed,
                "The reviewer could not run because its configuration is invalid. ReviewerRoleMissing: No role named 'Reviewer' exists."),
            Run(
                RunStatus.Succeeded,
                review: new FailureReviewEvidence(
                    ReviewVerdict.Error,
                    "The reviewer could not produce a verdict.",
                    string.Empty,
                    [],
                    "Reviewer",
                    ReviewErrorCodes.ReviewerRoleMissing,
                    "No role named 'Reviewer' exists."))));

        Assert.Equal(FailureClassification.Configuration, analysis.Classification);
        Assert.Equal("configuration", analysis.Cause);

        var explanation = Explain(analysis);
        Assert.True(explanation.IsInfrastructureFailure);
    }

    [Fact]
    public void MissingRun_IsReportedAsMissingEvidenceNotAsACause()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.MaxAttempts, "The attempt budget is exhausted."),
            run: null));

        Assert.Equal(FailureClassification.Unknown, analysis.Classification);
        Assert.Equal("no_run", analysis.Cause);
        Assert.Contains("No run was recorded", analysis.Summary, StringComparison.Ordinal);
        Assert.Contains(analysis.EvidenceBullets, line => line.Contains("No run is recorded", StringComparison.Ordinal));
    }

    [Fact]
    public void UnexpectedRunFailure_DoesNotClaimASpecificCause()
    {
        var analysis = TaskFailureAnalyzer.Analyze(Facts(
            Stop(TaskStopReason.MaxAttempts, "The attempt budget is exhausted."),
            Run(RunStatus.Failed, nameof(RunFailureReason.Unexpected))));

        Assert.Equal(FailureClassification.Unknown, analysis.Classification);
        Assert.Equal("unexpected", analysis.Cause);
        Assert.Contains("unexpected error", analysis.Summary, StringComparison.Ordinal);
    }

    private static TaskFailureFacts Facts(
        (TaskStopReason Reason, string Detail) stop,
        FailureLatestRunEvidence? run,
        int agentAttempts = 3,
        int infrastructureAttempts = 0,
        decimal? taskBudgetUsd = null) =>
        new(
            Guid.Parse("11111111-1111-4111-8111-111111111111"),
            Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "Blocked task",
            WorkItemStatus.Blocked,
            stop.Reason,
            stop.Detail,
            agentAttempts,
            3,
            infrastructureAttempts,
            taskBudgetUsd,
            25m,
            null,
            "dev",
            "worker-1",
            Now.AddMinutes(5),
            0.4m,
            run,
            [],
            Now);

    private static (TaskStopReason Reason, string Detail) Stop(TaskStopReason reason, string detail) =>
        (reason, detail);

    private static FailureLatestRunEvidence Run(
        RunStatus status,
        string? failureReason = null,
        string? verifyCommand = null,
        int? verifyExitCode = null,
        string? verifyStdout = null,
        string? verifyStderr = null,
        string? branch = null,
        decimal costUsd = 0.4m,
        FailureReviewEvidence? review = null) =>
        new(
            Guid.Parse("33333333-3333-4333-8333-333333333333"),
            status,
            failureReason,
            3,
            "Milo",
            "worker-1",
            verifyCommand,
            verifyExitCode,
            verifyStdout,
            verifyStderr,
            4321,
            branch,
            "/tmp/worktrees/task-1",
            "0123456789abcdef0123456789abcdef01234567",
            costUsd,
            18400,
            Now.AddMinutes(-20),
            Now.AddMinutes(-2),
            review);

    /// <summary>
    /// The analyzer returns the derived pieces; the service assembles the full record. This helper
    /// only proves the classification flags the board uses are consistent.
    /// </summary>
    private static TaskFailureExplanation Explain(FailureExplanationAnalysis analysis) =>
        new(
            Guid.Empty,
            Guid.Empty,
            "Blocked task",
            WorkItemStatus.Blocked,
            null,
            null,
            analysis.Classification,
            analysis.ClassificationLabel,
            analysis.Cause,
            analysis.Summary,
            analysis.EvidenceBullets,
            analysis.NextSteps,
            null,
            new FailureBudgetEvidence(null, 25m, null, 3, 3, 0, 0m, 0m, null, null),
            new FailureBranchEvidence("dev", null, null, FailureBranchState.None, null),
            [],
            Now);
}
