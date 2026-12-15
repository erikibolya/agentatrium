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

        string? unixShell = null;
        if (!OperatingSystem.IsWindows())
        {
            unixShell = UnixProcessGroup.ResolveShell(_options.UnixShell);
            if (unixShell is null)
            {
                throw new CommandExecutionException(
                    CommandFailureKind.StartFailed,
                    commandLine,
                    workingDirectory,
                    $"Could not start the shell '{_options.UnixShell}': the file does not exist or is not executable.",
                    new FileNotFoundException(
                        $"The Unix shell '{_options.UnixShell}' does not exist or is not executable.",
                        _options.UnixShell));
            }
        }

        var launch = CreateStartInfo(commandLine, workingDirectory, unixShell, environment);
        var startInfo = launch.StartInfo;
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        var started = false;
        ProcessContainment? containment = null;
        WindowsJobObject.Prepared? preparedWindowsJob = OperatingSystem.IsWindows()
            ? WindowsJobObject.TryPrepare(_options.KillBackgroundChildrenOnExit)
            : null;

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

            // Attach the OS container immediately: a descendant created after this point inherits
            // it. On Windows the job was already created and configured before the process
            // started, so only the assignment itself remains here (the documented race is between
            // CreateProcess returning and this call). On Unix the attachment waits for setsid to
            // take effect inside the child.
            if (preparedWindowsJob is not null)
            {
                containment = preparedWindowsJob.TryAssign(process);
                preparedWindowsJob.Dispose();
                preparedWindowsJob = null;
            }

            containment ??= await ProcessContainment
                .CreateAsync(process, _options, launch.UsesSetSid)
                .ConfigureAwait(false);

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
                    cancelled = cancellationToken.IsCancellationRequested;
                    timedOut = !cancelled;
                    await KillShellAsync(process, containment).ConfigureAwait(false);
                }
            }

            if (!timedOut && !cancelled)
            {
                // The shell exited on its own. With the default options, terminate what it left
                // behind before draining: that closes the inherited pipes and leaves no late
                // writer. With KillBackgroundChildrenOnExit=false the child is left running and
                // the single drain budget below keeps the caller bounded.
                containment.OnShellExited(_options.KillBackgroundChildrenOnExit);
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
                await KillShellAsync(process, containment).ConfigureAwait(false);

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
            preparedWindowsJob?.Dispose();

            if (started && !process.HasExited)
            {
                await KillShellAsync(process, containment).ConfigureAwait(false);
            }

            // Closing the Windows job handle is the last safety net: with the default options it
            // carries KILL_ON_JOB_CLOSE, so even an unexpectedly escaping run cannot leak the
            // tree. With KillBackgroundChildrenOnExit=false the job has no such limit and the
            // background child survives on purpose.
            containment?.Dispose();
        }
    }

    private ShellLaunch CreateStartInfo(
        string commandLine,
        string workingDirectory,
        string? resolvedUnixShell,
        IReadOnlyDictionary<string, string>? environment)
    {
        var isWindows = OperatingSystem.IsWindows();
        var uncWorkingDirectory = isWindows && IsUncPath(workingDirectory);
        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? _options.WindowsShell : resolvedUnixShell ?? _options.UnixShell,
            // cmd.exe refuses a UNC current directory and silently falls back to the Windows
            // directory. pushd maps it to a temporary drive, then the command runs in the real
            // worktree; the process itself must start from a local directory.
            WorkingDirectory = uncWorkingDirectory ? Path.GetTempPath() : workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var usesSetSid = false;

        if (isWindows)
        {
            // ArgumentList lets .NET requote whitespace and double a trailing backslash, which
            // corrupts a cmd.exe command line (for example "echo hello C:\"). The caller already
            // supplies a complete shell command line, so pass it verbatim after the switches.
            startInfo.Arguments = BuildWindowsArguments(commandLine, workingDirectory);
        }
        else
        {
            // Put the shell in its own session and process group. setsid only forks when it is
            // already a process-group leader, which cannot happen for a child Process.Start
            // creates; --wait keeps the exit code and the wait correct even if it ever does.
            var setSid = UnixProcessGroup.ResolveSetSid(_options.UnixSetSidPath);
            if (setSid is not null)
            {
                startInfo.FileName = setSid;
                startInfo.ArgumentList.Add("--wait");
                startInfo.ArgumentList.Add(resolvedUnixShell ?? _options.UnixShell);
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(commandLine);
                usesSetSid = true;
            }
            else
            {
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(commandLine);
            }
        }

        ApplyEnvironment(startInfo, environment);
        return new ShellLaunch(startInfo, usesSetSid);
    }

    internal static string BuildWindowsArguments(string commandLine, string workingDirectory) =>
        IsUncPath(workingDirectory)
            ? "/d /c pushd \"" + workingDirectory + "\" && " + commandLine
            : "/d /c " + commandLine;

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal);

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

        // .NET SDK first-run appends <DOTNET_CLI_HOME>\.dotnet\tools to the persistent Windows user
        // PATH for every new home directory (dotnet/sdk#56512). Isolated worktree/temp homes would
        // otherwise grow HKCU\Environment\Path until Windows cannot start processes at all. Every
        // child command is isolated from the host user PATH, so never persist global tools there.
        startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";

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

        // Enforced after the caller's environment too: an agent-controlled verify command cannot
        // re-enable the global tools PATH write for its isolated DOTNET_CLI_HOME.
        startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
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

    private static async Task KillShellAsync(Process process, ProcessContainment? containment)
    {
        // The containment kills the private session/process group or job, so descendants that
        // outlived the shell are reached too. Without containment this is the pre-M2.7b live-tree
        // kill, which cannot see orphaned children.
        if (containment is not null)
        {
            containment.Kill();
        }
        else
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
                // The process exited in between, or the platform refused part of the tree kill.
            }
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

    /// <summary>
    /// Keeps the most recent <c>cap</c> bytes of a stream. A build can emit tens of thousands of
    /// NuGet audit warnings before the failing test, so keeping the first bytes would hide the real
    /// error. The ring buffer drops the oldest bytes, sets <see cref="CapturedOutput.Truncated"/>
    /// and leaves the caller free to filter warnings from the retained tail.
    /// </summary>
    private sealed class OutputCapture
    {
        private readonly byte[] _buffer;
        private readonly Encoding _encoding;
        private readonly int _cap;
        private readonly object _gate = new();
        private int _start;
        private int _count;
        private bool _truncated;

        public OutputCapture(int cap, Encoding encoding)
        {
            _cap = cap;
            _encoding = encoding;
            _buffer = new byte[cap];
        }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (bytes.Length == 0)
                {
                    return;
                }

                if (bytes.Length >= _cap)
                {
                    // The latest chunk alone fills the window; everything before it is gone.
                    bytes[^_cap..].CopyTo(_buffer);
                    _start = 0;
                    _count = _cap;
                    _truncated = true;
                    return;
                }

                var free = _cap - _count;
                if (bytes.Length > free)
                {
                    // Drop just enough of the oldest bytes so the newest chunk fits.
                    var drop = bytes.Length - free;
                    _start = (_start + drop) % _cap;
                    _count -= drop;
                    _truncated = true;
                }

                var write = (_start + _count) % _cap;
                var first = Math.Min(bytes.Length, _cap - write);
                bytes[..first].CopyTo(_buffer.AsSpan(write));
                if (first < bytes.Length)
                {
                    bytes[first..].CopyTo(_buffer);
                }

                _count += bytes.Length;
            }
        }

        public CapturedOutput Snapshot()
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    return new CapturedOutput(string.Empty, _truncated);
                }

                var text = _count == _cap && _start == 0
                    ? _encoding.GetString(_buffer, 0, _count)
                    : ReadInOrder();
                return new CapturedOutput(text, _truncated);
            }
        }

        private string ReadInOrder()
        {
            if (_start + _count <= _cap)
            {
                return _encoding.GetString(_buffer, _start, _count);
            }

            var tail = _cap - _start;
            var bytes = new byte[_count];
            _buffer.AsSpan(_start, tail).CopyTo(bytes);
            _buffer.AsSpan(0, _count - tail).CopyTo(bytes.AsSpan(tail));
            return _encoding.GetString(bytes);
        }
    }

    private readonly record struct CapturedOutput(string Text, bool Truncated);

    private readonly record struct ShellLaunch(ProcessStartInfo StartInfo, bool UsesSetSid);
}
