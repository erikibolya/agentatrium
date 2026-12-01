using AgentAtrium.Core.Processes;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Tests.Fixtures;
using CoreCommandResult = AgentAtrium.Core.Processes.CommandResult;

namespace AgentAtrium.Tests.Processes;

public sealed class ProcessCommandRunnerTests
{
    private const string ChildMarker = "late-child.txt";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ProcessCommandRunner _runner = new();

    [Fact]
    public void Options_UseContractDefaults()
    {
        var options = new CommandRunnerOptions();

        Assert.Equal("cmd.exe", options.WindowsShell);
        Assert.Equal("/bin/sh", options.UnixShell);
        Assert.Equal(64 * 1024, options.OutputCapBytes);
    }

    [Fact]
    public async Task RunAsync_ExitZero_CapturesStdoutWithoutThrowing()
    {
        using var directory = new TemporaryDirectory();

        var result = await _runner.RunAsync(
            "echo atrium-ok", directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Succeeded);
        Assert.Equal("atrium-ok", result.Stdout.Trim());
        Assert.Equal(string.Empty, result.Stderr.Trim());
        Assert.False(result.TimedOut);
        Assert.False(result.Truncated);
        Assert.True(result.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_IsReturnedWithCapturedStderr()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "echo failure-detail 1>&2 & exit /b 3"
            : "echo failure-detail >&2; exit 3";

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Contains("failure-detail", result.Stderr);
    }

    [Fact]
    public async Task RunAsync_Timeout_KillsChildProcessAndSetsTimedOut()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "echo started & start \"\" /b cmd /c \"ping -n 3 127.0.0.1 >nul & echo late>" + ChildMarker + "\" & ping -n 30 127.0.0.1 >nul"
            : "echo started; (sleep 2; echo late > " + ChildMarker + ") & sleep 30";

        var result = await _runner.RunAsync(
            command,
            directory.Path,
            TimeSpan.FromMilliseconds(700),
            environment: null,
            CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Contains("started", result.Stdout);
        Assert.InRange(result.Duration.TotalMilliseconds, 300, 10_000);

        // If the child survived the tree kill, it would create the marker a couple of seconds later.
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(
            File.Exists(Path.Combine(directory.Path, ChildMarker)),
            "The timed-out command left a child process running.");
    }

    [Fact]
    public async Task RunAsync_LargeStdoutAndStderr_TruncatesEachStreamWithMarker()
    {
        using var directory = new TemporaryDirectory();
        var cap = new CommandRunnerOptions().OutputCapBytes;
        var command = OperatingSystem.IsWindows()
            ? "powershell -NoProfile -NonInteractive -Command \"[Console]::Out.Write('x' * 100000); [Console]::Error.Write('y' * 100000)\""
            : "head -c 100000 /dev/zero | tr '\\0' x; head -c 100000 /dev/zero | tr '\\0' y >&2";

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Truncated);
        Assert.EndsWith(CoreCommandResult.TruncationMarker, result.Stdout);
        Assert.EndsWith(CoreCommandResult.TruncationMarker, result.Stderr);
        Assert.InRange(result.Stdout.Length, cap, cap + CoreCommandResult.TruncationMarker.Length);
        Assert.InRange(result.Stderr.Length, cap, cap + CoreCommandResult.TruncationMarker.Length);
        Assert.Contains(new string('x', 100), result.Stdout);
        Assert.Contains(new string('y', 100), result.Stderr);
    }

    [Fact]
    public async Task RunAsync_UsesWorkingDirectory()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows() ? "cd" : "pwd";

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(
            string.Equals(
                Path.GetFullPath(directory.Path),
                Path.GetFullPath(result.Stdout.Trim()),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            $"Expected '{directory.Path}' but the command reported '{result.Stdout.Trim()}'.");
    }

    [Fact]
    public async Task RunAsync_MergesEnvironmentVariables()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "echo \"%ATRIUM_TEST_VALUE%\""
            : "echo \"$ATRIUM_TEST_VALUE\"";
        var environment = new Dictionary<string, string>
        {
            ["ATRIUM_TEST_VALUE"] = "env-value-42"
        };

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("env-value-42", result.Stdout);
    }

    [Fact]
    public async Task RunAsync_QuotedArguments_ReachTheShellIntact()
    {
        using var directory = new TemporaryDirectory();

        var result = await _runner.RunAsync(
            "echo \"hello atrium\"", directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        // cmd.exe's echo builtin prints the quotes; a POSIX shell consumes them as grouping.
        var expected = OperatingSystem.IsWindows() ? "\"hello atrium\"" : "hello atrium";
        Assert.Equal(expected, result.Stdout.Trim());
    }

    [Fact]
    public async Task RunAsync_RepositoryPathWithSpaces_RunsVerifyCommandLine()
    {
        using var repository = new ToyRepoFixture("toy repo " + Guid.NewGuid().ToString("N"));
        Assert.Contains(" ", repository.Path);

        var before = await _runner.RunAsync(
            repository.VerifyCommandLine,
            repository.Path,
            DefaultTimeout,
            environment: null,
            CancellationToken.None);

        Assert.False(before.Succeeded);
        Assert.Equal(1, before.ExitCode);
        Assert.Contains("missing verified.marker", before.Stderr);

        repository.WriteFile("verified.marker", "verified\n");

        var after = await _runner.RunAsync(
            repository.VerifyCommandLine,
            repository.Path,
            DefaultTimeout,
            environment: null,
            CancellationToken.None);

        Assert.True(after.Succeeded, after.ToString());
        Assert.Contains("verified", after.Stdout);
    }

    [Fact]
    public async Task RunAsync_MissingWorkingDirectory_ThrowsTypedException()
    {
        var missing = Path.Combine(Path.GetTempPath(), "atrium-missing-" + Guid.NewGuid().ToString("N"));

        var exception = await Assert.ThrowsAsync<CommandExecutionException>(
            () => _runner.RunAsync("echo hi", missing, DefaultTimeout, environment: null, CancellationToken.None));

        Assert.Equal(CommandFailureKind.InvalidWorkingDirectory, exception.Kind);
        Assert.Equal(missing, exception.WorkingDirectory);
        Assert.Equal("echo hi", exception.CommandLine);
    }

    [Fact]
    public async Task RunAsync_MissingShell_ThrowsTypedException()
    {
        using var directory = new TemporaryDirectory();
        var missingShell = "atrium-shell-" + Guid.NewGuid().ToString("N");
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            WindowsShell = missingShell,
            UnixShell = missingShell
        });

        var exception = await Assert.ThrowsAsync<CommandExecutionException>(
            () => runner.RunAsync("echo hi", directory.Path, DefaultTimeout, environment: null, CancellationToken.None));

        Assert.Equal(CommandFailureKind.StartFailed, exception.Kind);
        Assert.NotNull(exception.InnerException);
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_KillsProcessAndThrows()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runner.RunAsync(command, directory.Path, DefaultTimeout, environment: null, cancellation.Token));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Cancellation took {stopwatch.Elapsed}.");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = Directory.CreateTempSubdirectory("atrium-command-runner-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                // Best effort: a leftover temp directory must not fail a test.
            }
        }
    }
}
