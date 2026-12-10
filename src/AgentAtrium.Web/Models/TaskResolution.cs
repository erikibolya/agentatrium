using System.Globalization;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// The remaining human decisions for a blocked task. Automatic repair is deliberately absent: a
/// repairable task is repaired by the supervisor and only a task the supervisor stopped reaches
/// this dialog. Every kind here puts the decision in the human's hands.
/// </summary>
public enum TaskResolutionKind
{
    /// <summary>Return the task to Ready with the human's own instructions attached.</summary>
    RetryWithGuidance,

    /// <summary>Return the task to Ready after the human fixed the named outside condition.</summary>
    Retry,

    /// <summary>Cancel the task and keep its branch/worktree for audit.</summary>
    Cancel
}

/// <summary>One resolution chosen in the dialog, with the optional human guidance.</summary>
public sealed record TaskResolutionRequest(TaskCard Task, TaskResolutionKind Kind, string? Guidance);

/// <summary>One resolution card: the action, its plain-language description and whether it is advised.</summary>
public sealed record TaskResolutionOption(
    TaskResolutionKind Kind,
    string Title,
    string Description,
    bool Recommended);

/// <summary>
/// The deterministic resolution plan for a blocked task. The options are the remaining human
/// actions, derived only from the persisted failure classification and cause; the dialog never
/// invents a cause or offers a repair the supervisor should perform itself.
/// </summary>
public static class TaskResolutionPlan
{
    public static IReadOnlyList<TaskResolutionOption> Options(TaskFailureExplanation? explanation)
    {
        var text = UiText.Failure;
        var options = new List<TaskResolutionOption>();

        void Add(TaskResolutionKind kind, string title, string description, bool recommended) =>
            options.Add(new TaskResolutionOption(kind, title, description, recommended));

        void Cancel() => Add(
            TaskResolutionKind.Cancel,
            text.ResolveOptionCancelTitle,
            text.ResolveOptionCancelDescription,
            recommended: false);

        switch (explanation?.Classification ?? FailureClassification.Unknown)
        {
            case FailureClassification.Branch:
            case FailureClassification.Code:
                Add(
                    TaskResolutionKind.RetryWithGuidance,
                    text.ResolveOptionRetryGuidanceTitle,
                    text.ResolveOptionRetryGuidanceDescription,
                    recommended: true);
                Cancel();
                break;

            case FailureClassification.Configuration:
                Add(
                    TaskResolutionKind.Retry,
                    text.ResolveOptionFixConfigurationTitle,
                    text.ResolveOptionFixConfigurationDescription,
                    recommended: true);
                Cancel();
                break;

            case FailureClassification.Budget:
                Add(
                    TaskResolutionKind.Retry,
                    text.ResolveOptionRaiseBudgetTitle,
                    text.ResolveOptionRaiseBudgetDescription,
                    recommended: true);
                Cancel();
                break;

            case FailureClassification.Review:
                Add(
                    TaskResolutionKind.RetryWithGuidance,
                    text.ResolveOptionReviewTitle,
                    text.ResolveOptionReviewDescription,
                    recommended: true);
                Cancel();
                break;

            case FailureClassification.Infrastructure:
                Add(
                    TaskResolutionKind.Retry,
                    text.ResolveOptionRetryTitle,
                    text.ResolveOptionRetryDescription,
                    recommended: true);
                Cancel();
                break;

            case FailureClassification.Timeout:
            case FailureClassification.Cancelled:
            case FailureClassification.Unknown:
            default:
                Add(
                    TaskResolutionKind.RetryWithGuidance,
                    text.ResolveOptionRetryGuidanceTitle,
                    text.ResolveOptionRetryGuidanceDescription,
                    recommended: true);
                Add(
                    TaskResolutionKind.Retry,
                    text.ResolveOptionRetryTitle,
                    text.ResolveOptionRetryDescription,
                    recommended: false);
                Cancel();
                break;
        }

        return options;
    }

    /// <summary>The option the dialog selects when it opens; always a remaining human action.</summary>
    public static TaskResolutionKind DefaultKind(TaskFailureExplanation? explanation) =>
        Options(explanation).FirstOrDefault(option => option.Recommended)?.Kind
        ?? TaskResolutionKind.RetryWithGuidance;

    /// <summary>
    /// A short, plain-language account of what the supervisor already tried and why it stopped.
    /// It never contains paths, stdout, stop details or raw failure codes.
    /// </summary>
    public static string CardHistory(TaskFailureExplanation? explanation)
    {
        var text = UiText.Failure;
        if (explanation is null)
        {
            return text.ResolveCardHistoryUnknown;
        }

        var attempts = explanation.Budget.AgentAttempts;
        var maxAttempts = explanation.Budget.MaxAttempts;
        return explanation.Classification switch
        {
            FailureClassification.Branch when explanation.Cause == "merge_failed" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryMergeFailed,
                attempts,
                maxAttempts),
            FailureClassification.Branch => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryBranch,
                attempts,
                maxAttempts),
            FailureClassification.Code when explanation.Cause == "empty_diff" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryEmptyDiff,
                attempts,
                maxAttempts),
            FailureClassification.Code => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryVerify,
                attempts,
                maxAttempts),
            FailureClassification.Configuration => text.ResolveCardHistoryConfiguration,
            FailureClassification.Budget => text.ResolveCardHistoryBudget,
            FailureClassification.Infrastructure => text.ResolveCardHistoryInfrastructure,
            FailureClassification.Review when explanation.Cause == "review_feedback_split" =>
                text.ResolveCardHistoryReviewSplit,
            FailureClassification.Review when explanation.Cause == "review_feedback_stalled" =>
                text.ResolveCardHistoryReviewStalled,
            FailureClassification.Review => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryReview,
                attempts,
                maxAttempts),
            FailureClassification.Timeout => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveCardHistoryTimeout,
                attempts,
                maxAttempts),
            FailureClassification.Cancelled => text.ResolveCardHistoryCancelled,
            _ => text.ResolveCardHistoryUnknown
        };
    }

    /// <summary>
    /// The longer form of <see cref="CardHistory"/> for the dialog's "What happened" section.
    /// It names the outside condition or the exhausted automatic path in plain language.
    /// </summary>
    public static string History(TaskFailureExplanation? explanation)
    {
        var text = UiText.Failure;
        if (explanation is null)
        {
            return text.ResolveHistoryUnknown;
        }

        var attempts = explanation.Budget.AgentAttempts;
        var maxAttempts = explanation.Budget.MaxAttempts;
        var defaultBranch = string.IsNullOrWhiteSpace(explanation.Branch.ProjectDefaultBranch)
            ? "—"
            : explanation.Branch.ProjectDefaultBranch;

        return explanation.Classification switch
        {
            FailureClassification.Branch when explanation.Cause == "merge_failed" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryMergeFailed,
                defaultBranch,
                attempts,
                maxAttempts),
            FailureClassification.Branch => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryBranch,
                defaultBranch,
                attempts,
                maxAttempts),
            FailureClassification.Code when explanation.Cause == "empty_diff" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryEmptyDiff,
                attempts,
                maxAttempts),
            FailureClassification.Code => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryVerify,
                attempts,
                maxAttempts),
            FailureClassification.Configuration => text.ResolveHistoryConfiguration,
            FailureClassification.Budget => text.ResolveHistoryBudget,
            FailureClassification.Infrastructure => text.ResolveHistoryInfrastructure,
            FailureClassification.Review when explanation.Cause == "review_feedback_split" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryReviewSplit,
                attempts,
                maxAttempts),
            FailureClassification.Review when explanation.Cause == "review_feedback_stalled" => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryReviewStalled,
                attempts,
                maxAttempts),
            FailureClassification.Review => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryReview,
                attempts,
                maxAttempts),
            FailureClassification.Timeout => string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveHistoryTimeout,
                attempts,
                maxAttempts),
            FailureClassification.Cancelled => text.ResolveHistoryCancelled,
            _ => text.ResolveHistoryUnknown
        };
    }

    /// <summary>
    /// The task's goal in one sentence. The title is the task contract; the technical description
    /// is not used as the headline because it is an orchestrator note, often long and truncated.
    /// </summary>
    public static string Goal(TaskCard task) =>
        string.IsNullOrWhiteSpace(task.Title)
            ? UiText.Failure.ResolveNarrativeNoGoal
            : task.Title.Trim().TrimEnd('.') + ".";

    /// <summary>
    /// The card summary: the actual reason, never the generic classification sentence. The title
    /// already carries the goal and the attempts badge carries the budget, so the card only adds
    /// the plain-language cause.
    /// </summary>
    public static string CardSummary(TaskCard task, TaskFailureExplanation? explanation) =>
        explanation is null
            ? UiText.Failure.ResolveFallbackSummary
            : Why(task, explanation);

    /// <summary>
    /// Three sentences for the Resolve dialog: what the task was meant to do, what was tried, and
    /// the actual reason it stopped. It never includes absolute paths, stdout or raw error codes.
    /// </summary>
    public static string Narrative(TaskCard task, TaskFailureExplanation? explanation)
    {
        var text = UiText.Failure;
        var goal = string.Format(CultureInfo.CurrentCulture, text.ResolveNarrativeGoal, Goal(task));
        if (explanation is null)
        {
            return $"{goal} {text.ResolveNarrativeUnknown}";
        }

        var run = explanation.LatestRun;
        var tried = run is null
            ? string.Empty
            : string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveNarrativeTried,
                explanation.Budget.AgentAttempts,
                explanation.Budget.MaxAttempts,
                UiText.Status.RunLabel(run.Status),
                run.Attempt);

        return string.Join(
            " ",
            new[] { goal, tried, Why(task, explanation) }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string Why(TaskCard task, TaskFailureExplanation? explanation)
    {
        var text = UiText.Failure;
        if (explanation is null)
        {
            return text.ResolveNarrativeUnknown;
        }

        if (explanation.Classification == FailureClassification.Branch &&
            explanation.Cause == "worktree_failed")
        {
            return WorktreeWhy(explanation);
        }

        if (explanation.Classification == FailureClassification.Branch &&
            explanation.Cause == "merge_failed")
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                text.ResolveNarrativeMerge,
                DefaultBranch(explanation),
                explanation.Budget.AgentAttempts);
        }

        if (explanation.Classification == FailureClassification.Code &&
            explanation.Cause == "verify_failed")
        {
            return explanation.LatestRun?.VerifyExitCode is { } exit
                ? string.Format(CultureInfo.CurrentCulture, text.ResolveNarrativeVerify, exit)
                : text.ResolveNarrativeVerifyNoExit;
        }

        if (explanation.Classification == FailureClassification.Review)
        {
            var blockers = TopBlockers(explanation);
            return blockers.Length == 0
                ? text.ResolveNarrativeReviewNoBlockers
                : string.Format(CultureInfo.CurrentCulture, text.ResolveNarrativeReview, blockers);
        }

        return History(explanation);
    }

    private static string WorktreeWhy(TaskFailureExplanation explanation)
    {
        // The stop detail is the only persisted place that knows the two branches. Keep the
        // absolute worktree path and the DuplicatePath code out of the human sentence.
        var match = BranchMismatchPattern().Match(explanation.StopDetail ?? string.Empty);
        return match.Success
            ? string.Format(
                CultureInfo.CurrentCulture,
                UiText.Failure.ResolveNarrativeWorktreeBranch,
                match.Groups[1].Value,
                match.Groups[2].Value)
            : UiText.Failure.ResolveNarrativeWorktreeGeneric;
    }

    private static string TopBlockers(TaskFailureExplanation explanation)
    {
        var review = explanation.LatestRun?.Review;
        if (review is null)
        {
            return string.Empty;
        }

        var blockers = review.Findings
            .Where(finding => finding.Severity is ReviewFindingSeverity.Blocker or ReviewFindingSeverity.Major)
            .Select(finding => Excerpt(finding.Message, 140))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Take(2)
            .ToArray();
        if (blockers.Length > 0)
        {
            return string.Join("; ", blockers);
        }

        // A reviewer that returned no typed findings still has a summary/feedback sentence.
        var fallback = string.IsNullOrWhiteSpace(review.Feedback) ? review.Summary : review.Feedback;
        return Excerpt(fallback, 180);
    }

    private static string DefaultBranch(TaskFailureExplanation explanation) =>
        string.IsNullOrWhiteSpace(explanation.Branch.ProjectDefaultBranch)
            ? "dev"
            : explanation.Branch.ProjectDefaultBranch;

    private static Regex BranchMismatchPattern() =>
        BranchMismatch.Value;

    private static readonly Lazy<Regex> BranchMismatch = new(() => new Regex(
        "is on branch '([^']+)', not '([^']+)'",
        RegexOptions.CultureInvariant | RegexOptions.Compiled));

    /// <summary>The excerpt shown in the dialog context; HTML encoding is the renderer's job.</summary>
    public static string Excerpt(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars] + "…";
    }
}
