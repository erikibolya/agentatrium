using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Tests.Database;
using AgentAtrium.Worker.Core;
using Xunit.Sdk;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The parallel-suite proof starts two real test processes, each with its own PostgreSQL container.
/// It is intentionally not parallelized with the rest of the assembly: the load would make timing
/// sensitive process-containment tests flaky, and the proof itself is about isolation, not speed.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ParallelSuiteIsolationCollection
{
    public const string Name = "Parallel suite isolation";
}

/// <summary>
/// Proves two full dotnet test suites can run at the same time in two different worktree copies
/// without sharing bin/obj, test hosts, databases or temp directories. Each suite is a real
/// <c>dotnet vstest</c> process against its own copied test output and reports the container,
/// database, temp directory and assembly path it used; the assertions compare those reports.
/// </summary>
[Collection(ParallelSuiteIsolationCollection.Name)]
public sealed class ParallelTestSuiteIsolationTests
{
    // Generous enough for two real test hosts plus their PostgreSQL containers under a loaded
    // shared host; the timeout still bounds a genuinely stalled suite and reports both outputs.
    private static readonly TimeSpan SuiteTimeout = TimeSpan.FromMinutes(8);

    [Fact]
    public async Task TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass()
    {
        var outputDirectory = Path.GetDirectoryName(
            typeof(ParallelTestSuiteIsolationTests).Assembly.Location);
        Assert.False(string.IsNullOrWhiteSpace(outputDirectory));
        Assert.True(File.Exists(Path.Combine(outputDirectory!, "AgentAtrium.Tests.dll")));

        var root = Path.Combine(
            Path.GetTempPath(),
            "atrium-parallel-suites",
            Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "worktree-a");
        var second = Path.Combine(root, "worktree-b");

        try
        {
            // Each suite gets its own full build output, so bin, obj, the testhost executable and
            // the loaded assemblies are physically distinct files.
            CopyDirectory(outputDirectory!, first);
            CopyDirectory(outputDirectory!, second);
            Assert.NotEqual(
                Path.Combine(first, "AgentAtrium.Tests.dll"),
                Path.Combine(second, "AgentAtrium.Tests.dll"));
            // testhost.dll is copied on every OS; testhost.exe exists only on Windows.
            Assert.True(File.Exists(Path.Combine(first, "testhost.dll")));
            Assert.True(File.Exists(Path.Combine(second, "testhost.dll")));
            if (OperatingSystem.IsWindows())
            {
                Assert.True(File.Exists(Path.Combine(first, "testhost.exe")));
                Assert.True(File.Exists(Path.Combine(second, "testhost.exe")));
            }

            var firstProbe = Path.Combine(first, "probe.json");
            var secondProbe = Path.Combine(second, "probe.json");

            // Start both processes before awaiting either one: they overlap for their whole run.
            using var suiteA = StartSuite(first, firstProbe);
            using var suiteB = StartSuite(second, secondProbe);
            var outputA = suiteA.StandardOutput.ReadToEndAsync();
            var outputB = suiteB.StandardOutput.ReadToEndAsync();
            var errorA = suiteA.StandardError.ReadToEndAsync();
            var errorB = suiteB.StandardError.ReadToEndAsync();
            var runA = suiteA.Process.WaitForExitAsync();
            var runB = suiteB.Process.WaitForExitAsync();
            try
            {
                await Task.WhenAll(runA, runB).WaitAsync(SuiteTimeout);
            }
            catch (TimeoutException)
            {
                // Kill both trees first so the pipe reads below cannot block on a lingering
                // descendant, then report what each suite managed to write so a timeout is
                // actionable instead of only showing the timed-out wait.
                KillBestEffort(suiteA.Process);
                KillBestEffort(suiteB.Process);
                var partialA = await ReadBoundedAsync(outputA) + "\n" + await ReadBoundedAsync(errorA);
                var partialB = await ReadBoundedAsync(outputB) + "\n" + await ReadBoundedAsync(errorB);
                throw new XunitException(
                    $"The two parallel suites did not finish within {SuiteTimeout}.\n" +
                    $"Suite A:\n{partialA}\n" +
                    $"Suite B:\n{partialB}");
            }

            var stdoutA = await ReadBoundedAsync(outputA);
            var stdoutB = await ReadBoundedAsync(outputB);
            var stderrA = await ReadBoundedAsync(errorA);
            var stderrB = await ReadBoundedAsync(errorB);

            Assert.True(
                suiteA.Process.ExitCode == 0,
                $"Suite A failed ({suiteA.Process.ExitCode}).\nSTDOUT:\n{stdoutA}\nSTDERR:\n{stderrA}\n" +
                $"Probe written: {File.Exists(firstProbe)}");
            Assert.True(
                suiteB.Process.ExitCode == 0,
                $"Suite B failed ({suiteB.Process.ExitCode}).\nSTDOUT:\n{stdoutB}\nSTDERR:\n{stderrB}\n" +
                $"Probe written: {File.Exists(secondProbe)}");

            var probeA = ReadProbe(firstProbe);
            var probeB = ReadProbe(secondProbe);

            // Each process started its own PostgreSQL container and migrated its own database.
            Assert.NotEqual(probeA.ProcessId, probeB.ProcessId);
            Assert.False(string.IsNullOrWhiteSpace(probeA.ContainerId));
            Assert.False(string.IsNullOrWhiteSpace(probeB.ContainerId));
            Assert.NotEqual(probeA.ContainerId, probeB.ContainerId);
            Assert.StartsWith("atrium_test_", probeA.DatabaseName, StringComparison.Ordinal);
            Assert.StartsWith("atrium_test_", probeB.DatabaseName, StringComparison.Ordinal);
            Assert.NotEqual(probeA.DatabaseName, probeB.DatabaseName);

            // Each process used its own copy of the assembly and its own temp directory, rooted in
            // the suite worktree and not in a shared global location.
            Assert.NotEqual(probeA.AssemblyPath, probeB.AssemblyPath);
            Assert.StartsWith(Path.GetFullPath(first), Path.GetFullPath(probeA.AssemblyPath), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetFullPath(second), Path.GetFullPath(probeB.AssemblyPath), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, probeA.ProjectCount);
            Assert.Equal(0, probeB.ProjectCount);
            Assert.NotEqual(
                Path.GetFullPath(probeA.TempPath),
                Path.GetFullPath(probeB.TempPath));
            Assert.StartsWith(Path.GetFullPath(first), Path.GetFullPath(probeA.TempPath), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetFullPath(second), Path.GetFullPath(probeB.TempPath), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            // A finished vstest process can leave its test host shutting down for a moment. Sweep
            // only the two suite roots before deleting their copies, so this test never leaves a
            // host or a DLL lock behind for the next verify.
            StaleTestHostSweeper.Sweep(first);
            StaleTestHostSweeper.Sweep(second);
            DeleteDirectoryBestEffort(root);
        }
    }

    private static async Task<string> ReadBoundedAsync(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            return "<stream did not close within 30 seconds>";
        }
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
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or AggregateException)
        {
        }
    }

    private static SuiteProcess StartSuite(string suiteRoot, string probePath)
    {
        var temp = Directory.CreateDirectory(Path.Combine(suiteRoot, "tmp")).FullName;
        var results = Directory.CreateDirectory(Path.Combine(suiteRoot, "results")).FullName;
        var start = new ProcessStartInfo(ResolveDotnet())
        {
            WorkingDirectory = suiteRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(Path.Combine(suiteRoot, "AgentAtrium.Tests.dll"));
        start.ArgumentList.Add(
            "--TestCaseFilter:FullyQualifiedName~AgentAtrium.Tests.Database.ParallelSuiteIsolationProbeTests");
        start.ArgumentList.Add($"--ResultsDirectory:{results}");
        start.Environment[ParallelSuiteIsolationProbeTests.OutputVariable] = probePath;
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        start.Environment["TMPDIR"] = temp;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("The parallel test suite process did not start.");
        return new SuiteProcess(process);
    }

    private static ParallelSuiteIsolationProbeTests.ProbePayload ReadProbe(string path)
    {
        Assert.True(File.Exists(path), $"The suite did not write its isolation probe at '{path}'.");
        var payload = JsonSerializer.Deserialize<ParallelSuiteIsolationProbeTests.ProbePayload>(
            File.ReadAllText(path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        return payload!;
    }

    private static string ResolveDotnet()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host))
        {
            return host;
        }

        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
            "/usr/share/dotnet",
            "/usr/local/share/dotnet"
        };
        foreach (var candidateRoot in roots)
        {
            if (!string.IsNullOrWhiteSpace(candidateRoot))
            {
                var candidate = Path.Combine(candidateRoot, executable);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim(), executable);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return "dotnet";
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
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
                Thread.Sleep(250);
            }
        }
    }

    private sealed class SuiteProcess(Process process) : IDisposable
    {
        public Process Process { get; } = process;

        public StreamReader StandardOutput { get; } =
            process.StandardOutput;

        public StreamReader StandardError { get; } =
            process.StandardError;

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
            }

            Process.Dispose();
        }
    }
}
