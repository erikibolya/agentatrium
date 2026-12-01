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
    /// A non-zero exit code is data, not an exception. When the timeout expires the whole process
    /// tree is killed (best effort) and the partial output and <c>-1</c> exit code may be returned
    /// with <see cref="CommandResult.TimedOut"/> set.<br/>
    /// The child receives only <see cref="CommandRunnerOptions.InheritedEnvironmentVariables"/>
    /// from the host plus <paramref name="environment"/>; the rest of the app environment is not
    /// inherited.
    /// </remarks>
    /// <param name="commandLine">A full shell command line, quoted for the host shell.</param>
    /// <param name="workingDirectory">An existing directory the command runs in.</param>
    /// <param name="timeout">Maximum run time. <see cref="Timeout.InfiniteTimeSpan"/> disables it.</param>
    /// <param name="environment">
    /// Optional variables merged into the isolated child environment, after the host allow-list.
    /// </param>
    /// <param name="cancellationToken">Cancels the run and kills the process tree.</param>
    /// <exception cref="CommandExecutionException">
    /// The working directory does not exist, the Windows shell is not cmd.exe-compatible, or the
    /// shell process cannot be started.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled; the process tree was killed.
    /// </exception>
    Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);
}
