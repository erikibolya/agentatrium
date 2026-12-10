using System.Globalization;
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
