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
    /// A non-zero exit code is data, not an exception.<br/>
    /// The shell is contained by an OS mechanism: a process group/session on Unix
    /// (<c>setsid</c>) and a Job Object on Windows. The timeout and caller cancellation kill the
    /// group or job (SIGKILL / <c>TerminateJobObject</c>), so a background child that outlives the
    /// shell is killed too. When the OS container cannot be attached (for example <c>setsid</c> is
    /// missing) the runner falls back to <c>Process.Kill(entireProcessTree: true)</c> on the live
    /// tree and cannot reach a child that outlived the shell; see <c>docs/TESTING.md</c>. With the
    /// default <see cref="CommandRunnerOptions.KillBackgroundChildrenOnExit"/>, a child that
    /// outlives a normally exiting shell is killed as well; the option exists only for commands
    /// that intentionally start a long-running server. Partial output and a <c>-1</c> exit code
    /// may be returned with <see cref="CommandResult.TimedOut"/> set.<br/>
    /// The child receives only <see cref="CommandRunnerOptions.InheritedEnvironmentVariables"/>
    /// from the host plus <paramref name="environment"/>; the rest of the app environment is not
    /// inherited. This filters environment variables only; filesystem and network access are not
    /// isolated, and a Unix descendant that calls <c>setsid</c>/<c>setpgid</c> itself leaves the
    /// containment group.
    /// </remarks>
    /// <param name="commandLine">A full shell command line, quoted for the host shell.</param>
    /// <param name="workingDirectory">An existing directory the command runs in.</param>
    /// <param name="timeout">Maximum run time. <see cref="Timeout.InfiniteTimeSpan"/> disables it.</param>
    /// <param name="environment">
    /// Optional variables merged into the filtered child environment, after the host allow-list.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the run and kills the contained shell process group or job, including descendants
    /// that outlived the shell when containment is available.
    /// </param>
    /// <exception cref="CommandExecutionException">
    /// The working directory does not exist, the Windows shell is not cmd.exe-compatible, or the
    /// shell process cannot be started.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled; the contained process tree was killed.
    /// </exception>
    Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);
}
