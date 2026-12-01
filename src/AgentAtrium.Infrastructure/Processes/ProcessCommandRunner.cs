using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentAtrium.Core.Processes;

namespace AgentAtrium.Infrastructure.Processes;

/// <summary>
/// Runs a full shell command line as a child process through <c>cmd.exe</c> or <c>/bin/sh</c>,
/// capturing capped standard output and standard error and enforcing a timeout.
/// The child receives only the configured host allow-list plus caller-provided variables.
/// </summary>
public sealed class ProcessCommandRunner : ICommandRunner
{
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

        if (_options.OutputEncoding is null)
        {
            throw new ArgumentException("An output encoding is required.", nameof(CommandRunnerOptions.OutputEncoding));
        }

        if (_options.InheritedEnvironmentVariables is null)
        {
            throw new ArgumentException(
                "An environment allow-list is required.",
                nameof(CommandRunnerOptions.InheritedEnvironmentVariables));
        }

        if (_options.OutputDrainTimeout <= TimeSpan.Zero || _options.OutputDrainTimeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CommandRunnerOptions.OutputDrainTimeout),
                _options.OutputDrainTimeout,
                "The output drain timeout must be positive and at most int.MaxValue milliseconds.");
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

        if (OperatingSystem.IsWindows() && !IsCmdExeCompatible(_options.WindowsShell))
        {
            throw new CommandExecutionException(
                CommandFailureKind.UnsupportedShell,
                commandLine,
                workingDirectory,
                $"The Windows shell '{_options.WindowsShell}' is not cmd.exe-compatible. Configure cmd.exe or a full path to cmd.exe.");
        }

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
            var stdoutStream = process.StandardOutput.BaseStream;
            var stderrStream = process.StandardError.BaseStream;
            var stdoutCapture = new OutputCapture(_options.OutputCapBytes, _options.OutputEncoding);
            var stderrCapture = new OutputCapture(_options.OutputCapBytes, _options.OutputEncoding);
            var stdoutTask = FillCaptureAsync(stdoutStream, stdoutCapture, outputCancellation.Token);
            var stderrTask = FillCaptureAsync(stderrStream, stderrCapture, outputCancellation.Token);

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

            var (stdout, stderr) = await DrainOutputAsync(
                stdoutTask,
                stderrTask,
                stdoutStream,
                stderrStream,
                stdoutCapture,
                stderrCapture,
                outputCancellation,
                _options.OutputDrainTimeout,
                cancellationToken).ConfigureAwait(false);

            if (cancelled || cancellationToken.IsCancellationRequested)
            {
                if (started && !process.HasExited)
                {
                    await KillProcessTreeAsync(process).ConfigureAwait(false);
                }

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
            // ArgumentList lets .NET requote whitespace and double a trailing backslash, which
            // corrupts a cmd.exe command line (for example "echo hello C:\"). The caller already
            // supplies a complete shell command line, so pass it verbatim after the switches.
            startInfo.Arguments = "/d /c " + commandLine;
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(commandLine);
        }

        ApplyEnvironment(startInfo, environment);
        return startInfo;
    }

    private void ApplyEnvironment(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string>? environment)
    {
        // Never inherit the host environment wholesale: a verify command from an agent-modified
        // worktree must not see the app's connection strings, tokens or deployment secrets.
        startInfo.Environment.Clear();

        foreach (var name in _options.InheritedEnvironmentVariables)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                startInfo.Environment[name] = value;
            }
        }

        if (environment is null)
        {
            return;
        }

        foreach (var (key, value) in environment)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("Environment variable names must not be empty.", nameof(environment));
            }

            startInfo.Environment[key] = value;
        }
    }

    private static async Task<(CapturedOutput Stdout, CapturedOutput Stderr)> DrainOutputAsync(
        Task stdoutTask,
        Task stderrTask,
        Stream stdoutStream,
        Stream stderrStream,
        OutputCapture stdoutCapture,
        OutputCapture stderrCapture,
        CancellationTokenSource outputCancellation,
        TimeSpan drainTimeout,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var completed = false;

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask)
                .WaitAsync(drainTimeout, cancellationToken)
                .ConfigureAwait(false);
            completed = true;
        }
        catch (TimeoutException)
        {
            // The total drain budget expired while a descendant held the inherited pipes.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller cancelled while we were draining. Return the partial capture, then let
            // RunAsync kill anything still running and throw the documented cancellation.
        }

        if (!completed)
        {
            outputCancellation.Cancel();
            CloseQuietly(stdoutStream);
            CloseQuietly(stderrStream);

            if (!cancellationToken.IsCancellationRequested)
            {
                // Spend only what is left of the single drain budget, not a fresh timeout per task.
                var remaining = drainTimeout - stopwatch.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.WhenAll(stdoutTask, stderrTask)
                            .WaitAsync(remaining, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Keep the partial capture below.
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Keep the partial capture below; RunAsync throws the cancellation.
                    }
                }
            }
        }

        return (stdoutCapture.Snapshot(), stderrCapture.Snapshot());
    }

    private static async Task FillCaptureAsync(
        Stream stream,
        OutputCapture capture,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];

        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            capture.Append(buffer.AsSpan(0, read));
        }
    }

    private static void CloseQuietly(Stream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The process already closed the pipe.
        }
    }

    private static async Task KillProcessTreeAsync(Process process)
    {
        // Process.Kill(entireProcessTree: true) only sees descendants that are still alive while
        // this shell process is alive. A background child that outlives the shell is NOT contained
        // or guaranteed to be killed. OS-level containment is descoped from M2.7 and tracked as
        // M2.7b: a Windows Job Object and a Unix process group/setsid session.
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // The process exited in between, or the platform refused part of the tree kill.
            // The wait and output drain below are bounded, so this must not hang the caller.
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

    private static bool IsCmdExeCompatible(string shell) =>
        string.Equals(Path.GetFileName(shell), "cmd.exe", StringComparison.OrdinalIgnoreCase);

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

    private sealed class OutputCapture
    {
        private readonly MemoryStream _buffer;
        private readonly Encoding _encoding;
        private readonly int _cap;
        private readonly object _gate = new();
        private bool _truncated;

        public OutputCapture(int cap, Encoding encoding)
        {
            _cap = cap;
            _encoding = encoding;
            _buffer = new MemoryStream(Math.Min(cap, 64 * 1024));
        }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                var remaining = _cap - (int)_buffer.Length;
                if (remaining <= 0)
                {
                    _truncated |= bytes.Length > 0;
                    return;
                }

                if (bytes.Length > remaining)
                {
                    _truncated = true;
                }

                _buffer.Write(bytes[..Math.Min(remaining, bytes.Length)]);
            }
        }

        public CapturedOutput Snapshot()
        {
            lock (_gate)
            {
                return new CapturedOutput(
                    _encoding.GetString(_buffer.GetBuffer(), 0, (int)_buffer.Length),
                    _truncated);
            }
        }
    }

    private readonly record struct CapturedOutput(string Text, bool Truncated);
}
