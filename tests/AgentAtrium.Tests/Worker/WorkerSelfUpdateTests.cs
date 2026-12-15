using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The worker-side self-update path. A successful publish starts the detached applier; a failed,
/// commit-less or mismatched publish never touches the running install, which is what keeps the old
/// worker alive. Staging and backup are siblings of the install so the swap never moves a directory
/// across volumes.
/// </summary>
public sealed class WorkerSelfUpdateTests
{
    [Fact]
    public void ProjectRelativePath_SelectsTheWorkerHostProjectForThisPlatform()
    {
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine("src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj")
            : Path.Combine("src", "AgentAtrium.Worker.Headless", "AgentAtrium.Worker.Headless.csproj");

        Assert.Equal(expected, WorkerUpdateProcess.ProjectRelativePath());
    }

    [Fact]
    public async Task Update_BuildsPublishesAndStartsTheDetachedApplierBesideTheInstall()
    {
        using var source = await CreateSourceAsync();
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = "new1234" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install.Path,
                UpdateSourcePath = source.Path
            },
            process);

        var result = await executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            """{"expectedCommit":"new1234"}""");

        Assert.True(process.BuildStarted);
        Assert.True(process.ApplierStarted);
        Assert.NotNull(process.Plan);
        Assert.Equal(install.Path, process.Plan!.InstallDirectory);
        AssertSectionBesideInstall(install.Path, process.Plan.StagingDirectory);
        AssertSectionBesideInstall(install.Path, process.Plan.BackupDirectory);
        AssertSectionBesideInstall(install.Path, process.Plan.ApplierDirectory);
        AssertSectionBesideInstall(install.Path, process.Plan.ConfirmationFilePath);
        Assert.Contains("\"status\":\"scheduled\"", result, StringComparison.Ordinal);
        Assert.Contains("new1234", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_ResolvesTheWorkerOwnCheckoutInsteadOfAProjectRepository()
    {
        using var source = await CreateSourceAsync();
        var install = Path.Combine(source.Path, "artifacts", "worker");
        Directory.CreateDirectory(install);
        var process = new FakeUpdateProcess { Commit = "new1234" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install
                // No configured source: the worker walks up from the install directory.
            },
            process);

        await executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            """{"expectedCommit":"new1234"}""");

        Assert.Equal(
            Path.GetFullPath(source.Path),
            Path.GetFullPath(process.Plan!.SourcePath));
    }

    [Fact]
    public async Task Update_WhenTheSourceIsNotAnAgentAtriumCheckout_FailsBeforeAnyRestart()
    {
        using var notACheckout = new TemporaryDirectory();
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = "new1234" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install.Path,
                UpdateSourcePath = notACheckout.Path
            },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            """{"expectedCommit":"new1234"}"""));

        Assert.Contains("updateSourcePath", error.Message, StringComparison.Ordinal);
        Assert.False(process.BuildStarted);
        Assert.False(process.ApplierStarted);
    }

    [Fact]
    public async Task Update_WhenThePublishFails_LeavesTheOldWorkerRunning()
    {
        using var source = await CreateSourceAsync();
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess
        {
            Failure = new WorkerUpdateException("dotnet publish failed with exit code 1.")
        };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install.Path,
                UpdateSourcePath = source.Path
            },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            "{}"));

        Assert.Contains("dotnet publish failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(process.BuildStarted);
        // The applier is what stops and replaces the running process. It must never be started
        // after a failed publish.
        Assert.False(process.ApplierStarted);
    }

    [Fact]
    public async Task Update_WhenTheStagedCommitDiffersFromThePlatformCommit_DoesNotRestart()
    {
        using var source = await CreateSourceAsync();
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = "old9999" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install.Path,
                UpdateSourcePath = source.Path
            },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            """{"expectedCommit":"new1234"}"""));

        Assert.Contains("old9999", error.Message, StringComparison.Ordinal);
        Assert.Contains("new1234", error.Message, StringComparison.Ordinal);
        Assert.False(process.ApplierStarted);
    }

    [Fact]
    public async Task Update_WhenTheStagedBuildHasNoCommitButOneIsExpected_FailsClosed()
    {
        using var source = await CreateSourceAsync();
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = null };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig
            {
                UpdateInstallDirectory = install.Path,
                UpdateSourcePath = source.Path
            },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            """{"expectedCommit":"new1234"}"""));

        Assert.Contains("does not report a source commit", error.Message, StringComparison.Ordinal);
        Assert.False(process.ApplierStarted);
    }

    [Fact]
    public void UpdateLane_IsSeparateFromGitAndVerify()
    {
        Assert.Equal(
            WorkerCommandLane.WorkerUpdate,
            WorkerCommandLanes.Resolve(WorkerCommandKinds.WorkerUpdate, "{}"));
        Assert.Equal(TimeSpan.FromMinutes(20), WorkerCommandTimeouts.ForCommand(
            WorkerCommandKinds.WorkerUpdate,
            "{}"));
    }

    [Fact]
    public void Apply_WhenTheNewWorkerConfirmsItsHeartbeat_KeepsTheNewBuildAndRemovesTheBackup()
    {
        using var root = new TemporaryDirectory();
        var (plan, install) = SeedSwap(root.Path);
        var host = new FakeHost { Confirms = true };

        var exit = WorkerUpdateApplier.Apply(plan, host, TextWriter.Null);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(Directory.Exists(plan.BackupDirectory));
        Assert.Contains(plan.WorkerProcessId, host.Stopped);
    }

    [Fact]
    public async Task Apply_WhenTheApplierIsAChildOfTheOldWorker_StopsOnlyTheParentAndConfirmsTheNewBuild()
    {
        using var root = new TemporaryDirectory();
        var install = Path.Combine(root.Path, "install");
        var staging = Path.Combine(root.Path, "staging");
        var backup = Path.Combine(root.Path, "backup");
        var applierDirectory = Path.Combine(root.Path, "applier");
        var planFile = Path.Combine(root.Path, "plan.json");
        var appliedFile = Path.Combine(root.Path, "applied.json");
        var pidFile = Path.Combine(root.Path, "old-worker.pid");
        var goFile = Path.Combine(root.Path, "go");
        var childPidFile = Path.Combine(root.Path, "applier.pid");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");
        File.WriteAllText(Path.Combine(staging, "new.txt"), "new");

        // Stage the probe under the worker host name. When the applier starts the new worker from
        // the install directory, the probe writes the heartbeat confirmation with the staged commit.
        var probeDirectory = Path.Combine(AppContext.BaseDirectory, "probe");
        Assert.True(Directory.Exists(probeDirectory), $"The update probe was not copied to '{probeDirectory}'.");
        foreach (var file in Directory.EnumerateFiles(probeDirectory))
        {
            File.Copy(file, Path.Combine(staging, Path.GetFileName(file)), overwrite: true);
        }

        var probe = Path.Combine(
            probeDirectory,
            OperatingSystem.IsWindows() ? "AgentAtrium.Worker.exe" : "AgentAtrium.Worker");
        Assert.True(File.Exists(probe), $"The update probe executable was not found at '{probe}'.");
        var start = new ProcessStartInfo(probe)
        {
            WorkingDirectory = probeDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("old-worker");
        start.ArgumentList.Add(pidFile);
        start.ArgumentList.Add(goFile);
        start.ArgumentList.Add(childPidFile);
        start.ArgumentList.Add(planFile);
        start.Environment["AGENTATRIUM_TEST_STOP_GRACE_MS"] = "500";
        start.Environment["AGENTATRIUM_TEST_COMMIT"] = "new1234";

        using var oldWorker = Process.Start(start);
        Assert.NotNull(oldWorker);
        int? childPid = null;
        try
        {
            await WaitForFileAsync(pidFile, TimeSpan.FromSeconds(15));
            var oldWorkerPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
            Assert.Equal(oldWorker.Id, oldWorkerPid);

            var plan = new WorkerUpdatePlan(
                SourcePath: Path.Combine(root.Path, "source"),
                InstallDirectory: install,
                StagingDirectory: staging,
                BackupDirectory: backup,
                PlanFilePath: planFile,
                ApplierDirectory: applierDirectory,
                ConfirmationFilePath: appliedFile,
                WorkerProcessId: oldWorkerPid,
                ExpectedCommit: "new1234",
                StagedCommit: "new1234",
                ConfirmationTimeoutSeconds: 30);
            await File.WriteAllTextAsync(
                planFile,
                JsonSerializer.Serialize(plan, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            // The old worker spawns the applier as its child, reproducing the real process tree
            // where a tree kill on the parent includes the calling applier.
            await File.WriteAllTextAsync(goFile, "go");
            await WaitForFileAsync(childPidFile, TimeSpan.FromSeconds(15));
            childPid = int.Parse((await File.ReadAllTextAsync(childPidFile)).Trim());
            Assert.NotEqual(oldWorker.Id, childPid);

            await WaitForConditionAsync(
                () => !File.Exists(planFile) &&
                      WorkerUpdateConfirmation.IsConfirmed(appliedFile, "new1234") &&
                      !Directory.Exists(backup),
                TimeSpan.FromSeconds(20));

            await oldWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(oldWorker.HasExited);
            Assert.True(File.Exists(Path.Combine(install, "new.txt")));
            Assert.False(File.Exists(Path.Combine(install, "old.txt")));
            Assert.False(Directory.Exists(staging));
            Assert.False(Directory.Exists(backup));
            Assert.True(WorkerUpdateConfirmation.IsConfirmed(appliedFile, "new1234"));

            var log = await File.ReadAllTextAsync(Path.ChangeExtension(planFile, ".log"));
            Assert.Contains("The worker did not exit; stopping only that process.", log, StringComparison.Ordinal);
            Assert.Contains("The old worker process was stopped.", log, StringComparison.Ordinal);
            Assert.Contains("The new worker confirmed commit 'new1234'.", log, StringComparison.Ordinal);
            Assert.DoesNotContain("Cannot be used to terminate", log, StringComparison.Ordinal);
        }
        finally
        {
            KillIfRunning(oldWorker);
            if (childPid is { } pid)
            {
                TryKill(pid);
            }
        }
    }

    [Fact]
    public void Apply_WhenTheNewWorkerNeverConfirms_RestoresAndRestartsTheOldBuild()
    {
        using var root = new TemporaryDirectory();
        var (plan, install) = SeedSwap(root.Path);
        var host = new FakeHost { Confirms = false };

        var exit = WorkerUpdateApplier.Apply(plan, host, TextWriter.Null);

        Assert.Equal(4, exit);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(Directory.Exists(plan.BackupDirectory));
        Assert.Equal(2, host.StartedAt.Count);
        Assert.Equal(install, host.StartedAt[0]);
        Assert.Equal(install, host.StartedAt[1]);
    }

    [Fact]
    public void Apply_WhenTheNewWorkerCannotStart_RestoresAndRestartsTheOldBuild()
    {
        using var root = new TemporaryDirectory();
        var (plan, install) = SeedSwap(root.Path);
        var host = new FakeHost { StartSucceeds = false };

        var exit = WorkerUpdateApplier.Apply(plan, host, TextWriter.Null);

        Assert.Equal(2, exit);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(Directory.Exists(plan.BackupDirectory));
        Assert.Equal(2, host.StartedAt.Count);
    }

    [Fact]
    public void Apply_WithoutAStagedBuild_DoesNotStopTheWorker()
    {
        using var root = new TemporaryDirectory();
        var (plan, install) = SeedSwap(root.Path);
        Directory.Delete(plan.StagingDirectory, recursive: true);
        var host = new FakeHost { Confirms = true };

        var exit = WorkerUpdateApplier.Apply(plan, host, TextWriter.Null);

        Assert.Equal(1, exit);
        Assert.Empty(host.Stopped);
        Assert.Empty(host.StartedAt);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
    }

    [Fact]
    public void Confirmation_RequiresTheExpectedCommit()
    {
        using var root = new TemporaryDirectory();
        var path = Path.Combine(root.Path, "applied.json");
        WorkerUpdateConfirmation.TryWrite(path, "new1234", DateTimeOffset.UtcNow);

        Assert.True(WorkerUpdateConfirmation.IsConfirmed(path, "new1234"));
        Assert.False(WorkerUpdateConfirmation.IsConfirmed(path, "old9999"));
        Assert.False(WorkerUpdateConfirmation.IsConfirmed(
            Path.Combine(root.Path, "missing.json"),
            null));
    }

    [Fact]
    public void MoveOrCopy_WhenThePlatformRefusesTheMove_CopiesAllFilesAndRemovesTheSource()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var destination = Path.Combine(root.Path, "destination");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        File.WriteAllText(Path.Combine(source, "nested", "b.txt"), "b");

        // Windows refuses a directory move between volumes with an IOException.
        WorkerUpdateApplier.MoveOrCopy(
            source,
            destination,
            (_, _) => throw new IOException("move does not work across volumes"));

        Assert.False(Directory.Exists(source));
        Assert.Equal("a", File.ReadAllText(Path.Combine(destination, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(destination, "nested", "b.txt")));
    }

    [Fact]
    public void Swap_MovesTheStagedBuildIntoPlaceAndKeepsTheOldOneAsBackup()
    {
        using var root = new TemporaryDirectory();
        var install = Path.Combine(root.Path, "install");
        var staging = Path.Combine(root.Path, "staging");
        var backup = Path.Combine(root.Path, "backup");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");
        File.WriteAllText(Path.Combine(staging, "new.txt"), "new");

        var result = WorkerUpdateApplier.Swap(install, staging, backup);

        Assert.True(result.Swapped, result.Error);
        Assert.True(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(backup, "old.txt")));
    }

    [Fact]
    public void Swap_WhenTheStagedMoveFails_RestoresTheOldInstall()
    {
        using var root = new TemporaryDirectory();
        var install = Path.Combine(root.Path, "install");
        var staging = Path.Combine(root.Path, "staging");
        var backup = Path.Combine(root.Path, "backup");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");
        File.WriteAllText(Path.Combine(staging, "new.txt"), "new");

        // The install-to-backup move succeeds; swapping the staged build in then fails, as a locked
        // directory does on Windows. The old install must be restored before the applier returns.
        void Move(string source, string destination)
        {
            if (string.Equals(source, staging, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The directory is in use.");
            }

            Directory.Move(source, destination);
        }

        var result = WorkerUpdateApplier.Swap(install, staging, backup, Move);

        Assert.False(result.Swapped);
        Assert.Contains("in use", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void Swap_WhenTheCopyFallbackFailsPartway_RestoresTheOldInstallWithoutAPartialBuild()
    {
        using var root = new TemporaryDirectory();
        var install = Path.Combine(root.Path, "install");
        var staging = Path.Combine(root.Path, "staging");
        var backup = Path.Combine(root.Path, "backup");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");
        File.WriteAllText(Path.Combine(staging, "new.txt"), "new");

        // The cross-volume copy fallback can create part of the destination and then fail. That
        // partial install must be removed before the backup is restored.
        void Move(string source, string destination)
        {
            if (string.Equals(source, staging, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "partial.txt"), "partial");
                throw new IOException("The copy failed partway.");
            }

            Directory.Move(source, destination);
        }

        var result = WorkerUpdateApplier.Swap(install, staging, backup, Move);

        Assert.False(result.Swapped);
        Assert.True(result.InstallReady);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
        Assert.False(File.Exists(Path.Combine(install, "partial.txt")));
        Assert.False(File.Exists(Path.Combine(install, "new.txt")));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void Apply_WhenTheOldInstallCannotBeRestored_DoesNotStartThePartialBuild()
    {
        using var root = new TemporaryDirectory();
        var (plan, install) = SeedSwap(root.Path);
        var host = new FakeHost { Confirms = true };

        // Neither the staged swap nor the restore can complete: the install directory is left in
        // an unknown state, so the applier must not start anything from it.
        void Move(string source, string destination)
        {
            if (string.Equals(source, plan.StagingDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(destination);
                throw new IOException("The copy failed partway.");
            }

            if (string.Equals(source, plan.BackupDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The restore failed.");
            }

            Directory.Move(source, destination);
        }

        var exit = WorkerUpdateApplier.Apply(plan, host, TextWriter.Null, Move);

        Assert.Equal(1, exit);
        Assert.Single(host.Stopped);
        Assert.Empty(host.StartedAt);
        // The backup stays for manual recovery instead of being discarded with the failed install.
        Assert.True(Directory.Exists(plan.BackupDirectory));
        Assert.True(File.Exists(Path.Combine(plan.BackupDirectory, "old.txt")));
    }

    [Fact]
    public void Swap_WithoutAStagedBuild_LeavesTheInstallUntouched()
    {
        using var root = new TemporaryDirectory();
        var install = Path.Combine(root.Path, "install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");

        var result = WorkerUpdateApplier.Swap(
            install,
            Path.Combine(root.Path, "missing-staging"),
            Path.Combine(root.Path, "backup"));

        Assert.False(result.Swapped);
        Assert.True(File.Exists(Path.Combine(install, "old.txt")));
    }

    private static async Task<TemporaryDirectory> CreateSourceAsync()
    {
        var source = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, "src", "AgentAtrium.Worker"));
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj"),
            "<Project />");
        return source;
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        await WaitForConditionAsync(() => File.Exists(path), timeout);
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(condition(), $"Condition was not met within {timeout.TotalSeconds:0} seconds.");
    }

    private static void KillIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                process.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
            // Best-effort test cleanup.
        }
    }

    private static void TryKill(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                process.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
            // The probe already exited or could not be stopped; best-effort cleanup.
        }
    }

    private static (WorkerUpdatePlan Plan, string Install) SeedSwap(string root)
    {
        var install = Path.Combine(root, "install");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(install, "old.txt"), "old");
        File.WriteAllText(Path.Combine(staging, "new.txt"), "new");
        var plan = new WorkerUpdatePlan(
            SourcePath: Path.Combine(root, "source"),
            InstallDirectory: install,
            StagingDirectory: staging,
            BackupDirectory: Path.Combine(root, "backup"),
            PlanFilePath: Path.Combine(root, "plan.json"),
            ApplierDirectory: Path.Combine(root, "applier"),
            ConfirmationFilePath: Path.Combine(root, "applied.json"),
            WorkerProcessId: 1234,
            ExpectedCommit: "new1234",
            StagedCommit: "new1234",
            ConfirmationTimeoutSeconds: 30);
        return (plan, install);
    }

    /// <summary>
    /// A staging, backup or applier directory must be a sibling of the install. Same parent means
    /// same volume, which is what the applier's atomic directory moves require.
    /// </summary>
    private static void AssertSectionBesideInstall(string install, string section)
    {
        var installParent = Path.GetDirectoryName(Path.GetFullPath(install))!;
        var updateRoot = Path.GetDirectoryName(Path.GetFullPath(section))!;
        Assert.Equal(installParent, Path.GetDirectoryName(updateRoot));
    }

    private sealed class FakeUpdateProcess : IWorkerUpdateProcess
    {
        public bool BuildStarted { get; private set; }

        public bool ApplierStarted { get; private set; }

        public WorkerUpdatePlan? Plan { get; private set; }

        public string? Commit { get; init; }

        public Exception? Failure { get; init; }

        public Task<string?> BuildAsync(WorkerUpdatePlan plan, CancellationToken cancellationToken)
        {
            BuildStarted = true;
            Plan = plan;
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult(Commit);
        }

        public void StartApplier(WorkerUpdatePlan plan)
        {
            Plan = plan;
            ApplierStarted = true;
        }
    }

    private sealed class FakeHost : IWorkerUpdateHost
    {
        public bool Confirms { get; init; }

        public bool StartSucceeds { get; init; } = true;

        public List<int> Stopped { get; } = [];

        public List<string?> StartedAt { get; } = [];

        public void StopWorker(int processId) => Stopped.Add(processId);

        public int? StartWorker(string installDirectory, string? confirmationFilePath)
        {
            StartedAt.Add(installDirectory);
            return StartSucceeds ? 100 + StartedAt.Count : null;
        }

        public bool WaitForConfirmation(
            int processId,
            string confirmationFilePath,
            string? expectedCommit,
            TimeSpan timeout) => Confirms;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentatrium-self-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }
    }
}
