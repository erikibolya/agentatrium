using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentAtrium.Core.Processes;

namespace AgentAtrium.Infrastructure.Processes;

/// <summary>
/// Runs a full shell command line as a child process through <c>cmd.exe</c> or <c>/bin/sh</c>,
/// capturing capped standard output and standard error and enforcing a timeout.
/// Captured output is decoded as UTF-8.
/// </summary>
public sealed class ProcessCommandRunner : ICommandRunner
{
    // cmd.exe does not understand the backslash escaping that ProcessStartInfo.ArgumentList
    // applies to embedded quotes. Passing a quoted command line directly as an argument therefore
    // corrupts it (for example a repository path with spaces). Each quote is replaced with a
    // reference to a private environment variable that expands back to a quote, so cmd receives
    // the original command line without any argument concatenation on our side.
    private readonly string _windowsQuoteVariable = "__ATRIUM_QUOTE_" + Guid.NewGuid().ToString("N")[..8];

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly CommandRunnerOptions _options;

    public ProcessCommandRunner(CommandRunnerOptions? options = null)
    {
        _options = options ?? new CommandRunnerOptions();

        if (string.IsNullOrWhiteSpace(_options.WindowsShell))
        {
            throw new ArgumentException("A Windows shell is required.", nameof(CommandRunnerOptions.WindowsShell));
        }

        if (string.IsNullOrWhiteSpace(_options.UnixShell))
        {
            throw new ArgumentException("A Unix shell is required.", nameof(CommandRunnerOptions.UnixShell));
        }

        if (_options.OutputCapBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CommandRunnerOptions.OutputCapBytes), _options.OutputCapBytes, "The output cap must be positive.");
        }
    }

    public async Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ValidateTimeout(timeout);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(workingDirectory))
        {
            throw new CommandExecutionException(
                CommandFailureKind.InvalidWorkingDirectory,
                commandLine,
                workingDirectory,
                $"The working directory '{workingDirectory}' does not exist.");
        }

        var startInfo = CreateStartInfo(commandLine, workingDirectory, environment);
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        var started = false;

        try
        {
            try
            {
                if (!process.Start())
                {
                    throw new CommandExecutionException(
                        CommandFailureKind.StartFailed,
                        commandLine,
                        workingDirectory,
                        $"The shell '{startInfo.FileName}' did not start.");
                }

                started = true;
            }
            catch (Exception ex) when (IsStartFailure(ex))
            {
                throw new CommandExecutionException(
                    CommandFailureKind.StartFailed,
                    commandLine,
                    workingDirectory,
                    $"Could not start the shell '{startInfo.FileName}': {ex.Message}",
                    ex);
            }

            // The command may read stdin; an immediate EOF keeps it from waiting for a console.
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process may have exited before we closed the pipe.
            }

            using var outputCancellation = new CancellationTokenSource();
            var stdoutTask = ReadCappedAsync(process.StandardOutput.BaseStream, _options.OutputCapBytes, outputCancellation.Token);
            var stderrTask = ReadCappedAsync(process.StandardError.BaseStream, _options.OutputCapBytes, outputCancellation.Token);

            var timedOut = false;
            var cancelled = false;
            using (var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCancellation.CancelAfter(timeout);

                try
                {
                    await process.WaitForExitAsync(timeoutCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        await KillProcessTreeAsync(process).ConfigureAwait(false);
                    }

                    cancelled = cancellationToken.IsCancellationRequested;
                    timedOut = !cancelled;
                }
            }

            var (stdout, stderr) = await DrainOutputAsync(stdoutTask, stderrTask, outputCancellation).ConfigureAwait(false);

            if (cancelled)
            {
                throw new OperationCanceledException("The command run was cancelled.", cancellationToken);
            }

            return new CommandResult(
                process.HasExited ? process.ExitCode : -1,
                WithTruncationMarker(stdout),
                WithTruncationMarker(stderr),
                stopwatch.Elapsed,
                timedOut,
                stdout.Truncated || stderr.Truncated);
        }
        finally
        {
            if (started && !process.HasExited)
            {
                await KillProcessTreeAsync(process).ConfigureAwait(false);
            }
        }
    }

    private ProcessStartInfo CreateStartInfo(
        string commandLine,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment)
    {
        var isWindows = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? _options.WindowsShell : _options.UnixShell,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (isWindows)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(EncodeWindowsQuotes(commandLine));
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(commandLine);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                if (string.IsNullOrEmpty(key))
                {
                    throw new ArgumentException("Environment variable names must not be empty.", nameof(environment));
                }

                startInfo.Environment[key] = value;
            }
        }

        if (isWindows)
        {
            // Set after the caller's variables so a project cannot override the quote placeholder.
            startInfo.Environment[_windowsQuoteVariable] = "\"";
        }

        return startInfo;
    }

    private string EncodeWindowsQuotes(string commandLine) =>
        commandLine.Replace("\"", "%" + _windowsQuoteVariable + "%", StringComparison.Ordinal);

    private static async Task<(CapturedOutput Stdout, CapturedOutput Stderr)> DrainOutputAsync(
        Task<CapturedOutput> stdoutTask,
        Task<CapturedOutput> stderrTask,
        CancellationTokenSource outputCancellation)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(OutputDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The process tree did not close its pipes. Keep whatever was captured.
            outputCancellation.Cancel();
        }

        return (await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static async Task<CapturedOutput> ReadCappedAsync(
        Stream stream,
        int cap,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var captured = new MemoryStream(Math.Min(cap, 64 * 1024));
        var truncated = false;

        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            var remaining = cap - (int)captured.Length;
            if (remaining > 0)
            {
                captured.Write(buffer, 0, Math.Min(remaining, read));
            }

            if (read > remaining)
            {
                truncated = true;
            }
        }

        return new CapturedOutput(Utf8.GetString(captured.GetBuffer(), 0, (int)captured.Length), truncated);
    }

    private static async Task KillProcessTreeAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // The process exited in between, or the platform refused part of the kill. The
            // output drain below is bounded, so this must not hang the caller.
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWaitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Best effort; the caller still gets the partial output and the timeout flag.
        }
    }

    private static string WithTruncationMarker(CapturedOutput output) =>
        output.Truncated ? output.Text + CommandResult.TruncationMarker : output.Text;

    private static bool IsStartFailure(Exception exception) =>
        exception is Win32Exception or InvalidOperationException or PlatformNotSupportedException or FileNotFoundException;

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "The timeout must be positive, at most int.MaxValue milliseconds, or Timeout.InfiniteTimeSpan.");
        }
    }

    private readonly record struct CapturedOutput(string Text, bool Truncated);
}
