using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The verify build must not fail with MSB3026/MSB3027 because a finished agent session left a
/// test host holding the worktree's DLLs. Selection is path-scoped and worker wiring is asserted
/// so the sweep cannot silently disappear from <c>command.run</c>.
/// </summary>
public sealed class StaleTestHostSweeperTests
{
    private static readonly string Root = Path.Combine(
        Path.GetTempPath(),
        "atrium-sweep-tests",
        "01a25d8b090e7a0cb7002ec488a08ca8");

    [Fact]
    public void Selection_KillsOnlyTestHostsInsideTheGivenWorktree()
    {
        var hostInside = Path.Combine(Root, "tests", "AgentAtrium.Tests", "bin", "Debug", "net10.0", "testhost.exe");
        var hostInSibling = Path.Combine(Root + "-other", "tests", "AgentAtrium.Tests", "bin", "testhost.exe");
        var dotnetInside = Path.Combine(Root, "src", "AgentAtrium.Web", "bin", "Debug", "net10.0", "AgentAtrium.Web.exe");
        var hostOutside = Path.Combine(Path.GetTempPath(), "elsewhere", "testhost.exe");

        var selected = StaleTestHostSweeper.SelectStaleTestHosts(
            [
                new StaleTestHostSweeper.ProcessSnapshot(101, "testhost", hostInside),
                new StaleTestHostSweeper.ProcessSnapshot(102, "testhost", hostInSibling),
                new StaleTestHostSweeper.ProcessSnapshot(103, "AgentAtrium.Web", dotnetInside),
                new StaleTestHostSweeper.ProcessSnapshot(104, "testhost", hostOutside),
                new StaleTestHostSweeper.ProcessSnapshot(105, "testhost", null)
            ],
            Root,
            currentProcessId: 999);

        Assert.Equal(new[] { 101 }, selected);
    }

    [Fact]
    public void Selection_MatchesTheX86HostNameAndNeverTheSweeperItself()
    {
        var path = Path.Combine(Root, "tests", "bin", "testhost.x86.exe");

        var selected = StaleTestHostSweeper.SelectStaleTestHosts(
            [
                new StaleTestHostSweeper.ProcessSnapshot(201, "TestHost.x86", path),
                new StaleTestHostSweeper.ProcessSnapshot(202, "testhost", path)
            ],
            Root,
            currentProcessId: 201);

        Assert.Equal(new[] { 202 }, selected);
    }

    [Fact]
    public void NameAndRootChecks_AreBoundaryAware()
    {
        Assert.True(StaleTestHostSweeper.IsTestHostProcessName("testhost"));
        Assert.True(StaleTestHostSweeper.IsTestHostProcessName("TESTHOST.X86"));
        Assert.False(StaleTestHostSweeper.IsTestHostProcessName("testhost.exe"));
        Assert.False(StaleTestHostSweeper.IsTestHostProcessName("dotnet"));

        Assert.True(StaleTestHostSweeper.IsUnderRoot(Path.Combine(Root, "a", "testhost.exe"), Root));
        Assert.False(StaleTestHostSweeper.IsUnderRoot(Path.Combine(Root + "-other", "testhost.exe"), Root));
        Assert.False(StaleTestHostSweeper.IsUnderRoot(Root, Root));
    }

    [Fact]
    public void Selection_AlsoMatchesATestHostWhoseCommandLinePointsIntoTheWorktree()
    {
        var hostElsewhere = Path.Combine(Path.GetTempPath(), "shared", "testhost.exe");
        var selected = StaleTestHostSweeper.SelectStaleTestHosts(
            [
                new StaleTestHostSweeper.ProcessSnapshot(
                    301,
                    "testhost",
                    hostElsewhere,
                    $"testhost.dll \"{Path.Combine(Root, "tests", "bin", "AgentAtrium.Tests.dll")}\""),
                new StaleTestHostSweeper.ProcessSnapshot(
                    302,
                    "testhost",
                    hostElsewhere,
                    $"testhost.dll \"{Root}-other\\tests\\bin\\AgentAtrium.Tests.dll\"")
            ],
            Root,
            currentProcessId: 999);

        Assert.Equal(new[] { 301 }, selected);
        Assert.True(StaleTestHostSweeper.CommandLineMentionsRoot(
            $"dotnet \"{Path.Combine(Root, "tests", "bin", "testhost.dll")}\"",
            Root));
        Assert.False(StaleTestHostSweeper.CommandLineMentionsRoot(
            $"dotnet \"{Root}-other\\tests\\bin\\testhost.dll\"",
            Root));
    }

    [Fact]
    public async Task Sweep_ReleasesADllHeldByATestHostSoTheNextVerifyBuildCanCopyIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(),
            "atrium-sweep-lock",
            Guid.NewGuid().ToString("N"));
        var bin = Directory.CreateDirectory(Path.Combine(root, "tests", "AgentAtrium.Tests", "bin")).FullName;
        var targetDll = Path.Combine(bin, "AgentAtrium.Tests.dll");
        await File.WriteAllTextAsync(targetDll, "old build output");

        // A real process named testhost holds the worktree DLL open, exactly like an orphaned
        // test host after an agent session. Copying the system cmd.exe keeps the image and process
        // name "testhost" while the grouped redirection holds the file for the block's lifetime.
        var hostPath = Path.Combine(root, "testhost.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), hostPath);

        var start = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("/c");
        // The grouped redirection keeps the DLL handle open for the whole block. The temp path has
        // no spaces (C:\Windows\TEMP or %LOCALAPPDATA%\Temp), so the inner quoting stays simple.
        start.ArgumentList.Add($"(echo held & ping -n 120 127.0.0.1 >nul) >> {targetDll}");

        using var host = Process.Start(start)
            ?? throw new InvalidOperationException("The test host process did not start.");
        try
        {
            await WaitUntilAsync(
                () => !CanCopyOver(hostPath, targetDll),
                TimeSpan.FromSeconds(15));
            Assert.False(
                CanCopyOver(hostPath, targetDll),
                "The fake test host should hold the worktree DLL before the sweep.");

            var killed = StaleTestHostSweeper.Sweep(root);
            Assert.True(killed >= 1, "The sweep should kill the test host under the worktree.");

            await WaitUntilAsync(
                () => CanCopyOver(hostPath, targetDll),
                TimeSpan.FromSeconds(15));
            Assert.True(
                CanCopyOver(hostPath, targetDll),
                "The sweep must release the DLL lock so the next verify build can copy it.");
        }
        finally
        {
            try
            {
                if (!host.HasExited)
                {
                    host.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
            }

            DeleteDirectoryBestEffort(root);
        }
    }

    [Fact]
    public async Task Sweep_KillsOnlyTheTargetWorktreeAndLeavesASiblingTestHostAlive()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Two live test hosts, each inside its own worktree. Sweeping one worktree must leave the
        // other alone: a global testhost kill would take out another run's suite (or the builder's
        // targeted test run), which is exactly what the builder prompt forbids.
        var baseRoot = Path.Combine(
            Path.GetTempPath(),
            "atrium-sweep-scope",
            Guid.NewGuid().ToString("N"));
        var targetRoot = Directory.CreateDirectory(Path.Combine(baseRoot, "worktree-target")).FullName;
        var siblingRoot = Directory.CreateDirectory(Path.Combine(baseRoot, "worktree-sibling")).FullName;

        using var targetHost = StartLongRunningFakeTestHost(targetRoot);
        using var siblingHost = StartLongRunningFakeTestHost(siblingRoot);
        try
        {
            await WaitUntilAsync(
                () => !targetHost.HasExited && !siblingHost.HasExited,
                TimeSpan.FromSeconds(10));
            Assert.False(targetHost.HasExited, "The target test host should be running before the sweep.");
            Assert.False(siblingHost.HasExited, "The sibling test host should be running before the sweep.");

            var killed = StaleTestHostSweeper.Sweep(targetRoot);
            Assert.True(killed >= 1, "The sweep should kill the test host under the target worktree.");

            await targetHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(targetHost.HasExited);
            Assert.False(
                siblingHost.HasExited,
                "The sweep must never kill a test host that belongs to another worktree.");
        }
        finally
        {
            KillBestEffort(targetHost);
            KillBestEffort(siblingHost);

            DeleteDirectoryBestEffort(baseRoot);
        }
    }

    [Fact]
    public async Task Sweep_MatchesACommandLineInTheWorktreeEvenWhenTheExecutableIsElsewhere()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // A test host can be launched from a shared install location while its command line points
        // at the assembly in one worktree. The runtime sweep must read the real command line and
        // kill only the host whose command line belongs to the target worktree.
        var baseRoot = Path.Combine(
            Path.GetTempPath(),
            "atrium-sweep-commandline",
            Guid.NewGuid().ToString("N"));
        var sharedRoot = Directory.CreateDirectory(Path.Combine(baseRoot, "shared")).FullName;
        var targetRoot = Directory.CreateDirectory(Path.Combine(baseRoot, "worktree-target")).FullName;
        var siblingRoot = Directory.CreateDirectory(Path.Combine(baseRoot, "worktree-sibling")).FullName;
        var hostPath = Path.Combine(sharedRoot, "testhost.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), hostPath);

        using var targetHost = StartCommandLineFakeTestHost(hostPath, targetRoot);
        using var siblingHost = StartCommandLineFakeTestHost(hostPath, siblingRoot);
        try
        {
            await WaitUntilAsync(
                () => !targetHost.HasExited && !siblingHost.HasExited,
                TimeSpan.FromSeconds(10));
            Assert.False(targetHost.HasExited, "The target test host should be running before the sweep.");
            Assert.False(siblingHost.HasExited, "The sibling test host should be running before the sweep.");

            var killed = StaleTestHostSweeper.Sweep(targetRoot);
            Assert.True(
                killed >= 1,
                "The sweep should match the test host whose command line points into the target worktree.");

            await targetHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(targetHost.HasExited);
            Assert.False(
                siblingHost.HasExited,
                "The sweep must never kill a test host whose command line belongs to another worktree.");
        }
        finally
        {
            KillBestEffort(targetHost);
            KillBestEffort(siblingHost);
            try
            {
                await targetHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
            }

            try
            {
                await siblingHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
            }

            DeleteDirectoryBestEffort(baseRoot);
        }
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static Process StartCommandLineFakeTestHost(string hostPath, string markerRoot)
    {
        var start = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("/c");
        // The marker path is part of the real process command line while the executable stays in a
        // location outside the worktree.
        start.ArgumentList.Add(
            "ping -n 120 127.0.0.1 >nul & rem " + Path.Combine(markerRoot, "command-line-marker"));

        return Process.Start(start)
            ?? throw new InvalidOperationException("The fake test host process did not start.");
    }

    private static Process StartLongRunningFakeTestHost(string root)
    {
        // Copying the system cmd.exe keeps the image and process name "testhost" so the sweeper
        // sees the same process name a real `dotnet test` leaves behind, while the long ping keeps
        // it alive until the sweep or the test cleanup kills it.
        var hostPath = Path.Combine(root, "testhost.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), hostPath);

        var start = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("ping -n 120 127.0.0.1 >nul");

        return Process.Start(start)
            ?? throw new InvalidOperationException("The fake test host process did not start.");
    }

    private static void KillBestEffort(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
        }
    }

    private static bool CanCopyOver(string source, string target)
    {
        try
        {
            File.Copy(source, target, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task CommandRun_SweepsTheMappedWorktreeOnlyWhenTheRequestAsksForIt()
    {
        var swept = new List<string>();
        var runner = new RecordingCommandRunner();
        var config = new WorkerConfig { RepoRoot = Path.GetTempPath() };
        var executor = new WorkerGitExecutor(
            config,
            runner,
            worktree =>
            {
                swept.Add(worktree);
                return 2;
            });

        await executor.ExecuteAsync(
            WorkerCommandKinds.CommandRun,
            Serialize(new WorkerProcessRequest("dotnet build AgentAtrium.slnx", Root, 60_000, null)
            {
                SweepStaleTestHosts = true
            }));
        await executor.ExecuteAsync(
            WorkerCommandKinds.CommandRun,
            Serialize(new WorkerProcessRequest("git rev-parse HEAD", Root, 60_000, null)));

        Assert.Equal(new[] { Root }, swept);
        Assert.Equal(2, runner.WorkingDirectories.Count);
        Assert.All(runner.WorkingDirectories, directory => Assert.Equal(Root, directory));
    }

    private static string Serialize(WorkerProcessRequest request) =>
        JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class RecordingCommandRunner : ICommandRunner
    {
        public List<string> WorkingDirectories { get; } = [];

        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            WorkingDirectories.Add(workingDirectory);
            return Task.FromResult(new CommandResult(0, string.Empty, string.Empty, TimeSpan.Zero, false, false));
        }
    }
}
