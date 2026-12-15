using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// One human-readable label for a task's persisted <see cref="TaskStopReason"/>. The enum name is
/// the durable code; the board shows the label next to it so a stopped queue explains itself
/// without a lookup table in the reader's head.
/// </summary>
public static class StopReasonDisplay
{
    public static string Label(TaskStopReason? reason) => reason switch
    {
        TaskStopReason.MaxAttempts => UiText.Status.StopMaxAttempts,
        TaskStopReason.VerifyFailed => UiText.Status.StopVerifyFailed,
        TaskStopReason.WorktreeFailed => UiText.Status.StopWorktreeFailed,
        TaskStopReason.OpenCodeFailed => UiText.Status.StopOpenCodeFailed,
        TaskStopReason.Timeout => UiText.Status.StopTimeout,
        TaskStopReason.Cancelled => UiText.Status.StopCancelled,
        TaskStopReason.HumanBlocked => UiText.Status.StopHumanBlocked,
        TaskStopReason.EmptyDiff => UiText.Status.StopEmptyDiff,
        TaskStopReason.SessionDirectory => UiText.Status.StopSessionDirectory,
        TaskStopReason.ReviewMergeFailed => UiText.Status.StopReviewMergeFailed,
        TaskStopReason.ReviewCheckoutNotReady => UiText.Status.StopReviewCheckoutNotReady,
        TaskStopReason.ReviewerConfigFailed => UiText.Status.StopReviewerConfigFailed,
        TaskStopReason.AutonomySessionEnded => UiText.Status.StopAutonomySessionEnded,
        TaskStopReason.ReviewFeedbackSplit => UiText.Status.StopReviewFeedbackSplit,
        TaskStopReason.ReviewFeedbackStalled => UiText.Status.StopReviewFeedbackStalled,
        TaskStopReason.Superseded => UiText.Status.StopSuperseded,
        TaskStopReason.None => UiText.Status.StopNone,
        _ => UiText.Status.StopOther
    };

    /// <summary>The durable code shown in small type; empty when the row has no reason.</summary>
    public static string Code(TaskStopReason? reason) =>
        reason is { } value && value != TaskStopReason.None ? value.ToString() : string.Empty;
}
