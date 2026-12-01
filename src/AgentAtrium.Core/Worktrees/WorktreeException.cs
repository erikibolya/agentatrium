namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// A worktree operation failed. The typed <see cref="Reason"/> is what the supervisor persists;
/// <see cref="GitStderr"/> keeps git's own diagnostic so a failure is not reduced to a guess.
/// </summary>
public sealed class WorktreeException : Exception
{
    public WorktreeException(
        WorktreeFailureReason reason,
        string message,
        string? gitStderr = null,
        string? gitStdout = null,
        int? exitCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
        GitStderr = gitStderr ?? string.Empty;
        GitStdout = gitStdout ?? string.Empty;
        ExitCode = exitCode;
    }

    public WorktreeFailureReason Reason { get; }

    /// <summary>Standard error of the git command that failed; empty when no command ran.</summary>
    public string GitStderr { get; }

    /// <summary>Standard output of the git command that failed; empty when no command ran.</summary>
    public string GitStdout { get; }

    /// <summary>Exit code of the git command that failed; null when no command ran.</summary>
    public int? ExitCode { get; }
}
