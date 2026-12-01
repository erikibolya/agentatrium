using System.Diagnostics;
using System.Text;
using AgentAtrium.Core.Processes;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Tests.Fixtures;
using CoreCommandResult = AgentAtrium.Core.Processes.CommandResult;

namespace AgentAtrium.Tests.Processes;

public sealed class ProcessCommandRunnerTests
{
    private const string ChildStartedMarker = "child-started.txt";
    private const string ChildLateMarker = "late-child.txt";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ProcessCommandRunner _runner = new();

    [Fact]
    public void Options_UseContractDefaults()
    {
        var options = new CommandRunnerOptions();

        Assert.Equal("cmd.exe", options.WindowsShell);
        Assert.Equal("/bin/sh", options.UnixShell);
        Assert.Equal(64 * 1024, options.OutputCapBytes);
        Assert.Equal("utf-8", options.OutputEncoding.WebName);
        Assert.Equal(TimeSpan.FromSeconds(5), options.OutputDrainTimeout);
        Assert.Contains("PATH", options.InheritedEnvironmentVariables);

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("SystemRoot", options.InheritedEnvironmentVariables);
            Assert.Contains("COMSPEC", options.InheritedEnvironmentVariables);
            Assert.Contains("APPDATA", options.InheritedEnvironmentVariables);
            Assert.Contains("LOCALAPPDATA", options.InheritedEnvironmentVariables);
            Assert.Contains("ProgramFiles", options.InheritedEnvironmentVariables);
            Assert.Contains("DOTNET_ROOT", options.InheritedEnvironmentVariables);
            Assert.Contains("NUGET_PACKAGES", options.InheritedEnvironmentVariables);
        }
        else
        {
            Assert.Contains("HOME", options.InheritedEnvironmentVariables);
            Assert.Contains("LANG", options.InheritedEnvironmentVariables);
            Assert.Contains("DOTNET_ROOT", options.InheritedEnvironmentVariables);
            Assert.Contains("NUGET_PACKAGES", options.InheritedEnvironmentVariables);
        }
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
    public async Task RunAsync_InvalidTimeoutValue_ThrowsArgumentOutOfRangeException()
    {
        using var directory = new TemporaryDirectory();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _runner.RunAsync(
                "echo hi", directory.Path, TimeSpan.Zero, environment: null, CancellationToken.None));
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
    public async Task RunAsync_Timeout_KillsLiveShellChildAndSetsTimedOut()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "echo parent-started & start \"\" /b cmd /c \"echo child-started>" + ChildStartedMarker + " & ping -n 4 127.0.0.1 >nul & echo late>" + ChildLateMarker + "\" & ping -n 30 127.0.0.1 >nul"
            : "echo parent-started; (echo child-started > " + ChildStartedMarker + "; sleep 3; echo late > " + ChildLateMarker + ") & sleep 30";
        var startedPath = Path.Combine(directory.Path, ChildStartedMarker);
        var latePath = Path.Combine(directory.Path, ChildLateMarker);

        var runTask = _runner.RunAsync(
            command,
            directory.Path,
            TimeSpan.FromMilliseconds(1500),
            environment: null,
            CancellationToken.None);

        // The parent shell is still running when the timeout fires. This covers the live-shell
        // tree kill only; a background child that outlives the shell is not contained (M2.7b).
        var childStarted = await WaitForFileAsync(startedPath, TimeSpan.FromSeconds(5));
        var result = await runTask;

        Assert.True(childStarted, "The child process did not start, so the tree-kill assertion would be vacuous.");
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Contains("parent-started", result.Stdout);
        Assert.InRange(result.Duration.TotalMilliseconds, 300, 10_000);

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(
            File.Exists(latePath),
            "The live-shell timeout left a child process running after the live-shell tree kill.");
    }

    [Fact]
    public async Task RunAsync_ChildHoldingPipes_ReturnsPartialOutputWithinBoundedDrainTimeout()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            OutputDrainTimeout = TimeSpan.FromMilliseconds(500)
        });
        var command = OperatingSystem.IsWindows()
            ? "start \"\" /b cmd /c \"echo partial-output & ping -n 6 127.0.0.1 >nul\" & exit /b 0"
            : "(echo partial-output; sleep 5) &";

        var stopwatch = Stopwatch.StartNew();
        var result = await runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);
        stopwatch.Stop();

        // The background child outlives the shell by design; post-exit containment is descoped to
        // M2.7b. This test only proves the drain stays within its configured bound and keeps the
        // output captured before the shell exited.
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("partial-output", result.Stdout);
        Assert.InRange(stopwatch.Elapsed.TotalMilliseconds, 300, 1200);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringPostExitDrain_ThrowsWithoutHanging()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            OutputDrainTimeout = TimeSpan.FromSeconds(5)
        });
        var command = OperatingSystem.IsWindows()
            ? "start \"\" /b cmd /c \"ping -n 6 127.0.0.1 >nul\" & echo shell-exited>shell-exited.txt & exit /b 0"
            : "sleep 5 & echo shell-exited > shell-exited.txt";
        var shellExitedPath = Path.Combine(directory.Path, "shell-exited.txt");
        using var cancellation = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, cancellation.Token);

        var shellExited = await WaitForFileAsync(shellExitedPath, TimeSpan.FromSeconds(5));
        Assert.True(shellExited, "The shell did not exit before cancellation, so the drain path was not exercised.");

        // The shell is gone; a background child still holds the pipes open. That child is not
        // contained after shell exit (M2.7b). This test only proves cancellation during the
        // post-exit drain is prompt and observable; it does not assert that the child is killed.
        await Task.Delay(100);
        var stopwatch = Stopwatch.StartNew();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Cancellation during drain took {stopwatch.Elapsed}.");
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
    public async Task RunAsync_MergesCallerEnvironmentVariables()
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
    public async Task RunAsync_DoesNotInheritArbitraryHostEnvironment()
    {
        using var directory = new TemporaryDirectory();
        var variable = "ATRIUM_TEST_HOST_SECRET_" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "host-secret-value");

        try
        {
            var command = OperatingSystem.IsWindows()
                ? $"echo [%{variable}%]"
                : $"echo [${variable}]";

            var result = await _runner.RunAsync(
                command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("[", result.Stdout);
            Assert.DoesNotContain("host-secret-value", result.Stdout);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public async Task RunAsync_DotnetCommands_WorkWithDefaultEnvironment()
    {
        using var directory = new TemporaryDirectory();

        var version = await _runner.RunAsync(
            "dotnet --version", directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.True(version.Succeeded, version.ToString());
        Assert.Matches(@"^\d+\.\d+\.\d+", version.Stdout.Trim());

        var locals = await _runner.RunAsync(
            "dotnet nuget locals global-packages --list",
            directory.Path,
            DefaultTimeout,
            environment: null,
            CancellationToken.None);

        Assert.True(locals.Succeeded, locals.ToString());
        Assert.Contains("global-packages:", locals.Stdout);
    }

    [Fact]
    public async Task RunAsync_MinimalDotnetBuild_WorksWithDefaultEnvironment()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(
            Path.Combine(directory.Path, "app.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory.Path, "Program.cs"), "System.Console.WriteLine(\"atrium\");\n");

        var result = await _runner.RunAsync(
            "dotnet build --nologo -v:q",
            directory.Path,
            TimeSpan.FromMinutes(2),
            environment: null,
            CancellationToken.None);

        Assert.True(result.Succeeded, result.ToString());
    }

    [Fact]
    public async Task RunAsync_DefaultEncoding_DecodesUtf8Output()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "powershell -NoProfile -NonInteractive -Command \"$o=[Console]::OpenStandardOutput(); $o.WriteByte([byte]0xC3); $o.WriteByte([byte]0xA9); $o.Flush()\""
            : "printf '\\303\\251'";

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("é", result.Stdout);
    }

    [Fact]
    public async Task RunAsync_OutputEncodingOption_DecodesCustomEncoding()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            OutputEncoding = Encoding.Latin1
        });
        var command = OperatingSystem.IsWindows()
            ? "powershell -NoProfile -NonInteractive -Command \"$o=[Console]::OpenStandardOutput(); $o.WriteByte([byte]0xE9); $o.Flush()\""
            : "printf '\\351'";

        var result = await runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("é", result.Stdout);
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
    public async Task RunAsync_WindowsCommandWithSpacesAndTrailingBackslash_IsPassedVerbatim()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();

        var result = await _runner.RunAsync(
            "echo hello C:\\", directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello C:\\", result.Stdout.Trim());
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
        var missingShell = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "atrium-missing-" + Guid.NewGuid().ToString("N"), "cmd.exe")
            : "/atrium-missing-" + Guid.NewGuid().ToString("N") + "/sh";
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
    public async Task RunAsync_NonCmdWindowsShell_ThrowsTypedException()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            WindowsShell = "powershell.exe"
        });

        var exception = await Assert.ThrowsAsync<CommandExecutionException>(
            () => runner.RunAsync("echo hi", directory.Path, DefaultTimeout, environment: null, CancellationToken.None));

        Assert.Equal(CommandFailureKind.UnsupportedShell, exception.Kind);
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_KillsLiveShellAndThrows()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var stopwatch = Stopwatch.StartNew();

        // The shell itself is still running when cancellation fires; post-exit children are not
        // covered by this test (M2.7b).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runner.RunAsync(command, directory.Path, DefaultTimeout, environment: null, cancellation.Token));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Cancellation took {stopwatch.Elapsed}.");
    }

    private static async Task<bool> WaitForFileAsync(string path, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (File.Exists(path))
            {
                return true;
            }

            await Task.Delay(50);
        }

        return File.Exists(path);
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
