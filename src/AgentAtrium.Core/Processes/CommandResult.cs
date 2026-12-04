namespace AgentAtrium.Core.Processes;

/// <summary>Outcome of one shell command line execution.</summary>
/// <param name="ExitCode">
/// Exit code of the shell process. Non-zero is a normal result. <c>-1</c> when a timed-out
/// process had not exited after the containment kill.
/// </param>
/// <param name="Stdout">Captured standard output, possibly capped and marked as truncated.</param>
/// <param name="Stderr">Captured standard error, possibly capped and marked as truncated.</param>
/// <param name="Duration">Wall-clock time from process start to the end of output capture.</param>
/// <param name="TimedOut">
/// True when the timeout expired and the shell's process group or job was killed. With the
/// default runner options a background child that outlived the shell is killed too; the
/// fallback without OS containment cannot reach it.
/// </param>
/// <param name="Truncated">True when either stream exceeded the output cap.</param>
/// <param name="InfrastructureFailure">
/// True when the command could not be executed or its result could not be collected because the
/// worker command lane was unavailable or timed out. The supervisor retries this on the
/// infrastructure budget instead of spending an agent attempt.
/// </param>
public sealed record CommandResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration,
    bool TimedOut,
    bool Truncated,
    bool InfrastructureFailure = false)
{
    /// <summary>Appended once to each stream that exceeded the output cap.</summary>
    public const string TruncationMarker = "\n…[truncated]";

    /// <summary>True when the command exited zero and was not stopped by the timeout.</summary>
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}
