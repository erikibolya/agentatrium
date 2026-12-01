namespace AgentAtrium.Core.Processes;

/// <summary>
/// Executes a project's setup or verify command line through the platform shell.
/// </summary>
public interface ICommandRunner
{
    /// <summary>
    /// Runs <paramref name="commandLine"/> in <paramref name="workingDirectory"/> through
    /// <c>cmd.exe /c</c> on Windows or <c>/bin/sh -c</c> on Unix.
    /// </summary>
    /// <remarks>
    /// A non-zero exit code is data, not an exception. When the timeout expires the whole process
    /// tree is killed and the partial output is returned with <see cref="CommandResult.TimedOut"/> set.
    /// </remarks>
    /// <param name="commandLine">A full shell command line, quoted for the target shell.</param>
    /// <param name="workingDirectory">An existing directory the command runs in.</param>
    /// <param name="timeout">Maximum run time. <see cref="Timeout.InfiniteTimeSpan"/> disables it.</param>
    /// <param name="environment">Optional variables merged into the child environment.</param>
    /// <param name="cancellationToken">Cancels the run and kills the process tree.</param>
    /// <exception cref="CommandExecutionException">
    /// The working directory does not exist or the shell process cannot be started.
    /// </exception>
    Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);
}
