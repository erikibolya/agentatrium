using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// The broad cause of a blocked task. The panel uses this to separate a code failure from a
/// review, branch, timeout, budget, infrastructure or configuration failure.
/// </summary>
public enum FailureClassification
{
    Code,
    Review,
    Branch,
    Timeout,
    Budget,
    Infrastructure,
    Configuration,
    Cancelled,
    Unknown
}

/// <summary>What the persisted stop detail says about the project checkout.</summary>
public enum FailureBranchState
{
    None,
    WrongBranch,
    Dirty,
    Behind,
    Diverged,
    NotReady
}

/// <summary>One concrete next action for the resolution flow.</summary>
public enum FailureNextStepKind
{
    FixVerify,
    AddressReview,
    MergeCurrentBase,
    ResetWorktree,
    SplitTimeout,
    RaiseBudget,
    RetryWithGuidance,
    FixInfrastructure,
    FixConfiguration,
    Inspect,
    Retry,

    /// <summary>Look at the smaller child tasks created for a stalled reviewer feedback loop.</summary>
    ReviewChildren
}

/// <summary>One action with its localized label.</summary>
public sealed record FailureNextStep(FailureNextStepKind Kind, string Label);

/// <summary>One bounded, redacted event line from the latest run.</summary>
public sealed record FailureEventEvidence(
    string Type,
    string PayloadExcerpt,
    DateTimeOffset CreatedAt);

/// <summary>The reviewer evidence attached to the latest run, if any.</summary>
public sealed record FailureReviewEvidence(
    ReviewVerdict Verdict,
    string Summary,
    string Feedback,
    IReadOnlyList<ReviewFinding> Findings,
    string ReviewerAgent,
    string? ErrorCode,
    string? Error);

/// <summary>One child task created by a split remediation goal.</summary>
public sealed record FailureSplitChild(Guid TaskId, string Title, WorkItemStatus Status);

/// <summary>
/// The persisted split evidence for a task whose reviewer feedback stopped changing. The signature
/// and repeat count come from the decision payload; the goal and children are read from their own
/// durable rows, never invented for the UI.
/// </summary>
public sealed record FailureSplitEvidence(
    string Signature,
    int RepeatCount,
    Guid GoalTaskId,
    string? GoalTitle,
    WorkItemStatus? GoalStatus,
    IReadOnlyList<FailureSplitChild> Children,
    string Reason);

/// <summary>
/// The latest persisted run of a task, bounded for the Needs Attention panel. Free-text fields are
/// already redacted and cut when this record is built by the read service.
/// </summary>
public sealed record FailureLatestRunEvidence(
    Guid Id,
    RunStatus Status,
    string? FailureReason,
    int Attempt,
    string? AgentName,
    string? WorkerName,
    string? VerifyCommand,
    int? VerifyExitCode,
    string? VerifyStdout,
    string? VerifyStderr,
    int? VerifyDurationMs,
    string? BranchName,
    string? WorktreePath,
    string? CommitSha,
    decimal CostUsd,
    long Tokens,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    FailureReviewEvidence? Review = null,
    ReviewDecisionKind? DecisionKind = null,
    ReviewVerdict? DecisionReviewerVerdict = null,
    string? DecisionFeedback = null,
    string? DecisionErrorCode = null,
    string? DecisionError = null,
    string? DiffStat = null,
    string? DecisionFeedbackSignature = null,
    int? DecisionFeedbackRepeat = null,
    int? DecisionFeedbackDistinct = null,
    Guid? SplitGoalTaskId = null,
    string? SplitReason = null);

/// <summary>Budget and lease evidence for a blocked task.</summary>
public sealed record FailureBudgetEvidence(
    decimal? TaskBudgetUsd,
    decimal ProjectBudgetUsd,
    decimal? DailyBudgetUsd,
    int AgentAttempts,
    int MaxAttempts,
    int InfrastructureAttempts,
    decimal LatestRunCostUsd,
    decimal TotalTaskCostUsd,
    string? LeaseOwner,
    DateTimeOffset? LeaseUntil);

/// <summary>Branch/worktree diagnostics derived only from stored run and stop fields.</summary>
public sealed record FailureBranchEvidence(
    string ProjectDefaultBranch,
    string? RunBranch,
    string? WorktreePath,
    FailureBranchState State,
    string? Diagnostic);

/// <summary>
/// The typed "Why this stopped" read model. It is small enough for the board card and complete
/// enough for the resolve dialog to explain a code, review, branch, timeout, budget or
/// infrastructure failure without opening the run page.
/// </summary>
public sealed record TaskFailureExplanation(
    Guid TaskId,
    Guid ProjectId,
    string TaskTitle,
    WorkItemStatus TaskStatus,
    TaskStopReason? StopReason,
    string? StopDetail,
    FailureClassification Classification,
    string ClassificationLabel,
    string Cause,
    string Summary,
    IReadOnlyList<string> EvidenceBullets,
    IReadOnlyList<FailureNextStep> NextSteps,
    FailureLatestRunEvidence? LatestRun,
    FailureBudgetEvidence Budget,
    FailureBranchEvidence Branch,
    IReadOnlyList<FailureEventEvidence> RecentEvents,
    DateTimeOffset GeneratedAt,
    FailureSplitEvidence? Split = null)
{
    public bool IsCodeFailure => Classification == FailureClassification.Code;

    public bool IsInfrastructureFailure =>
        Classification is FailureClassification.Infrastructure
            or FailureClassification.Configuration
            or FailureClassification.Timeout;

    /// <summary>A stable code for markup and tests; the human copy is localized.</summary>
    public string CauseCode => Cause;
}

/// <summary>The result of an authorized explanation lookup.</summary>
public enum FailureExplanationStatus
{
    Found,
    NotFound,
    Forbidden
}

/// <summary>
/// A missing or forbidden task never carries an explanation, so a caller cannot accidentally
/// render another project's run.
/// </summary>
public sealed record TaskFailureExplanationLookup(
    FailureExplanationStatus Status,
    TaskFailureExplanation? Explanation = null)
{
    public static TaskFailureExplanationLookup Found(TaskFailureExplanation explanation) =>
        new(FailureExplanationStatus.Found, explanation);

    public static TaskFailureExplanationLookup NotFound() => new(FailureExplanationStatus.NotFound);

    public static TaskFailureExplanationLookup Forbidden() => new(FailureExplanationStatus.Forbidden);
}

/// <summary>Raw, already-persisted facts the analyzer turns into the typed explanation.</summary>
public sealed record TaskFailureFacts(
    Guid TaskId,
    Guid ProjectId,
    string TaskTitle,
    WorkItemStatus TaskStatus,
    TaskStopReason? StopReason,
    string? StopDetail,
    int AgentAttempts,
    int MaxAttempts,
    int InfrastructureAttempts,
    decimal? TaskBudgetUsd,
    decimal ProjectBudgetUsd,
    decimal? DailyBudgetUsd,
    string ProjectDefaultBranch,
    string? LeaseOwner,
    DateTimeOffset? LeaseUntil,
    decimal TotalTaskCostUsd,
    FailureLatestRunEvidence? LatestRun,
    IReadOnlyList<FailureEventEvidence> RecentEvents,
    DateTimeOffset GeneratedAt);

/// <summary>The pure analysis result before the UI adds mode-specific presentation.</summary>
public sealed record FailureExplanationAnalysis(
    FailureClassification Classification,
    string ClassificationLabel,
    string Cause,
    string Summary,
    IReadOnlyList<string> EvidenceBullets,
    IReadOnlyList<FailureNextStep> NextSteps);

/// <summary>
/// Derives the one-sentence cause, evidence bullets and next steps from persisted facts. It never
/// invent a cause: an absent run or an unclassified failure says so explicitly.
/// </summary>
public static class TaskFailureAnalyzer
{
    private const int SummaryMaxChars = 220;
    private const int FeedbackMaxChars = 260;
    private const int OutputMaxChars = 600;
    private const int EvidenceMaxItems = 8;

    public static FailureExplanationAnalysis Analyze(TaskFailureFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var text = UiText.Failure;
        var run = facts.LatestRun;
        var branch = BuildBranchEvidence(facts, run, text);
        var (classification, cause, summary) = Classify(facts, run, branch, text);
        var evidence = BuildEvidence(facts, run, branch, text);
        var nextSteps = BuildNextSteps(facts, classification, cause, text);

        return new FailureExplanationAnalysis(
            classification,
            ClassificationLabel(classification, text),
            cause,
            OneLine(summary, SummaryMaxChars),
            evidence,
            nextSteps);
    }

    /// <summary>The branch/worktree diagnostics of a blocked task, keeping the parse in one place.</summary>
    public static FailureBranchEvidence DescribeBranch(TaskFailureFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return BuildBranchEvidence(facts, facts.LatestRun, UiText.Failure);
    }

    private static (FailureClassification Classification, string Cause, string Summary) Classify(
        TaskFailureFacts facts,
        FailureLatestRunEvidence? run,
        FailureBranchEvidence branch,
        FailureText text)
    {
        if (facts.StopReason == TaskStopReason.BudgetExhausted ||
            HasReason(run, RunFailureReason.BudgetExhausted))
        {
            return (FailureClassification.Budget, "budget", text.SummaryBudget);
        }

        if (facts.StopReason == TaskStopReason.ReviewCheckoutNotReady)
        {
            var detail = BranchDiagnostic(branch, facts.StopDetail, text);
            var cause = branch.State switch
            {
                FailureBranchState.WrongBranch => "branch_wrong_branch",
                FailureBranchState.Dirty => "branch_dirty",
                FailureBranchState.Behind => "branch_behind",
                FailureBranchState.Diverged => "branch_diverged",
                _ => "branch_not_ready"
            };
            return (
                FailureClassification.Branch,
                cause,
                string.Format(CultureInfo.CurrentCulture, text.SummaryBranchNotReady, detail));
        }

        if (facts.StopReason == TaskStopReason.ReviewMergeFailed)
        {
            return (
                FailureClassification.Branch,
                "merge_failed",
                string.Format(CultureInfo.CurrentCulture, text.SummaryMergeFailed, facts.ProjectDefaultBranch));
        }

        if (facts.StopReason == TaskStopReason.InfrastructureFailed)
        {
            return (FailureClassification.Infrastructure, "infrastructure", text.SummaryInfrastructure);
        }

        if (facts.StopReason == TaskStopReason.ReviewFeedbackSplit)
        {
            return (
                FailureClassification.Review,
                "review_feedback_split",
                text.SummaryReviewFeedbackSplit);
        }

        if (facts.StopReason == TaskStopReason.ReviewFeedbackStalled)
        {
            return (
                FailureClassification.Review,
                "review_feedback_stalled",
                text.SummaryReviewFeedbackStalled);
        }

        if (ReviewerRejected(run))
        {
            return (
                FailureClassification.Review,
                "review_rejected",
                string.Format(CultureInfo.CurrentCulture, text.SummaryReviewRejected, ReviewReason(run, text)));
        }

        if (facts.StopReason == TaskStopReason.VerifyFailed ||
            HasReason(run, RunFailureReason.VerifyFailed))
        {
            var summary = run?.VerifyExitCode is { } exit
                ? string.Format(CultureInfo.CurrentCulture, text.SummaryVerifyFailed, exit)
                : text.SummaryVerifyFailedNoExit;
            return (FailureClassification.Code, "verify_failed", summary);
        }

        if (facts.StopReason == TaskStopReason.Timeout ||
            run?.Status == RunStatus.TimedOut ||
            HasReason(run, RunFailureReason.Timeout))
        {
            return (FailureClassification.Timeout, "timeout", text.SummaryTimeout);
        }

        if (HasReason(run, RunFailureReason.Infrastructure) ||
            HasReason(run, RunFailureReason.LeaseLost) ||
            HasReason(run, RunFailureReason.LeaseExpired))
        {
            return (FailureClassification.Infrastructure, "infrastructure", text.SummaryInfrastructure);
        }

        if (facts.StopReason == TaskStopReason.WorktreeFailed ||
            HasReason(run, RunFailureReason.WorktreeFailed))
        {
            return (FailureClassification.Branch, "worktree_failed", text.SummaryWorktreeFailed);
        }

        if (facts.StopReason == TaskStopReason.OpenCodeFailed ||
            HasReason(run, RunFailureReason.OpenCodeFailed))
        {
            return (FailureClassification.Infrastructure, "opencode_failed", text.SummaryInfrastructure);
        }

        if (facts.StopReason == TaskStopReason.EmptyDiff ||
            HasReason(run, RunFailureReason.EmptyDiff))
        {
            return (FailureClassification.Code, "empty_diff", text.SummaryEmptyDiff);
        }

        if (facts.StopReason is TaskStopReason.Cancelled or TaskStopReason.Superseded ||
            run?.Status == RunStatus.Cancelled)
        {
            return (FailureClassification.Cancelled, "cancelled", text.SummaryCancelled);
        }

        if (facts.StopReason == TaskStopReason.SessionDirectory ||
            HasReason(run, RunFailureReason.SessionDirectory))
        {
            return (FailureClassification.Infrastructure, "session_directory", text.SummarySessionDirectory);
        }

        if (facts.StopReason is TaskStopReason.HumanBlocked or TaskStopReason.ReviewerConfigFailed ||
            IsConfigurationFailure(run))
        {
            return (FailureClassification.Configuration, "configuration", text.SummaryConfiguration);
        }

        if (run?.Review is { Verdict: ReviewVerdict.Error })
        {
            return (FailureClassification.Infrastructure, "review_error", text.SummaryReviewError);
        }

        if (HasReason(run, RunFailureReason.Unexpected))
        {
            return (FailureClassification.Unknown, "unexpected", text.SummaryUnexpected);
        }

        if (facts.StopReason == TaskStopReason.MaxAttempts)
        {
            var summary = run is null
                ? text.SummaryNoRun
                : string.Format(CultureInfo.CurrentCulture, text.SummaryMaxAttempts, facts.MaxAttempts);
            return (FailureClassification.Unknown, run is null ? "no_run" : "max_attempts", summary);
        }

        if (run is null)
        {
            return (FailureClassification.Unknown, "no_run", text.SummaryNoRun);
        }

        return (FailureClassification.Unknown, "unknown", text.SummaryUnknown);
    }

    private static IReadOnlyList<string> BuildEvidence(
        TaskFailureFacts facts,
        FailureLatestRunEvidence? run,
        FailureBranchEvidence branch,
        FailureText text)
    {
        var evidence = new List<string>();

        if (!string.IsNullOrWhiteSpace(facts.StopDetail))
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceStopDetail,
                Excerpt(facts.StopDetail, 240)));
        }

        if (run is null)
        {
            evidence.Add(text.EvidenceNoRun);
        }
        else
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceLatestRun,
                run.Status,
                run.Attempt));

            if (!string.IsNullOrWhiteSpace(run.FailureReason))
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceFailureReason,
                    run.FailureReason));
            }

            AddVerifyEvidence(evidence, run, text);
            AddReviewEvidence(evidence, run, text);

            if (!string.IsNullOrWhiteSpace(run.DecisionFeedbackSignature))
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceReviewFeedbackSignature,
                    ReviewFeedbackSignature.Shorten(run.DecisionFeedbackSignature),
                    run.DecisionFeedbackRepeat ?? 1,
                    run.DecisionFeedbackDistinct ?? 1));
            }

            if (!string.IsNullOrWhiteSpace(run.SplitReason))
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceReviewSplitReason,
                    run.SplitReason));
            }

            AddBranchEvidence(evidence, branch, text);

            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceCost,
                FormatCost(run.CostUsd),
                RunDisplay.Tokens(run.Tokens),
                RunDisplay.Duration(run.EndedAt is { } ended ? ended - run.StartedAt : null)));
        }

        var cap = facts.TaskBudgetUsd is { } taskBudget
            ? RunDisplay.Cost(taskBudget)
            : text.NoCap;
        evidence.Add(string.Format(
            CultureInfo.CurrentCulture,
            text.EvidenceTaskSpend,
            FormatCost(facts.TotalTaskCostUsd),
            cap));
        evidence.Add(string.Format(
            CultureInfo.CurrentCulture,
            text.EvidenceAttempts,
            facts.AgentAttempts,
            facts.MaxAttempts,
            facts.InfrastructureAttempts));

        if (facts.LeaseOwner is { Length: > 0 } owner)
        {
            if (facts.LeaseUntil is { } until && until < facts.GeneratedAt)
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceLeaseExpired,
                    RunDisplay.Timestamp(until)));
            }
            else
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceLease,
                    owner,
                    RunDisplay.Timestamp(facts.LeaseUntil)));
            }
        }
        else
        {
            evidence.Add(text.EvidenceLeaseNone);
        }

        return evidence
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Take(EvidenceMaxItems)
            .ToArray();
    }

    private static void AddVerifyEvidence(
        List<string> evidence,
        FailureLatestRunEvidence run,
        FailureText text)
    {
        if (!string.IsNullOrWhiteSpace(run.VerifyCommand))
        {
            evidence.Add(run.VerifyExitCode is { } exit
                ? string.Format(CultureInfo.CurrentCulture, text.EvidenceVerify, Excerpt(run.VerifyCommand, 120), exit)
                : string.Format(CultureInfo.CurrentCulture, text.EvidenceVerifyNoExit, Excerpt(run.VerifyCommand, 120)));
        }
        else if (run.VerifyExitCode is not null || run.VerifyStdout is not null || run.VerifyStderr is not null)
        {
            evidence.Add(text.EvidenceVerifyNoCommand);
        }

        var stderr = Excerpt(run.VerifyStderr, OutputMaxChars);
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            evidence.Add(string.Format(CultureInfo.CurrentCulture, text.EvidenceStderr, stderr));
            return;
        }

        var stdout = Excerpt(run.VerifyStdout, OutputMaxChars);
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            evidence.Add(string.Format(CultureInfo.CurrentCulture, text.EvidenceStdout, stdout));
            return;
        }

        if (run.VerifyCommand is not null ||
            run.VerifyExitCode is not null ||
            HasReason(run, RunFailureReason.VerifyFailed))
        {
            evidence.Add(text.EvidenceNoVerifyOutput);
        }
    }

    private static void AddReviewEvidence(
        List<string> evidence,
        FailureLatestRunEvidence run,
        FailureText text)
    {
        if (run.Review is { } review)
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceReviewer,
                string.IsNullOrWhiteSpace(review.ReviewerAgent) ? RunDisplay.Missing : review.ReviewerAgent,
                review.Verdict));

            var feedback = Excerpt(review.Feedback, FeedbackMaxChars);
            if (!string.IsNullOrWhiteSpace(feedback))
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceReviewerFeedback,
                    feedback));
            }
            else
            {
                var summary = Excerpt(review.Summary, FeedbackMaxChars);
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    evidence.Add(string.Format(
                        CultureInfo.CurrentCulture,
                        text.EvidenceReviewerSummary,
                        summary));
                }
            }

            if (review.Findings.Count > 0)
            {
                evidence.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    text.EvidenceReviewerFindings,
                    Excerpt(DescribeFindings(review.Findings), FeedbackMaxChars)));
            }
        }

        if (!string.IsNullOrWhiteSpace(run.DecisionErrorCode) || !string.IsNullOrWhiteSpace(run.DecisionError))
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceDecisionError,
                Excerpt(FirstNonEmpty(run.DecisionErrorCode, run.DecisionError), FeedbackMaxChars)));
        }
    }

    private static void AddBranchEvidence(
        List<string> evidence,
        FailureBranchEvidence branch,
        FailureText text)
    {
        if (!string.IsNullOrWhiteSpace(branch.RunBranch))
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceBranch,
                branch.RunBranch,
                branch.ProjectDefaultBranch));
        }

        if (!string.IsNullOrWhiteSpace(branch.WorktreePath))
        {
            evidence.Add(string.Format(
                CultureInfo.CurrentCulture,
                text.EvidenceWorktree,
                branch.WorktreePath));
        }

        if (branch.State is not (FailureBranchState.None or FailureBranchState.NotReady) &&
            !string.IsNullOrWhiteSpace(branch.Diagnostic))
        {
            evidence.Add(branch.Diagnostic);
        }
    }

    private static IReadOnlyList<FailureNextStep> BuildNextSteps(
        TaskFailureFacts facts,
        FailureClassification classification,
        string cause,
        FailureText text)
    {
        var steps = new List<FailureNextStep>();

        void Add(FailureNextStepKind kind, string label)
        {
            if (steps.All(step => step.Kind != kind))
            {
                steps.Add(new FailureNextStep(kind, label));
            }
        }

        switch (classification)
        {
            case FailureClassification.Code when cause == "empty_diff":
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                Add(FailureNextStepKind.Inspect, text.ActionInspect);
                break;

            case FailureClassification.Code:
                Add(FailureNextStepKind.FixVerify, text.ActionFixVerify);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Review when cause == "review_feedback_split":
                Add(FailureNextStepKind.ReviewChildren, text.ActionReviewChildren);
                Add(FailureNextStepKind.Inspect, text.ActionInspect);
                break;

            case FailureClassification.Review when cause == "review_feedback_stalled":
                Add(FailureNextStepKind.AddressReview, text.ActionAddressReview);
                Add(FailureNextStepKind.Inspect, text.ActionInspect);
                break;

            case FailureClassification.Review:
                Add(FailureNextStepKind.AddressReview, text.ActionAddressReview);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Branch:
                if (cause is "branch_behind" or "branch_diverged" or "merge_failed")
                {
                    Add(
                        FailureNextStepKind.MergeCurrentBase,
                        string.Format(CultureInfo.CurrentCulture, text.ActionMergeBase, facts.ProjectDefaultBranch));
                    Add(FailureNextStepKind.ResetWorktree, text.ActionResetWorktree);
                }
                else
                {
                    Add(FailureNextStepKind.ResetWorktree, text.ActionResetWorktree);
                    Add(
                        FailureNextStepKind.MergeCurrentBase,
                        string.Format(CultureInfo.CurrentCulture, text.ActionMergeBase, facts.ProjectDefaultBranch));
                }

                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Timeout:
                Add(FailureNextStepKind.SplitTimeout, text.ActionSplitTimeout);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Budget:
                Add(FailureNextStepKind.RaiseBudget, text.ActionRaiseBudget);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Infrastructure:
                Add(FailureNextStepKind.FixInfrastructure, text.ActionFixInfrastructure);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Configuration:
                Add(FailureNextStepKind.FixConfiguration, text.ActionFixConfiguration);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;

            case FailureClassification.Cancelled:
                Add(FailureNextStepKind.Inspect, text.ActionInspect);
                Add(FailureNextStepKind.Retry, text.ActionRetry);
                break;

            default:
                Add(FailureNextStepKind.Inspect, text.ActionInspect);
                Add(FailureNextStepKind.RetryWithGuidance, text.ActionRetryWithGuidance);
                break;
        }

        return steps;
    }

    private static FailureBranchEvidence BuildBranchEvidence(
        TaskFailureFacts facts,
        FailureLatestRunEvidence? run,
        FailureText text)
    {
        var state = ParseBranchState(facts.StopDetail);
        return new FailureBranchEvidence(
            facts.ProjectDefaultBranch,
            run?.BranchName,
            run?.WorktreePath,
            state,
            state switch
            {
                FailureBranchState.WrongBranch => text.BranchWrong,
                FailureBranchState.Dirty => text.BranchDirty,
                FailureBranchState.Behind => text.BranchBehind,
                FailureBranchState.Diverged => text.BranchDiverged,
                FailureBranchState.NotReady => text.BranchNotReady,
                _ => null
            });
    }

    private static FailureBranchState ParseBranchState(string? stopDetail)
    {
        if (string.IsNullOrWhiteSpace(stopDetail))
        {
            return FailureBranchState.None;
        }

        var detail = stopDetail.ToLowerInvariant();
        if (detail.Contains("diverged", StringComparison.Ordinal))
        {
            return FailureBranchState.Diverged;
        }

        if (detail.Contains("behind", StringComparison.Ordinal))
        {
            return FailureBranchState.Behind;
        }

        if (detail.Contains("uncommitted", StringComparison.Ordinal) ||
            detail.Contains("dirty", StringComparison.Ordinal))
        {
            return FailureBranchState.Dirty;
        }

        if (detail.Contains("wrong branch", StringComparison.Ordinal) ||
            detail.Contains("not on branch", StringComparison.Ordinal) ||
            detail.Contains("not the default branch", StringComparison.Ordinal))
        {
            return FailureBranchState.WrongBranch;
        }

        return FailureBranchState.NotReady;
    }

    private static string BranchDiagnostic(
        FailureBranchEvidence branch,
        string? stopDetail,
        FailureText text)
    {
        if (branch.State is not FailureBranchState.NotReady &&
            branch.State is not FailureBranchState.None &&
            !string.IsNullOrWhiteSpace(branch.Diagnostic))
        {
            return branch.Diagnostic;
        }

        var detail = Excerpt(stopDetail, 160);
        return string.IsNullOrWhiteSpace(detail) ? text.BranchNotReady : detail;
    }

    private static string ReviewReason(FailureLatestRunEvidence? run, FailureText text)
    {
        if (run?.Review is { } review)
        {
            var reason = FirstNonEmpty(review.Feedback, review.Summary);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                return OneLine(reason, 160);
            }

            if (review.Findings.Count > 0)
            {
                return OneLine(DescribeFindings(review.Findings), 160);
            }
        }

        var decision = FirstNonEmpty(run?.DecisionFeedback, run?.DecisionError, run?.DecisionErrorCode);
        return string.IsNullOrWhiteSpace(decision)
            ? text.NoReviewerFeedback
            : OneLine(decision, 160);
    }

    private static string DescribeFindings(IReadOnlyList<ReviewFinding> findings)
    {
        var first = findings[0];
        var message = string.IsNullOrWhiteSpace(first.Location)
            ? first.Message
            : first.Location + " · " + first.Message;
        return findings.Count == 1
            ? message
            : message + string.Create(CultureInfo.InvariantCulture, $" (+{findings.Count - 1} more)");
    }

    private static string ClassificationLabel(FailureClassification classification, FailureText text) =>
        classification switch
        {
            FailureClassification.Code => text.CategoryCode,
            FailureClassification.Review => text.CategoryReview,
            FailureClassification.Branch => text.CategoryBranch,
            FailureClassification.Timeout => text.CategoryTimeout,
            FailureClassification.Budget => text.CategoryBudget,
            FailureClassification.Infrastructure => text.CategoryInfrastructure,
            FailureClassification.Configuration => text.CategoryConfiguration,
            FailureClassification.Cancelled => text.CategoryCancelled,
            _ => text.CategoryUnknown
        };

    private static bool ReviewerRejected(FailureLatestRunEvidence? run) =>
        run?.Review is { Verdict: ReviewVerdict.Reject } ||
        (run?.Review is null && run?.DecisionReviewerVerdict == ReviewVerdict.Reject);

    private static bool IsConfigurationFailure(FailureLatestRunEvidence? run) =>
        HasReason(run, RunFailureReason.AgentMissing) ||
        HasReason(run, RunFailureReason.ProjectMissing) ||
        HasReason(run, RunFailureReason.PromptFailed) ||
        HasReason(run, RunFailureReason.DelegationPlanInvalid) ||
        HasReason(run, RunFailureReason.AuditReportInvalid);

    private static bool HasReason(FailureLatestRunEvidence? run, RunFailureReason reason) =>
        run?.FailureReason is { Length: > 0 } value &&
        string.Equals(value, reason.ToString(), StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string Excerpt(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars] + "…";
    }

    private static string OneLine(string value, int maxChars)
    {
        var single = value
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

        return single.Length <= maxChars ? single : single[..maxChars] + "…";
    }

    private static string FormatCost(decimal value) =>
        value.ToString("0.00", CultureInfo.InvariantCulture);
}
