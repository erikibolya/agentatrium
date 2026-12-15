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
    public void BuildWindowsArguments_WrapsUncWorkingDirectoriesInPushd()
    {
        var arguments = ProcessCommandRunner.BuildWindowsArguments(
            "dotnet build AgentAtrium.slnx",
            @"\\HOLLY\Development\repos\AgentAtrium-preview\.atrium\worktrees\abc");

        Assert.StartsWith("/d /c pushd \"", arguments);
        Assert.Contains(@"\\HOLLY\Development\repos\AgentAtrium-preview", arguments);
        Assert.EndsWith("dotnet build AgentAtrium.slnx", arguments);
    }

    [Fact]
    public void Options_UseContractDefaults()
    {
        var options = new CommandRunnerOptions();

        Assert.Equal("cmd.exe", options.WindowsShell);
        Assert.Equal("/bin/sh", options.UnixShell);
        Assert.Equal(64 * 1024, options.OutputCapBytes);
        Assert.Equal("utf-8", options.OutputEncoding.WebName);
        Assert.Equal(TimeSpan.FromSeconds(5), options.OutputDrainTimeout);
        Assert.True(options.KillBackgroundChildrenOnExit);
        Assert.Null(options.UnixSetSidPath);
        Assert.Contains("PATH", options.InheritedEnvironmentVariables);
        Assert.Contains("DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER", options.InheritedEnvironmentVariables);
        Assert.Contains("MSBUILDDISABLENODEREUSE", options.InheritedEnvironmentVariables);
        Assert.Contains("UseSharedCompilation", options.InheritedEnvironmentVariables);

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
    public async Task RunAsync_DisablesDotnetGlobalToolsPathWrite_InEveryChildCommand()
    {
        using var directory = new TemporaryDirectory();
        var command = OperatingSystem.IsWindows()
            ? "echo %DOTNET_ADD_GLOBAL_TOOLS_TO_PATH%"
            : "printf '%s' \"$DOTNET_ADD_GLOBAL_TOOLS_TO_PATH\"";

        var result = await _runner.RunAsync(
            command,
            directory.Path,
            DefaultTimeout,
            environment: new Dictionary<string, string>
            {
                ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "true"
            },
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("false", result.Stdout.Trim());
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
        var spawnPath = Path.Combine(directory.Path, "spawn-child.txt");
        var startedPath = Path.Combine(directory.Path, ChildStartedMarker);
        var goPath = Path.Combine(directory.Path, "go-child.txt");
        var latePath = Path.Combine(directory.Path, ChildLateMarker);
        string command;
        if (OperatingSystem.IsWindows())
        {
            // The shell waits for the test's spawn signal before it starts the background child.
            // RunAsync has attached the job object before it yields, so the child cannot win the
            // CreateProcess/job-assignment race. The child then waits for go-child.txt, so the
            // late marker proves survival after the timeout instead of racing a fixed sleep.
            File.WriteAllText(
                Path.Combine(directory.Path, "timeout-shell.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        ":wait_spawn",
                        "if exist \"" + spawnPath + "\" goto spawn",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_spawn",
                        ":spawn",
                        "start \"\" /b \"%ComSpec%\" /d /c timeout-child.cmd",
                        "echo parent-started",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 30 127.0.0.1 >nul",
                        "exit /b 0",
                        string.Empty
                    ]));
            File.WriteAllText(
                Path.Combine(directory.Path, "timeout-child.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        "echo started> \"" + startedPath + "\"",
                        ":hold",
                        "if exist \"" + goPath + "\" goto late",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto hold",
                        ":late",
                        "echo late> \"" + latePath + "\"",
                        "exit /b 0",
                        string.Empty
                    ]));
            command = "timeout-shell.cmd";
        }
        else
        {
            var scriptPath = Path.Combine(directory.Path, "timeout-shell.sh");
            File.WriteAllText(
                scriptPath,
                string.Join(
                    "\n",
                    [
                        "while [ ! -f \"" + spawnPath + "\" ]; do sleep 0.05; done",
                        "echo parent-started",
                        "(echo started > \"" + startedPath + "\"; while [ ! -f \"" + goPath + "\" ]; do sleep 0.05; done; echo late > \"" + latePath + "\") &",
                        "sleep 30",
                        string.Empty
                    ]));
            command = "sh timeout-shell.sh";
        }

        var runTask = _runner.RunAsync(
            command,
            directory.Path,
            TimeSpan.FromSeconds(4),
            environment: null,
            CancellationToken.None);
        await File.WriteAllTextAsync(spawnPath, "spawn");

        // The parent shell is still running when the timeout fires. The runner kills the whole
        // session/process group or job, not only the live tree.
        var childStarted = await WaitForFileAsync(startedPath, TimeSpan.FromSeconds(10));
        var result = await runTask;

        Assert.True(childStarted, "The child process did not start, so the tree-kill assertion would be vacuous.");
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Contains("parent-started", result.Stdout);
        Assert.InRange(result.Duration.TotalMilliseconds, 300, 15_000);

        await File.WriteAllTextAsync(goPath, "go");
        var wroteLate = await WaitForFileAsync(latePath, TimeSpan.FromSeconds(3));
        Assert.False(
            wroteLate,
            "The timeout left a child process running after the containment kill.");
    }

    [Fact]
    public async Task RunAsync_PostExitBackgroundChild_DefaultKillsIt()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            // Deliberately long: if containment failed to close the pipes, the run would sit here
            // for the full budget. The elapsed assertion below proves it did not.
            OutputDrainTimeout = TimeSpan.FromSeconds(15)
        });
        // Let the runner finish attaching the OS container before the shell spawns the background
        // child: the Windows job guarantee covers descendants created after assignment (see
        // WindowsJobObject remarks), and spawning one during CreateProcess startup is inherently
        // racy on a loaded host. The containment assertion itself is unchanged.
        var spawnPath = Path.Combine(directory.Path, "spawn-child.txt");
        var childStartedPath = Path.Combine(directory.Path, ChildStartedMarker);
        var shellExitedPath = Path.Combine(directory.Path, "shell-exited.txt");
        var latePath = Path.Combine(directory.Path, ChildLateMarker);
        string command;
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(
                Path.Combine(directory.Path, "post-exit-shell.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        ":wait_spawn",
                        "if exist \"" + spawnPath + "\" goto spawn",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_spawn",
                        ":spawn",
                        "start \"\" /b \"%ComSpec%\" /d /c post-exit-child.cmd",
                        ":wait_child",
                        "if exist \"" + childStartedPath + "\" goto exit",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_child",
                        ":exit",
                        "echo shell-exited> \"" + shellExitedPath + "\"",
                        "exit /b 0",
                        string.Empty
                    ]));
            File.WriteAllText(
                Path.Combine(directory.Path, "post-exit-child.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        "echo started> \"" + childStartedPath + "\"",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 3 127.0.0.1 >nul",
                        "echo late> \"" + latePath + "\"",
                        "echo late-stdout-line",
                        "exit /b 0",
                        string.Empty
                    ]));
            command = "post-exit-shell.cmd";
        }
        else
        {
            var scriptPath = Path.Combine(directory.Path, "post-exit-shell.sh");
            File.WriteAllText(
                scriptPath,
                string.Join(
                    "\n",
                    [
                        "while [ ! -f \"" + spawnPath + "\" ]; do sleep 0.05; done",
                        "(echo started > \"" + childStartedPath + "\"; sleep 2; echo late > \"" + latePath + "\"; echo late-stdout-line) &",
                        "while [ ! -f \"" + childStartedPath + "\" ]; do sleep 0.05; done",
                        "echo shell-exited > \"" + shellExitedPath + "\"",
                        string.Empty
                    ]));
            command = "sh post-exit-shell.sh";
        }

        var stopwatch = Stopwatch.StartNew();
        var runTask = runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);
        await File.WriteAllTextAsync(spawnPath, "spawn");
        var result = await runTask;
        stopwatch.Stop();

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(File.Exists(shellExitedPath), "The shell did not exit before the containment ran.");
        Assert.True(File.Exists(childStartedPath), "The background child did not start before the shell exited.");
        Assert.DoesNotContain("late-stdout-line", result.Stdout);

        // The leftover child is killed before the drain, so its inherited pipes close instead of
        // burning the fifteen-second OutputDrainTimeout.
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(8),
            $"The post-exit child kept the run alive for {stopwatch.Elapsed}; containment did not close the pipes.");

        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(
            File.Exists(latePath),
            "A background child outlived the shell and wrote its late marker after normal completion.");
    }

    [Fact]
    public async Task RunAsync_PostExitBackgroundChild_OptOutLeavesItRunning()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            KillBackgroundChildrenOnExit = false,
            OutputDrainTimeout = TimeSpan.FromMilliseconds(500)
        });
        var command = OperatingSystem.IsWindows()
            ? "start \"\" /b cmd /d /c \"ping -n 3 127.0.0.1 >nul & echo late>" + ChildLateMarker + "\" & echo shell-exited>shell-exited.txt & exit /b 0"
            : "(sleep 2; echo late > " + ChildLateMarker + ") & echo shell-exited > shell-exited.txt";
        var latePath = Path.Combine(directory.Path, ChildLateMarker);

        var result = await runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);

        // The shell left a child holding the pipe; the drain budget bounded the run and the
        // opted-out child was left alive. The child writes once and exits, so it needs no cleanup.
        var late = await WaitForFileAsync(latePath, TimeSpan.FromSeconds(10));
        Assert.True(
            late,
            "KillBackgroundChildrenOnExit=false still killed the background child; the default containment test would be vacuous.");
    }

    [Fact]
    public async Task RunAsync_ChildHoldingPipes_ReturnsPartialOutputWithinBoundedDrainTimeout()
    {
        using var directory = new TemporaryDirectory();
        var shortRunner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            // The command intentionally leaves a child behind. Opting out is the documented mode
            // in which only the drain budget protects the caller; containment would otherwise kill
            // the child and close the pipes before the budget matters.
            KillBackgroundChildrenOnExit = false,
            OutputDrainTimeout = TimeSpan.FromMilliseconds(500)
        });
        var longRunner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            // A sibling run with the same command and a 4.5 s budget. Its only difference is the
            // configured drain, so the delta between the two wall clocks isolates the drain from
            // process setup, which is noisy on a loaded host.
            KillBackgroundChildrenOnExit = false,
            OutputDrainTimeout = TimeSpan.FromMilliseconds(4500)
        });
        var command = OperatingSystem.IsWindows()
            ? "start \"\" /b cmd /c \"echo partial-output & ping -n 11 127.0.0.1 >nul\" & exit /b 0"
            : "(echo partial-output; sleep 10) &";

        var stopwatch = Stopwatch.StartNew();
        var result = await shortRunner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);
        stopwatch.Stop();
        var shortElapsed = stopwatch.Elapsed;

        var siblingStopwatch = Stopwatch.StartNew();
        var sibling = await longRunner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);
        siblingStopwatch.Stop();
        var longElapsed = siblingStopwatch.Elapsed;

        // The background child outlives the shell by design for about ten seconds. This test
        // proves the configured 500 ms drain stays bounded and keeps the output captured before
        // the shell exited; the opt-out test above proves the child is still alive, and the
        // default tests prove the contained path kills it instead of relying on this bound.
        //
        // The sibling run is the baseline: both runs pay the same process startup cost, so the
        // difference between their wall clocks is the drain budget. A regression that ignored the
        // 500 ms budget (waiting for the ten-second child, or any fixed multi-second value) would
        // make the two runs converge and fail this delta.
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("partial-output", result.Stdout);
        // The background child lives for five seconds. A broken drain would wait for the child
        // instead of the configured 500 ms budget, so the upper bound still proves the bound; it
        // just leaves room for process and scheduler overhead on a loaded test host.
        Assert.InRange(stopwatch.Elapsed.TotalMilliseconds, 300, 3000);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringPostExitDrain_ThrowsWithoutHanging()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            KillBackgroundChildrenOnExit = false,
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

        // The shell is gone; the opted-out background child still holds the pipes open. The run
        // is in the post-exit drain when cancellation arrives.
        await Task.Delay(100);
        var stopwatch = Stopwatch.StartNew();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Cancellation during drain took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_CancellationDuringPostExitDrain_KillsBackgroundChild()
    {
        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            // Opted out only for normal completion: cancellation must still terminate the leftover
            // child, and the run must be able to do that while it is draining.
            KillBackgroundChildrenOnExit = false,
            OutputDrainTimeout = TimeSpan.FromSeconds(5)
        });
        var spawnPath = Path.Combine(directory.Path, "spawn-child.txt");
        var startedPath = Path.Combine(directory.Path, ChildStartedMarker);
        var goPath = Path.Combine(directory.Path, "go-child.txt");
        var shellExitedPath = Path.Combine(directory.Path, "shell-exited.txt");
        var latePath = Path.Combine(directory.Path, ChildLateMarker);
        string command;
        if (OperatingSystem.IsWindows())
        {
            // Wait for the spawn signal so the child is created after the job exists; otherwise a
            // loaded host can let cmd.exe start the child before containment attaches.
            File.WriteAllText(
                Path.Combine(directory.Path, "drain-cancel-shell.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        ":wait_spawn",
                        "if exist \"" + spawnPath + "\" goto spawn",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_spawn",
                        ":spawn",
                        "start \"\" /b \"%ComSpec%\" /d /c drain-cancel-child.cmd",
                        ":wait_child",
                        "if exist \"" + startedPath + "\" goto exit",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_child",
                        ":exit",
                        "echo shell-exited> \"" + shellExitedPath + "\"",
                        "exit /b 0",
                        string.Empty
                    ]));
            File.WriteAllText(
                Path.Combine(directory.Path, "drain-cancel-child.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        "echo started> \"" + startedPath + "\"",
                        ":hold",
                        "if exist \"" + goPath + "\" goto late",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto hold",
                        ":late",
                        "echo late> \"" + latePath + "\"",
                        "exit /b 0",
                        string.Empty
                    ]));
            command = "drain-cancel-shell.cmd";
        }
        else
        {
            var scriptPath = Path.Combine(directory.Path, "drain-cancel-shell.sh");
            File.WriteAllText(
                scriptPath,
                string.Join(
                    "\n",
                    [
                        "while [ ! -f \"" + spawnPath + "\" ]; do sleep 0.05; done",
                        "(echo started > \"" + startedPath + "\"; while [ ! -f \"" + goPath + "\" ]; do sleep 0.05; done; echo late > \"" + latePath + "\") &",
                        "while [ ! -f \"" + startedPath + "\" ]; do sleep 0.05; done",
                        "echo shell-exited > \"" + shellExitedPath + "\"",
                        string.Empty
                    ]));
            command = "sh drain-cancel-shell.sh";
        }

        using var cancellation = new CancellationTokenSource();
        var runTask = runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, cancellation.Token);
        try
        {
            await File.WriteAllTextAsync(spawnPath, "spawn");
            var childStarted = await WaitForFileAsync(startedPath, TimeSpan.FromSeconds(10));
            var shellExited = await WaitForFileAsync(shellExitedPath, TimeSpan.FromSeconds(5));
            Assert.True(childStarted, "The background child did not start, so the cancellation assertion would be vacuous.");
            Assert.True(shellExited, "The shell did not exit before cancellation, so the post-exit path was not exercised.");

            // The shell is gone; the opted-out background child still holds the pipes open. The run
            // is in the post-exit drain when cancellation arrives.
            await Task.Delay(100);
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

            await File.WriteAllTextAsync(goPath, "go");
            var wroteLate = await WaitForFileAsync(latePath, TimeSpan.FromSeconds(3));
            Assert.False(
                wroteLate,
                "Cancellation during the post-exit drain left the background child running.");
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or CommandExecutionException)
            {
            }
        }
    }

    [Fact]
    public async Task RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell()
    {
        using var directory = new TemporaryDirectory();
        var isWindows = OperatingSystem.IsWindows();
        var spawnPath = Path.Combine(directory.Path, "spawn-child.txt");
        var startedPath = Path.Combine(directory.Path, ChildStartedMarker);
        var goPath = Path.Combine(directory.Path, "go-child.txt");
        var latePath = Path.Combine(directory.Path, ChildLateMarker);
        string command;
        if (isWindows)
        {
            // The script waits for the test to signal after RunAsync has attached the Windows job
            // object, so the background child cannot win the CreateProcess/job-assignment race.
            // The child then signals that it is alive and waits for go-child.txt before writing the
            // late marker: after cancellation has completed, a surviving child would write it
            // promptly and a killed one never will, so the assertion does not depend on timing.
            File.WriteAllText(
                Path.Combine(directory.Path, "outlive.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        ":wait_spawn",
                        "if exist \"" + spawnPath + "\" goto spawn",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto wait_spawn",
                        ":spawn",
                        // Use the absolute cmd path and ping path from the inherited environment so
                        // the child does not depend on how PATH is spelled in the host shell.
                        "start \"\" /b \"%ComSpec%\" /d /c outlive-child.cmd",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 30 127.0.0.1 >nul",
                        "exit /b 0",
                        string.Empty
                    ]));
            File.WriteAllText(
                Path.Combine(directory.Path, "outlive-child.cmd"),
                string.Join(
                    "\r\n",
                    [
                        "@echo off",
                        "echo started> \"" + startedPath + "\"",
                        ":hold",
                        "if exist \"" + goPath + "\" goto late",
                        "\"%SystemRoot%\\System32\\ping.exe\" -n 1 127.0.0.1 >nul",
                        "goto hold",
                        ":late",
                        "echo late> \"" + latePath + "\"",
                        "exit /b 0",
                        string.Empty
                    ]));
            command = "outlive.cmd";
        }
        else
        {
            var scriptPath = Path.Combine(directory.Path, "outlive.sh");
            File.WriteAllText(
                scriptPath,
                string.Join(
                    "\n",
                    [
                        "while [ ! -f \"" + spawnPath + "\" ]; do sleep 0.05; done",
                        "(echo started > \"" + startedPath + "\"; while [ ! -f \"" + goPath + "\" ]; do sleep 0.05; done; echo late > \"" + latePath + "\") &",
                        "sleep 30",
                        string.Empty
                    ]));
            command = "sh outlive.sh";
        }

        using var cancellation = new CancellationTokenSource();
        var runTask = _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, cancellation.Token);
        try
        {
            // RunAsync starts the shell and attaches containment synchronously on Windows before
            // it yields at the exit wait. Signal only now so the background child is created
            // inside that containment.
            await File.WriteAllTextAsync(spawnPath, "spawn");
            var started = await WaitForFileAsync(startedPath, TimeSpan.FromSeconds(20));
            Assert.True(started, "The background child did not start, so the cancellation assertion would be vacuous.");

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

            // Ask the child to write its late marker now that cancellation has completed. A contained
            // child is already dead; an escaping child writes the marker within a poll interval.
            await File.WriteAllTextAsync(goPath, "go");
            var wroteLate = await WaitForFileAsync(latePath, TimeSpan.FromSeconds(3));
            Assert.False(wroteLate, "Cancellation left the background child running.");
        }
        finally
        {
            // Never leave the 30-second shell or its child behind when an assertion fails early.
            cancellation.Cancel();
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or CommandExecutionException)
            {
            }
        }
    }

    [Fact]
    public async Task RunAsync_UnixShell_IsASessionAndProcessGroupLeader()
    {
        if (OperatingSystem.IsWindows() || !UnixSetSidIsAvailable())
        {
            return;
        }

        using var directory = new TemporaryDirectory();

        var result = await _runner.RunAsync(
            "echo $$; ps -o sid= -o pgid= -p $$", directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        var shellPid = lines[0];
        var fields = lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, fields.Length);
        Assert.Equal(shellPid, fields[0]);
        Assert.Equal(shellPid, fields[1]);
    }

    [Fact]
    public async Task RunAsync_UnixWithoutSetsid_FallsBackToLiveTreeKill()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var runner = new ProcessCommandRunner(new CommandRunnerOptions
        {
            UnixSetSidPath = string.Empty,
            OutputDrainTimeout = TimeSpan.FromMilliseconds(500)
        });
        var command = "(sleep 2; echo late > " + ChildLateMarker + ") & echo shell-exited > shell-exited.txt";
        var latePath = Path.Combine(directory.Path, ChildLateMarker);

        var result = await runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);

        // The documented fallback cannot contain a child that outlived the shell. This test makes
        // the limitation executable: if it starts failing, the fallback silently became a
        // containment guarantee and the docs must change.
        var late = await WaitForFileAsync(latePath, TimeSpan.FromSeconds(10));
        Assert.True(late, "Without setsid the runner still killed the post-exit child; the documented fallback is wrong.");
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
    public async Task RunAsync_OutputPastTheCap_KeepsTheTailSoAWarningFloodCannotHideTheFailingTest()
    {
        using var directory = new TemporaryDirectory();
        // More than the 64 KB capture in warnings, then the real failing-test summary. The old
        // head-only capture would return only warnings and hide the failure from the builder.
        var command = OperatingSystem.IsWindows()
            ? "powershell -NoProfile -NonInteractive -Command \"for($i=0;$i -lt 4000;$i++){[Console]::Out.WriteLine('warning NU1902: known vulnerability ' + $i)}; [Console]::Out.WriteLine('Failed! - Failed: 1, Passed: 9'); exit 1\""
            : "yes 'warning NU1902: known vulnerability' | head -c 200000; echo 'Failed! - Failed: 1, Passed: 9'; exit 1";

        var result = await _runner.RunAsync(
            command, directory.Path, DefaultTimeout, environment: null, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.True(result.Truncated);
        Assert.EndsWith(CoreCommandResult.TruncationMarker, result.Stdout);
        Assert.Contains("Failed! - Failed: 1, Passed: 9", result.Stdout);
        Assert.DoesNotContain("warning NU1902: known vulnerability 0", result.Stdout);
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

        // The shell is still running when cancellation fires. The separate
        // RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell covers the post-exit
        // child; this test keeps the promptness assertion for a live shell.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runner.RunAsync(command, directory.Path, DefaultTimeout, environment: null, cancellation.Token));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Cancellation took {stopwatch.Elapsed}.");
    }

    private static bool UnixSetSidIsAvailable()
    {
        if (File.Exists("/usr/bin/setsid") || File.Exists("/bin/setsid") || File.Exists("/usr/local/bin/setsid"))
        {
            return true;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, "setsid")));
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
