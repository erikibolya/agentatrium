namespace AgentAtrium.Core.Processes;

/// <summary>The disposition of one failed verify command.</summary>
public enum VerifyFailureClass
{
    /// <summary>The command succeeded; there is nothing to classify.</summary>
    Succeeded,

    /// <summary>
    /// The task never got a fair verify attempt: the worker/OpenCode lane disappeared, or an
    /// orphaned test host kept a worktree DLL locked so the build could not copy it. This is
    /// retried on the infrastructure budget and does not spend an agent attempt.
    /// </summary>
    Infrastructure,

    /// <summary>A real compile, build or test failure that belongs to the task.</summary>
    VerifyFailed
}

/// <summary>
/// Classifies a failed verify command before the supervisor persists it. A stale <c>testhost</c>
/// keeps a run worktree's <c>bin</c> DLL open, so the next build fails while MSBuild copies it
/// (MSB3026/MSB3027). That failure says nothing about the code the builder wrote: the lock is
/// infrastructure and the task must go back to Ready without spending an agent attempt. The same
/// is true when the worker lane vanished before it could run the command.
/// </summary>
/// <remarks>
/// Only the MSBuild lock codes and the worker-lane marker are infrastructure. A compiler error, a
/// failing test, or a test timeout stays <see cref="VerifyFailureClass.VerifyFailed"/> so the
/// builder receives the real feedback. Keeping this classification in Core lets the executor and
/// the tests share one definition instead of matching strings in two places.
/// </remarks>
public static class VerifyFailureClassifier
{
    /// <summary>MSBuild's "could not copy because the file is locked" warning/error code.</summary>
    public const string LockCopyCode = "MSB3026";

    /// <summary>MSBuild's "could not copy the file" error code.</summary>
    public const string LockCopyErrorCode = "MSB3027";

    /// <summary>True when the command result is a stale testhost/DLL lock.</summary>
    public static bool IsStaleTestHostLock(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return IsStaleTestHostLock(result.Stdout, result.Stderr);
    }

    /// <summary>
    /// True when either stream carries an MSB3026/MSB3027 lock because a process (normally an
    /// orphaned <c>testhost</c>) still holds a worktree DLL. The codes are the only signal used;
    /// ordinary compiler "file not found" errors never match.
    /// </summary>
    public static bool IsStaleTestHostLock(string? stdout, string? stderr) =>
        ContainsCode(stdout, LockCopyCode) ||
        ContainsCode(stderr, LockCopyCode) ||
        ContainsCode(stdout, LockCopyErrorCode) ||
        ContainsCode(stderr, LockCopyErrorCode);

    /// <summary>Classifies one verify command result.</summary>
    public static VerifyFailureClass Classify(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Succeeded)
        {
            return VerifyFailureClass.Succeeded;
        }

        // A worker or OpenCode lane that disappeared before the command could run is the same
        // class of failure: the task never got its verify attempt.
        if (result.InfrastructureFailure || IsStaleTestHostLock(result))
        {
            return VerifyFailureClass.Infrastructure;
        }

        return VerifyFailureClass.VerifyFailed;
    }

    /// <summary>
    /// The precise reason written to <c>Run.FailureReason</c> for a classified failure. A success
    /// returns null because no failure reason is written.
    /// </summary>
    public static AgentAtrium.Core.Domain.RunFailureReason? FailureReason(
        VerifyFailureClass classification) => classification switch
    {
        VerifyFailureClass.Infrastructure => AgentAtrium.Core.Domain.RunFailureReason.Infrastructure,
        VerifyFailureClass.VerifyFailed => AgentAtrium.Core.Domain.RunFailureReason.VerifyFailed,
        _ => null
    };

    private static bool ContainsCode(string? text, string code) =>
        !string.IsNullOrEmpty(text) &&
        text.Contains(code, StringComparison.OrdinalIgnoreCase);
}
