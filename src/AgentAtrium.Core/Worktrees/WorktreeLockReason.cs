namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// The git worktree lock reason AgentAtrium uses for an active task checkout. A worktree locked
/// with <c>active task &lt;task-id&gt;</c> belongs to that task; recovery may release it for the
/// same task, but must never unlock a checkout that is actively owned by another task.
/// </summary>
public static class WorktreeLockReason
{
    public const string ActiveTaskPrefix = "active task ";

    /// <summary>Builds the lock reason recorded for an active task worktree.</summary>
    public static string ActiveTask(Guid taskId) =>
        ActiveTaskPrefix + taskId.ToString("D");

    /// <summary>
    /// Reads the task id from an <c>active task &lt;id&gt;</c> lock reason. Returns false for any
    /// other lock reason, including an unqualified or human lock, so callers never unlock one by
    /// guesswork.
    /// </summary>
    public static bool TryReadActiveTaskId(string? reason, out Guid taskId)
    {
        taskId = default;
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        var trimmed = reason.Trim();
        if (!trimmed.StartsWith(ActiveTaskPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = trimmed[ActiveTaskPrefix.Length..].TrimStart();
        var end = token.IndexOfAny([' ', '\t', '\r', '\n']);
        if (end >= 0)
        {
            token = token[..end];
        }

        return token.Length > 0 && Guid.TryParse(token, out taskId);
    }

    /// <summary>True when <paramref name="reason"/> is an active-task lock for this task.</summary>
    public static bool IsActiveTaskFor(string? reason, Guid taskId) =>
        TryReadActiveTaskId(reason, out var owner) && owner == taskId;
}
