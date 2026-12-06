using AgentAtrium.Core.Domain;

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
        TaskStopReason.MaxAttempts => "Attempt budget exhausted",
        TaskStopReason.VerifyFailed => "Verify failed",
        TaskStopReason.WorktreeFailed => "Worktree failed",
        TaskStopReason.OpenCodeFailed => "OpenCode failed",
        TaskStopReason.Timeout => "Run timed out",
        TaskStopReason.Cancelled => "Cancelled",
        TaskStopReason.HumanBlocked => "Configuration blocked",
        TaskStopReason.EmptyDiff => "Empty diff",
        TaskStopReason.SessionDirectory => "Session directory",
        TaskStopReason.ReviewMergeFailed => "Merge failed",
        TaskStopReason.None => "Stopped",
        _ => "Blocked"
    };

    /// <summary>The durable code shown in small type; empty when the row has no reason.</summary>
    public static string Code(TaskStopReason? reason) =>
        reason is { } value && value != TaskStopReason.None ? value.ToString() : string.Empty;
}
