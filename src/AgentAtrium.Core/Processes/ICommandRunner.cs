namespace AgentAtrium.Core.Processes;

/// <summary>
/// Executes a project's setup or verify command line through the platform shell.
/// </summary>
public interface ICommandRunner
{
    /// <summary>
    /// Runs <paramref name="commandLine"/> in <paramref name="workingDirectory"/> through
    /// <c>cmd.exe /d /c</c> on Windows or <c>/bin/sh -c</c> on Unix.
    /// </summary>
    /// <remarks>
    /// The command line is evaluated by the host shell and is therefore host-specific.
    /// A non-zero exit code is data, not an exception. When the timeout expires, the runner kills
    /// the live shell and its descendants while the shell is running (best effort). A background
    /// child that outlives the shell is **not** contained or guaranteed to be killed; this is a
    /// known limitation tracked as M2.7b (Windows Job Object / Unix process group). Partial output
    /// and a <c>-1</c> exit code may be returned with <see cref="CommandResult.TimedOut"/> set.<br/>
    /// The child receives only <see cref="CommandRunnerOptions.InheritedEnvironmentVariables"/>
    /// from the host plus <paramref name="environment"/>; the rest of the app environment is not
    /// inherited. This filters environment variables only; filesystem and network access are not
    /// isolated.
    /// </remarks>
    /// <param name="commandLine">A full shell command line, quoted for the host shell.</param>
    /// <param name="workingDirectory">An existing directory the command runs in.</param>
    /// <param name="timeout">Maximum run time. <see cref="Timeout.InfiniteTimeSpan"/> disables it.</param>
    /// <param name="environment">
    /// Optional variables merged into the filtered child environment, after the host allow-list.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the run and kills the live shell process tree (best effort; post-exit children are
    /// not contained).
    /// </param>
    /// <exception cref="CommandExecutionException">
    /// The working directory does not exist, the Windows shell is not cmd.exe-compatible, or the
    /// shell process cannot be started.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled; the live shell process tree was killed
    /// on a best-effort basis.
    /// </exception>
    Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);
}
