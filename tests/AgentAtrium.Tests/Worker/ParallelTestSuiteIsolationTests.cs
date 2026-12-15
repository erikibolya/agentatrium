using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using AgentAtrium.Core;
using AgentAtrium.Tests.Database;
using AgentAtrium.Worker.Core;
using Xunit.Sdk;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The parallel-suite proof starts two real test processes, each with its own build output and
/// PostgreSQL container. It is intentionally not parallelized with the rest of the assembly: the
/// load would make timing sensitive process-containment tests flaky, and the proof itself is about
/// isolation, not speed.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ParallelSuiteIsolationCollection
{
    public const string Name = "Parallel suite isolation";
}

/// <summary>
/// Proves two full builds and two full dotnet test suites can run concurrently in two different
/// worktree copies without sharing source, bin/obj, testhosts, databases or temp directories. Each
/// copy is restored and built in its own temporary worktree, then tested by a real <c>dotnet test</c>
/// invocation that runs all tests (excluding only this recursive isolation test). The probe test
/// reports the source root, build outputs, testhost, container, database, temp directory and
/// assembly path it used.
/// </summary>
[Collection(ParallelSuiteIsolationCollection.Name)]
public sealed class ParallelTestSuiteIsolationTests
{
    // Generous enough for two real builds and test hosts plus their PostgreSQL containers under a
    // loaded shared host; the timeout still bounds genuinely stalled suites and reports both
    // outputs without outliving the outer verify budget.
    private static readonly TimeSpan SuiteTimeout = TimeSpan.FromMinutes(15);

    private static readonly string RecursiveIsolationTestFullName =
        typeof(ParallelTestSuiteIsolationTests).FullName + "." +
        nameof(TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass);

    private static readonly HashSet<string> ExcludedSourceDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".agentatrium",
        "bin",
        "obj",
        "node_modules",
        "TestResults"
    };

    [Fact]
    public async Task TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass()
    {
        var sourceRoot = FindSourceRoot();
        var sourceRevision = ResolveSourceRevision();
        // Keep the whole proof tree short: the tests below create deep git fixture paths under the
        // per-suite temp directory, and Windows git still fails near the legacy path limit.
        var root = Path.Combine(
            Path.GetTempPath(),
            "ap" + Guid.NewGuid().ToString("N")[..8]);
        var first = Path.Combine(root, "a");
        var second = Path.Combine(root, "b");
        var firstTemp = Path.Combine(root, "ta");
        var secondTemp = Path.Combine(root, "tb");
        var firstResults = Path.Combine(root, "ra");
        var secondResults = Path.Combine(root, "rb");
        var firstProbe = Path.Combine(root, "probe-a.json");
        var secondProbe = Path.Combine(root, "probe-b.json");

        try
        {
            // Copy the real worktree source into two independent roots. No bin/obj or repository
            // metadata is copied, so every build output and testhost belongs physically to its copy.
            CopyWorktreeSource(sourceRoot, first);
            CopyWorktreeSource(sourceRoot, second);
            Assert.False(Directory.Exists(Path.Combine(first, "tests", "AgentAtrium.Tests", "bin")));
            Assert.False(Directory.Exists(Path.Combine(first, "tests", "AgentAtrium.Tests", "obj")));
            Assert.False(Directory.Exists(Path.Combine(second, "tests", "AgentAtrium.Tests", "bin")));
            Assert.False(Directory.Exists(Path.Combine(second, "tests", "AgentAtrium.Tests", "obj")));
            Assert.NotEqual(
                NormalizePath(first),
                NormalizePath(second));

            // Start both builds before awaiting either one: both worktree copies compile at the
            // same time into their own bin and obj trees.
            using var buildA = StartBuild(first, firstTemp, sourceRevision);
            using var buildB = StartBuild(second, secondTemp, sourceRevision);
            var build = await AwaitPairAsync(buildA, buildB, "solution builds", SuiteTimeout);
            Assert.True(
                buildA.Process.ExitCode == 0,
                $"Suite A build failed ({buildA.Process.ExitCode}).\n" +
                $"STDOUT:\n{build.StdoutA}\nSTDERR:\n{build.StderrA}");
            Assert.True(
                buildB.Process.ExitCode == 0,
                $"Suite B build failed ({buildB.Process.ExitCode}).\n" +
                $"STDOUT:\n{build.StdoutB}\nSTDERR:\n{build.StderrB}");

            // Start both full test processes before awaiting either one: their suites overlap for
            // their whole run.
            using var suiteA = StartSuite(first, firstTemp, firstResults, firstProbe);
            using var suiteB = StartSuite(second, secondTemp, secondResults, secondProbe);
            var testRun = await AwaitPairAsync(suiteA, suiteB, "full test suites", SuiteTimeout);
            Assert.True(
                suiteA.Process.ExitCode == 0,
                $"Suite A failed ({suiteA.Process.ExitCode}).\nSTDOUT:\n{testRun.StdoutA}\n" +
                $"STDERR:\n{testRun.StderrA}\nProbe written: {File.Exists(firstProbe)}");
            Assert.True(
                suiteB.Process.ExitCode == 0,
                $"Suite B failed ({suiteB.Process.ExitCode}).\nSTDOUT:\n{testRun.StdoutB}\n" +
                $"STDERR:\n{testRun.StderrB}\nProbe written: {File.Exists(secondProbe)}");

            var resultsA = ReadTrxResults(Path.Combine(firstResults, "results.trx"));
            var resultsB = ReadTrxResults(Path.Combine(secondResults, "results.trx"));
            AssertFullSuitePassed(resultsA, "A");
            AssertFullSuitePassed(resultsB, "B");
            Assert.Equal(resultsA.Total, resultsB.Total);

            var probeA = ReadProbe(firstProbe);
            var probeB = ReadProbe(secondProbe);

            // Each process built and ran from its own worktree root, not the original checkout or
            // the sibling copy.
            AssertPathEqual(first, probeA.WorktreeRoot);
            AssertPathEqual(second, probeB.WorktreeRoot);
            AssertPathNotEqual(probeA.WorktreeRoot, probeB.WorktreeRoot);
            AssertPathNotEqual(sourceRoot, probeA.WorktreeRoot);
            AssertPathNotEqual(sourceRoot, probeB.WorktreeRoot);
            AssertPathUnder(probeA.WorktreeRoot, root);
            AssertPathUnder(probeB.WorktreeRoot, root);

            // Each process produced its own bin and obj trees under its own worktree copy.
            Assert.False(string.IsNullOrWhiteSpace(probeA.BinOutputPath));
            Assert.False(string.IsNullOrWhiteSpace(probeB.BinOutputPath));
            Assert.False(string.IsNullOrWhiteSpace(probeA.ObjOutputPath));
            Assert.False(string.IsNullOrWhiteSpace(probeB.ObjOutputPath));
            AssertPathUnder(probeA.BinOutputPath, first);
            AssertPathUnder(probeB.BinOutputPath, second);
            AssertPathUnder(probeA.ObjOutputPath, first);
            AssertPathUnder(probeB.ObjOutputPath, second);
            AssertPathNotEqual(probeA.BinOutputPath, probeB.BinOutputPath);
            AssertPathNotEqual(probeA.ObjOutputPath, probeB.ObjOutputPath);
            AssertPathNotEqual(probeA.BinOutputPath, probeA.ObjOutputPath);
            AssertPathNotEqual(probeB.BinOutputPath, probeB.ObjOutputPath);
            Assert.True(
                File.Exists(Path.Combine(probeA.ObjOutputPath, "project.assets.json")),
                $"Suite A did not build in its own obj tree: {probeA.ObjOutputPath}");
            Assert.True(
                File.Exists(Path.Combine(probeB.ObjOutputPath, "project.assets.json")),
                $"Suite B did not build in its own obj tree: {probeB.ObjOutputPath}");
            Assert.True(File.Exists(Path.Combine(probeA.BinOutputPath, "testhost.dll")));
            Assert.True(File.Exists(Path.Combine(probeB.BinOutputPath, "testhost.dll")));
            Assert.True(File.Exists(probeA.AssemblyPath));
            Assert.True(File.Exists(probeB.AssemblyPath));
            AssertPathUnder(probeA.AssemblyPath, first);
            AssertPathUnder(probeB.AssemblyPath, second);
            AssertPathNotEqual(probeA.AssemblyPath, probeB.AssemblyPath);

            // Each process had its own testhost and its own PostgreSQL container and database.
            Assert.NotEqual(Environment.ProcessId, probeA.TestHostProcessId);
            Assert.NotEqual(Environment.ProcessId, probeB.TestHostProcessId);
            Assert.NotEqual(suiteA.Process.Id, probeA.TestHostProcessId);
            Assert.NotEqual(suiteB.Process.Id, probeB.TestHostProcessId);
            Assert.NotEqual(probeA.TestHostProcessId, probeB.TestHostProcessId);
            Assert.False(string.IsNullOrWhiteSpace(probeA.ContainerId));
            Assert.False(string.IsNullOrWhiteSpace(probeB.ContainerId));
            Assert.NotEqual(probeA.ContainerId, probeB.ContainerId);
            Assert.StartsWith("atrium_test_", probeA.DatabaseName, StringComparison.Ordinal);
            Assert.StartsWith("atrium_test_", probeB.DatabaseName, StringComparison.Ordinal);
            Assert.NotEqual(probeA.DatabaseName, probeB.DatabaseName);
            Assert.Equal(0, probeA.ProjectCount);
            Assert.Equal(0, probeB.ProjectCount);

            // Each process used its own temp directory under the two-suite root, separate from the
            // shared global temp directory and from each other.
            AssertPathEqual(firstTemp, probeA.TempPath);
            AssertPathEqual(secondTemp, probeB.TempPath);
            AssertPathNotEqual(probeA.TempPath, probeB.TempPath);
            AssertPathUnder(probeA.TempPath, root);
            AssertPathUnder(probeB.TempPath, root);
            AssertPathNotEqual(probeA.TempPath, Path.GetTempPath());
            AssertPathNotEqual(probeB.TempPath, Path.GetTempPath());
        }
        finally
        {
            // A finished dotnet test process can leave its test host shutting down for a moment.
            // Sweep only the two temporary worktree roots before deleting their copies, so this
            // test never leaves a host or a DLL lock behind for the next verify.
            StaleTestHostSweeper.Sweep(first);
            StaleTestHostSweeper.Sweep(second);
            DeleteDirectoryBestEffort(root);
        }
    }

    private static async Task<PairOutputs> AwaitPairAsync(
        SuiteProcess first,
        SuiteProcess second,
        string phase,
        TimeSpan timeout)
    {
        var outputA = first.StandardOutput.ReadToEndAsync();
        var outputB = second.StandardOutput.ReadToEndAsync();
        var errorA = first.StandardError.ReadToEndAsync();
        var errorB = second.StandardError.ReadToEndAsync();
        var runA = first.Process.WaitForExitAsync();
        var runB = second.Process.WaitForExitAsync();
        try
        {
            await Task.WhenAll(runA, runB).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // Kill only these two process trees so the pipe reads below cannot block on a lingering
            // descendant, then report what each run managed to write so a timeout is actionable
            // instead of only showing the timed-out wait.
            KillBestEffort(first.Process);
            KillBestEffort(second.Process);
            var partialA = await ReadBoundedAsync(outputA) + "\n" + await ReadBoundedAsync(errorA);
            var partialB = await ReadBoundedAsync(outputB) + "\n" + await ReadBoundedAsync(errorB);
            throw new XunitException(
                $"The two parallel {phase} did not finish within {timeout}.\n" +
                $"Suite A:\n{partialA}\n" +
                $"Suite B:\n{partialB}");
        }

        return new PairOutputs(
            await ReadBoundedAsync(outputA),
            await ReadBoundedAsync(outputB),
            await ReadBoundedAsync(errorA),
            await ReadBoundedAsync(errorB));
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

    private static SuiteProcess StartBuild(
        string worktreeRoot,
        string tempRoot,
        string? sourceRevision)
    {
        var temp = Directory.CreateDirectory(tempRoot).FullName;
        var start = CreateSuiteStartInfo(worktreeRoot, temp);
        start.ArgumentList.Add("build");
        start.ArgumentList.Add("AgentAtrium.slnx");
        start.ArgumentList.Add("-p:UseSharedCompilation=false");
        if (!string.IsNullOrWhiteSpace(sourceRevision))
        {
            // The copied source has no .git, so stamp the same source revision the outer build has.
            start.ArgumentList.Add($"-p:SourceRevisionId={sourceRevision}");
        }

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("The parallel solution build process did not start.");
        return new SuiteProcess(process);
    }

    private static SuiteProcess StartSuite(
        string worktreeRoot,
        string tempRoot,
        string resultsRoot,
        string probePath)
    {
        var temp = Directory.CreateDirectory(tempRoot).FullName;
        var results = Directory.CreateDirectory(resultsRoot).FullName;
        var start = CreateSuiteStartInfo(worktreeRoot, temp);
        start.ArgumentList.Add("test");
        start.ArgumentList.Add("AgentAtrium.slnx");
        start.ArgumentList.Add("--no-build");
        start.ArgumentList.Add("--filter");
        // Exclude only the recursive isolation test method itself; every other test, including the
        // probe, runs.
        start.ArgumentList.Add(
            "FullyQualifiedName!~" + RecursiveIsolationTestFullName);
        start.ArgumentList.Add("--results-directory");
        start.ArgumentList.Add(results);
        start.ArgumentList.Add("--logger");
        start.ArgumentList.Add("console;verbosity=minimal");
        start.ArgumentList.Add("--logger");
        start.ArgumentList.Add("trx;LogFileName=results.trx");
        start.Environment[ParallelSuiteIsolationProbeTests.OutputVariable] = probePath;

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("The parallel test suite process did not start.");
        return new SuiteProcess(process);
    }

    private static ProcessStartInfo CreateSuiteStartInfo(string worktreeRoot, string temp)
    {
        var start = new ProcessStartInfo(ResolveDotnet())
        {
            WorkingDirectory = worktreeRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        start.Environment["TMPDIR"] = temp;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["UseSharedCompilation"] = "false";
        start.Environment["MSBUILDTERMINALLOGGER"] = "off";
        return start;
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

    private static SuiteResults ReadTrxResults(string path)
    {
        Assert.True(File.Exists(path), $"The suite did not write its TRX results at '{path}'.");
        var document = XDocument.Load(path);
        var counters = document.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "Counters")
            ?? throw new XunitException($"The TRX results at '{path}' have no Counters element.");
        int ReadCounter(string name) => int.Parse(
            counters.Attribute(name)?.Value ?? "0",
            CultureInfo.InvariantCulture);
        var testNames = document.Descendants()
            .Where(element => element.Name.LocalName == "UnitTestResult")
            .Select(element => element.Attribute("testName")?.Value ?? string.Empty)
            .ToArray();
        return new SuiteResults(
            ReadCounter("total"),
            ReadCounter("passed"),
            ReadCounter("failed"),
            ReadCounter("notExecuted"),
            testNames);
    }

    private static void AssertFullSuitePassed(SuiteResults results, string label)
    {
        // The child suite must be the full suite, not a filtered probe-only run.
        Assert.True(
            results.Total > 100,
            $"Suite {label} ran only {results.Total} tests; expected the full suite.");
        Assert.Equal(0, results.Failed);
        Assert.Equal(0, results.NotExecuted);
        Assert.Equal(results.Total, results.Passed);
        Assert.DoesNotContain(
            results.TestNames,
            name => name.Contains(
                nameof(TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass),
                StringComparison.Ordinal));
        Assert.Contains(
            results.TestNames,
            name => name.Contains(
                nameof(ParallelSuiteIsolationProbeTests.Probe_ReportsTheContainerDatabaseTempAndAssemblyUsedByThisProcess),
                StringComparison.Ordinal));
    }

    private static string FindSourceRoot()
    {
        var directory = new DirectoryInfo(
            Path.GetDirectoryName(typeof(ParallelTestSuiteIsolationTests).Assembly.Location)!);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "The worktree source root could not be located from " +
            typeof(ParallelTestSuiteIsolationTests).Assembly.Location);
    }

    private static string? ResolveSourceRevision()
    {
        var stamped = BuildStamp.Commit(typeof(ParallelTestSuiteIsolationTests).Assembly);
        if (!string.IsNullOrWhiteSpace(stamped))
        {
            return stamped;
        }

        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = FindSourceRoot(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("rev-parse");
            start.ArgumentList.Add("HEAD");
            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEndAsync();
            if (process.WaitForExit(10_000) && process.ExitCode == 0)
            {
                var revision = output.GetAwaiter().GetResult().Trim();
                return revision.Length == 0 ? null : revision;
            }
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.ComponentModel.Win32Exception or
            NotSupportedException)
        {
        }

        return null;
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

    private static void CopyWorktreeSource(string sourceRoot, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((sourceRoot, destinationRoot));
        while (pending.Count > 0)
        {
            var (source, destination) = pending.Pop();
            foreach (var directory in Directory.GetDirectories(source))
            {
                var name = Path.GetFileName(directory);
                if (ExcludedSourceDirectories.Contains(name))
                {
                    continue;
                }

                var target = Path.Combine(destination, name);
                Directory.CreateDirectory(target);
                pending.Push((directory, target));
            }

            foreach (var file in Directory.GetFiles(source))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, ".env", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = Path.Combine(destination, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static void AssertPathEqual(string expected, string actual)
    {
        Assert.True(
            string.Equals(NormalizePath(expected), NormalizePath(actual), PathComparison),
            $"Expected path '{expected}', but got '{actual}'.");
    }

    private static void AssertPathNotEqual(string first, string second)
    {
        Assert.NotEqual(NormalizePath(first), NormalizePath(second));
        Assert.False(
            string.Equals(NormalizePath(first), NormalizePath(second), PathComparison),
            $"Expected distinct paths, but both were '{first}'.");
    }

    private static void AssertPathUnder(string path, string root)
    {
        var normalizedPath = NormalizePath(path);
        var normalizedRoot = NormalizePath(root);
        Assert.True(
            normalizedPath.StartsWith(
                normalizedRoot + Path.DirectorySeparatorChar,
                PathComparison),
            $"Expected '{path}' to be inside '{root}'.");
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

    private sealed record PairOutputs(
        string StdoutA,
        string StdoutB,
        string StderrA,
        string StderrB);

    private sealed record SuiteResults(
        int Total,
        int Passed,
        int Failed,
        int NotExecuted,
        IReadOnlyList<string> TestNames);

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
