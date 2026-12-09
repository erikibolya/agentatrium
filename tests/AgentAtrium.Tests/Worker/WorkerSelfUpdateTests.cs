using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The worker-side self-update path. A successful publish starts the detached applier; a failed or
/// mismatched publish never touches the running install, which is what keeps the old worker alive.
/// </summary>
public sealed class WorkerSelfUpdateTests
{
    [Fact]
    public async Task Update_BuildsPublishesAndStartsTheDetachedApplier()
    {
        using var source = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, "src", "AgentAtrium.Worker"));
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj"),
            "<Project />");
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = "new1234" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig { UpdateInstallDirectory = install.Path },
            process);

        var result = await executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            $$"""{"sourcePath":"{{source.Path.Replace("\\", "\\\\")}}","expectedCommit":"new1234"}""");

        Assert.True(process.BuildStarted);
        Assert.True(process.ApplierStarted);
        Assert.NotNull(process.Plan);
        Assert.Equal(install.Path, process.Plan!.InstallDirectory);
        Assert.NotEqual(install.Path, process.Plan.ApplierDirectory);
        Assert.StartsWith(
            Path.GetTempPath(),
            process.Plan.ApplierDirectory,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"status\":\"scheduled\"", result, StringComparison.Ordinal);
        Assert.Contains("new1234", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_WhenThePublishFails_LeavesTheOldWorkerRunning()
    {
        using var source = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, "src", "AgentAtrium.Worker"));
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj"),
            "<Project />");
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess
        {
            Failure = new WorkerUpdateException("dotnet publish failed with exit code 1.")
        };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig { UpdateInstallDirectory = install.Path },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            $$"""{"sourcePath":"{{source.Path.Replace("\\", "\\\\")}}"}"""));

        Assert.Contains("dotnet publish failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(process.BuildStarted);
        // The applier is what stops and replaces the running process. It must never be started
        // after a failed publish.
        Assert.False(process.ApplierStarted);
    }

    [Fact]
    public async Task Update_WhenTheStagedCommitDiffersFromThePlatformCommit_DoesNotRestart()
    {
        using var source = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, "src", "AgentAtrium.Worker"));
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj"),
            "<Project />");
        using var install = new TemporaryDirectory();
        var process = new FakeUpdateProcess { Commit = "old9999" };
        var executor = new WorkerUpdateExecutor(
            new WorkerConfig { UpdateInstallDirectory = install.Path },
            process);

        var error = await Assert.ThrowsAsync<WorkerUpdateException>(() => executor.ExecuteAsync(
            WorkerCommandKinds.WorkerUpdate,
            $$"""{"sourcePath":"{{source.Path.Replace("\\", "\\\\")}}","expectedCommit":"new1234"}"""));

        Assert.Contains("old9999", error.Message, StringComparison.Ordinal);
        Assert.Contains("new1234", error.Message, StringComparison.Ordinal);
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
