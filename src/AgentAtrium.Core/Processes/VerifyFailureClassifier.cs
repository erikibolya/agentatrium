namespace AgentAtrium.Core.Processes;

/// <summary>Whether a failed verify command belongs to the task or to the machine.</summary>
public enum VerifyFailureClass
{
    /// <summary>The command ran and failed on the task's code, tests or configuration.</summary>
    Task,

    /// <summary>The command timed out, the worker lane was unavailable, or an MSBuild file lock stopped it.</summary>
    Infrastructure
}

/// <summary>
/// Classifies a failed verify command. A verify timeout, a worker/command-lane failure or an
/// MSBuild copy failure caused by a stale test host holding a worktree DLL (MSB3026/MSB3027) is
/// infrastructure-shaped: the agent never got a fair verification, so the task is retried on the
/// infrastructure budget and the project loop's failure streak does not stop on it.
/// </summary>
public static class VerifyFailureClassifier
{
    public const string Msb3026Marker = "MSB3026";
    public const string Msb3027Marker = "MSB3027";

    public static VerifyFailureClass Classify(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Succeeded)
        {
            return VerifyFailureClass.Task;
        }

        return result.InfrastructureFailure ||
               result.TimedOut ||
               IsLockedWorktreeOutput(result.Stdout) ||
               IsLockedWorktreeOutput(result.Stderr)
            ? VerifyFailureClass.Infrastructure
            : VerifyFailureClass.Task;
    }

    /// <summary>
    /// True when verify output names an MSBuild copy lock (MSB3026/MSB3027), which happens when a
    /// stale test host still holds a worktree DLL. Also accepts the persisted combined feedback.
    /// </summary>
    public static bool IsLockedWorktreeOutput(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return false;
        }

        return output.Contains(Msb3026Marker, StringComparison.OrdinalIgnoreCase) ||
               output.Contains(Msb3027Marker, StringComparison.OrdinalIgnoreCase);
    }
}
