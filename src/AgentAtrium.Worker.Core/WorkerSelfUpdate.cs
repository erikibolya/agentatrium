using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>One self-update plan shared by the running worker and the detached applier.</summary>
/// <remarks>
/// Staging, backup, the applier copy and the plan file all live in one sibling directory beside the
/// install directory. Keeping them on the install volume is what lets the applier use atomic
/// <see cref="Directory.Move(string, string)"/>; a directory under %TEMP% may be on another volume
/// and Windows cannot move a directory across volumes.
/// </remarks>
public sealed record WorkerUpdatePlan(
    string SourcePath,
    string InstallDirectory,
    string StagingDirectory,
    string BackupDirectory,
    string PlanFilePath,
    string ApplierDirectory,
    string ConfirmationFilePath,
    int WorkerProcessId,
    string? ExpectedCommit,
    string? StagedCommit = null,
    int ConfirmationTimeoutSeconds = 120);

/// <summary>
/// Resolves the AgentAtrium source checkout a self-update publishes. It is deliberately never a
/// project repository: the worker rebuilds the platform code it runs, not the work it was assigned.
/// </summary>
public static class WorkerUpdateSource
{
    /// <summary>The project file that proves a directory is an AgentAtrium source checkout.</summary>
    public const string WorkerProjectRelativePath = "src/AgentAtrium.Worker/AgentAtrium.Worker.csproj";

    private const int MaxAncestorDepth = 8;

    /// <summary>
    /// Returns the checkout to publish. A configured path wins, otherwise the install directory and
    /// its ancestors are searched. Null means the worker cannot update itself and must not advertise
    /// the update capability.
    /// </summary>
    public static string? Resolve(string? configuredPath, string installDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            try
            {
                var configured = Path.GetFullPath(configuredPath.Trim());
                return IsSourceCheckout(configured) ? configured : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(Path.GetFullPath(installDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        for (var depth = 0; depth < MaxAncestorDepth && current is not null; depth++)
        {
            if (IsSourceCheckout(current.FullName))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    /// <summary>True when <paramref name="directory"/> contains the worker project file.</summary>
    public static bool IsSourceCheckout(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(
            directory,
            "src",
            "AgentAtrium.Worker",
            "AgentAtrium.Worker.csproj"));
}

/// <summary>
/// The process seam for a self-update. The default implementation publishes the worker from the
/// checkout and starts the detached applier; tests substitute it so no real build or restart runs.
/// </summary>
public interface IWorkerUpdateProcess
{
    /// <summary>
    /// True when the update must be completed by a detached applier (Windows tray swap+restart).
    /// False on hosts whose service manager restarts the worker after a synchronous install swap.
    /// Test doubles keep the default so they exercise the Windows applier seam on every OS.
    /// </summary>
    bool RequiresDetachedApplier => true;

    /// <summary>
    /// Builds and publishes the worker source into the plan's staging directory. Returns the staged
    /// build's commit when it can be read. Throws when the publish fails; the old worker stays up.
    /// </summary>
    Task<string?> BuildAsync(WorkerUpdatePlan plan, CancellationToken cancellationToken);

    /// <summary>
    /// Copies the staged build beside the install and starts that copy as the detached applier. The
    /// applier stops this process, swaps the staged build into place and starts the new worker.
    /// Throws when the applier cannot be started.
    /// </summary>
    void StartApplier(WorkerUpdatePlan plan);
}

/// <summary>A self-update failure with a human-readable reason.</summary>
public sealed class WorkerUpdateException(string message) : Exception(message);

/// <summary>The production build/applier runner. It never touches the install directory itself.</summary>
public sealed class WorkerUpdateProcess(WorkerConfig config) : IWorkerUpdateProcess
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public bool RequiresDetachedApplier => OperatingSystem.IsWindows();

    /// <summary>
    /// The platform host project published into the install directory on each OS. Windows keeps
    /// the tray WinExe; Linux/macOS use the cross-platform headless console host.
    /// </summary>
    public static string ProjectRelativePath() =>
        OperatingSystem.IsWindows()
            ? Path.Combine("src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj")
            : Path.Combine("src", "AgentAtrium.Worker.Headless", "AgentAtrium.Worker.Headless.csproj");

    public async Task<string?> BuildAsync(WorkerUpdatePlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var relativeProject = ProjectRelativePath();
        var project = Path.Combine(plan.SourcePath, relativeProject);
        if (!File.Exists(project))
        {
            throw new WorkerUpdateException(
                $"The update source '{plan.SourcePath}' does not contain {relativeProject}.");
        }

        Directory.CreateDirectory(plan.StagingDirectory);
        var configuration = string.IsNullOrWhiteSpace(config.UpdateBuildConfiguration)
            ? "Release"
            : config.UpdateBuildConfiguration.Trim();

        await PublishAsync(
            plan.SourcePath,
            project,
            plan.StagingDirectory,
            configuration,
            "worker",
            cancellationToken);

        // A worker-owned design render executes the pre-built renderer DLL from the worker host.
        // Publish it beside the worker so a self-update cannot leave an old renderer behind the
        // new platform code (for example with an outdated Tailwind or sandbox fix).
        var rendererRelative = Path.Combine(
            "src",
            "AgentAtrium.DesignRenderer",
            "AgentAtrium.DesignRenderer.csproj");
        var rendererProject = Path.Combine(plan.SourcePath, rendererRelative);
        if (File.Exists(rendererProject))
        {
            var rendererDirectory = Path.Combine(plan.StagingDirectory, "design-renderer");
            Directory.CreateDirectory(rendererDirectory);
            await PublishAsync(
                plan.SourcePath,
                rendererProject,
                rendererDirectory,
                configuration,
                "design renderer",
                cancellationToken);
        }

        return ReadStagedCommit(plan.StagingDirectory);
    }

    private async Task PublishAsync(
        string sourcePath,
        string project,
        string outputDirectory,
        string configuration,
        string label,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(config.UpdateDotnetPath)
                    ? "dotnet"
                    : config.UpdateDotnetPath,
                WorkingDirectory = sourcePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("publish");
        process.StartInfo.ArgumentList.Add(project);
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(configuration);
        process.StartInfo.ArgumentList.Add("-o");
        process.StartInfo.ArgumentList.Add(outputDirectory);
        process.StartInfo.ArgumentList.Add("/p:UseAppHost=true");
        process.StartInfo.ArgumentList.Add("--nologo");

        process.StartInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        process.StartInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        process.StartInfo.Environment["DOTNET_NOLOGO"] = "1";
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // The publisher is already being abandoned; the command reports the timeout.
            }

            throw;
        }

        var output = await stdout;
        var errors = await stderr;
        if (process.ExitCode != 0)
        {
            throw new WorkerUpdateException(
                $"dotnet publish of the {label} failed with exit code {process.ExitCode}.{Environment.NewLine}{Tail(errors, 1500)}{Environment.NewLine}{Tail(output, 500)}");
        }
    }

    public void StartApplier(WorkerUpdatePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var planDirectory = Path.GetDirectoryName(plan.PlanFilePath);
        if (!string.IsNullOrWhiteSpace(planDirectory))
        {
            Directory.CreateDirectory(planDirectory);
        }

        File.WriteAllText(plan.PlanFilePath, JsonSerializer.Serialize(plan, JsonOptions));

        // The applier is a copy of the staged build, not of the old install. The staged build is
        // the revision that contains this feature, so it understands --apply-update even when the
        // install directory still holds an older binary that would treat the flag as a stray tray
        // start. The copy also keeps the applier outside the directory it is about to replace.
        CopyDirectory(plan.StagingDirectory, plan.ApplierDirectory);
        var appHost = Path.Combine(plan.ApplierDirectory, "AgentAtrium.Worker.exe");
        var assembly = Path.Combine(plan.ApplierDirectory, "AgentAtrium.Worker.dll");

        ProcessStartInfo startInfo;
        if (File.Exists(appHost))
        {
            startInfo = new ProcessStartInfo
            {
                FileName = appHost,
                ArgumentList = { "--apply-update", plan.PlanFilePath },
                WorkingDirectory = plan.ApplierDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }
        else if (File.Exists(assembly))
        {
            startInfo = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(config.UpdateDotnetPath)
                    ? "dotnet"
                    : config.UpdateDotnetPath,
                ArgumentList = { assembly, "--apply-update", plan.PlanFilePath },
                WorkingDirectory = plan.ApplierDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }
        else
        {
            throw new WorkerUpdateException(
                $"The staged build in '{plan.StagingDirectory}' has no worker executable to run as the detached updater.");
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new WorkerUpdateException("The detached updater could not be started.");
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            throw new WorkerUpdateException(
                $"The staged build '{source}' does not exist, so the updater cannot be started.");
        }

        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }

        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(
                destination,
                Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>
    /// Reads the source revision from the published assembly's product version. The informational
    /// version travels to ProductVersion, so the staged build can report its own commit before it
    /// ever starts.
    /// </summary>
    public static string? ReadStagedCommit(string stagingDirectory)
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(stagingDirectory, "AgentAtrium.Worker.Headless.dll"),
                     Path.Combine(stagingDirectory, "AgentAtrium.Worker.dll"),
                     Path.Combine(stagingDirectory, "AgentAtrium.Worker.Core.dll")
                 })
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var productVersion = FileVersionInfo.GetVersionInfo(candidate).ProductVersion;
                var commit = BuildStamp.ParseCommit(productVersion);
                if (commit is not null)
                {
                    return commit;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A build without readable version metadata is not a build-commit failure; the
                // next heartbeat remains the authority and reports whatever the new binary says.
            }
        }

        return null;
    }

    private static string Tail(string value, int length) =>
        value.Length <= length ? value : value[^length..];
}

/// <summary>
/// Executes one <c>worker.update</c> command. It resolves the worker's own source checkout,
/// publishes to a staging directory on the install volume, checks the staged build matches the
/// platform's expected commit and only then starts the detached applier. Any failure is reported
/// before the old process is stopped, so a broken checkout or publish never takes the worker down.
/// </summary>
public sealed class WorkerUpdateExecutor : IWorkerCommandExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkerConfig _config;
    private readonly IWorkerUpdateProcess _process;
    private readonly WorkerPathMapper _mapper;

    public WorkerUpdateExecutor(WorkerConfig config, IWorkerUpdateProcess? process = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _process = process ?? new WorkerUpdateProcess(config);
        _mapper = new WorkerPathMapper(config.PathMappings);
    }

    public async Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(kind, WorkerCommandKinds.WorkerUpdate, StringComparison.Ordinal))
        {
            throw new WorkerUpdateException($"The update executor cannot run '{kind}'.");
        }

        var payload = ParsePayload(payloadJson);
        var installDirectory = _config.ResolveInstallDirectory();
        var sourcePath = ResolveSourcePath(payload.SourcePath, installDirectory);
        if (sourcePath is null)
        {
            throw new WorkerUpdateException(
                $"No AgentAtrium source checkout was found for install directory '{installDirectory}'. Set updateSourcePath in worker.json to the checkout that contains src/AgentAtrium.Worker/AgentAtrium.Worker.csproj.");
        }

        var root = CreateUpdateRoot(installDirectory);
        var expectedCommit = WorkerBuildDrift.Normalize(payload.ExpectedCommit);
        var buildSource = sourcePath;
        var temporarySource = false;
        if (!OperatingSystem.IsWindows() && expectedCommit is { Length: > 0 } linuxExpected)
        {
            // On Linux the worker checkout can be ahead of (or behind) the deployed platform
            // commit because reviewed merges are local. Build exactly the platform's expected
            // commit from a temporary detached worktree so the swapped binary matches the server.
            (buildSource, temporarySource) = await PrepareExpectedSourceAsync(
                sourcePath,
                linuxExpected,
                root,
                cancellationToken);
        }

        var plan = new WorkerUpdatePlan(
            buildSource,
            installDirectory,
            Path.Combine(root, "staging"),
            Path.Combine(root, "backup"),
            Path.Combine(root, "plan.json"),
            Path.Combine(root, "applier"),
            Path.Combine(root, "applied.json"),
            Environment.ProcessId,
            expectedCommit,
            ConfirmationTimeoutSeconds: ConfirmationTimeout(_config.HeartbeatSeconds));

        string? stagedCommit;
        try
        {
            stagedCommit = await _process.BuildAsync(plan, cancellationToken);
        }
        finally
        {
            if (temporarySource)
            {
                await RemoveTemporarySourceAsync(sourcePath, buildSource, CancellationToken.None);
            }
        }

        if (plan.ExpectedCommit is { } expected)
        {
            // Fail closed. A staged build that cannot report a commit cannot prove it is the build
            // the platform asked for, so restarting it would trade a known worker for an unknown one.
            if (stagedCommit is null)
            {
                throw new WorkerUpdateException(
                    $"The staged build does not report a source commit, but the platform expects '{expected}'. The old worker keeps running; check that the checkout is a git working tree.");
            }

            if (!string.Equals(expected, stagedCommit, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkerUpdateException(
                    $"The source checkout builds commit '{stagedCommit}', but the platform expects '{expected}'. The old worker keeps running; sync the checkout and retry.");
            }
        }

        var prepared = plan with { StagedCommit = stagedCommit };
        if (_process.RequiresDetachedApplier)
        {
            _process.StartApplier(prepared);
            return JsonSerializer.Serialize(
                new WorkerUpdateResult(
                    "scheduled",
                    stagedCommit ?? "unknown",
                    "The detached updater will stop this process, swap the staged build and restart the worker. The next heartbeat confirms the new commit."),
                JsonOptions);
        }

        // Linux/macOS: the host exits after this result is posted, so the service manager
        // (systemd Restart=always) starts the swapped build from the install directory. Swap
        // synchronously and restore the old install if anything fails.
        var swap = WorkerUpdateApplier.Swap(
            prepared.InstallDirectory,
            prepared.StagingDirectory,
            prepared.BackupDirectory);
        if (!swap.Swapped)
        {
            throw new WorkerUpdateException(
                $"The staged build could not be installed: {swap.Error ?? "unknown swap failure"}");
        }

        return JsonSerializer.Serialize(
            new WorkerUpdateResult(
                "scheduled",
                stagedCommit ?? "unknown",
                "The worker swapped the new build into its install directory and will exit so the service manager restarts it."),
            JsonOptions);
    }

    private static async Task<(string Path, bool Temporary)> PrepareExpectedSourceAsync(
        string sourcePath,
        string expectedCommit,
        string updateRoot,
        CancellationToken cancellationToken)
    {
        var head = await RunGitAsync(sourcePath, ["rev-parse", "HEAD"], cancellationToken);
        if (head.ExitCode != 0)
        {
            // Test/embedded fake checkouts have no real git history; the staged commit validation
            // below stays the authority and fails closed when it cannot prove the build.
            return (sourcePath, false);
        }

        if (string.Equals(head.StandardOutput.Trim(), expectedCommit, StringComparison.OrdinalIgnoreCase))
        {
            return (sourcePath, false);
        }

        var exists = await RunGitAsync(
            sourcePath,
            ["cat-file", "-e", expectedCommit + "^{commit}"],
            cancellationToken);
        if (exists.ExitCode != 0)
        {
            await RunGitAsync(sourcePath, ["fetch", "origin", "dev"], cancellationToken);
            exists = await RunGitAsync(
                sourcePath,
                ["cat-file", "-e", expectedCommit + "^{commit}"],
                cancellationToken);
        }

        if (exists.ExitCode != 0)
        {
            throw new WorkerUpdateException(
                $"The source checkout '{sourcePath}' does not contain the expected commit '{expectedCommit}'. Fetch the platform checkout and retry.");
        }

        var worktreePath = Path.Combine(updateRoot, "source");
        var add = await RunGitAsync(
            sourcePath,
            ["worktree", "add", "--detach", worktreePath, expectedCommit],
            cancellationToken);
        if (add.ExitCode != 0)
        {
            throw new WorkerUpdateException(
                $"The expected commit '{expectedCommit}' could not be checked out for the update: {add.StandardError.Trim()}");
        }

        return (worktreePath, true);
    }

    private static async Task RemoveTemporarySourceAsync(
        string sourcePath,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        await RunGitAsync(sourcePath, ["worktree", "remove", "--force", worktreePath], cancellationToken);
        try
        {
            if (Directory.Exists(worktreePath))
            {
                Directory.Delete(worktreePath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The enclosing update root is cleaned by the next update attempt.
        }
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // The update is being cancelled; the caller reports the cancellation.
            }

            throw;
        }

        return (process.ExitCode, await stdout, await stderr);
    }

    private string? ResolveSourcePath(string? payloadSource, string installDirectory)
    {
        if (!string.IsNullOrWhiteSpace(payloadSource))
        {
            return WorkerUpdateSource.Resolve(_mapper.Map(payloadSource), installDirectory);
        }

        if (!string.IsNullOrWhiteSpace(_config.UpdateSourcePath))
        {
            return WorkerUpdateSource.Resolve(_mapper.Map(_config.UpdateSourcePath), installDirectory);
        }

        return WorkerUpdateSource.Resolve(null, installDirectory);
    }

    /// <summary>
    /// Creates the update workspace beside the install directory. The sibling location is the
    /// contract that makes the applier's directory moves atomic: the install, staging and backup
    /// are always on the same volume, whatever volume the install itself lives on.
    /// </summary>
    private static string CreateUpdateRoot(string installDirectory)
    {
        var full = Path.GetFullPath(installDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full);
        var leaf = Path.GetFileName(full);
        if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(leaf))
        {
            throw new WorkerUpdateException(
                $"The install directory '{installDirectory}' is a volume root, so no sibling staging directory can be created. Set updateInstallDirectory to a real folder.");
        }

        var prefix = "." + leaf + ".update-";
        CleanupPreviousUpdates(parent, prefix);
        var root = Path.Combine(
            parent,
            prefix + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>
    /// Removes update roots left by earlier attempts. Only directories with this install's exact
    /// prefix are touched, and a failure is ignored: a leftover directory is diagnostics, not an
    /// update failure.
    /// </summary>
    private static void CleanupPreviousUpdates(string parent, string prefix)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(
                         parent,
                         prefix + "*",
                         SearchOption.TopDirectoryOnly))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A stuck directory must not block a new update.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Enumeration of a disappearing parent is harmless.
        }
    }

    /// <summary>
    /// The applier waits for the new worker's first successful heartbeat. A short heartbeat gets a
    /// short wait; a slow worker gets two intervals plus startup, bounded so a broken build cannot
    /// hold the applier forever.
    /// </summary>
    private static int ConfirmationTimeout(int heartbeatSeconds) =>
        Math.Clamp(heartbeatSeconds * 2 + 30, 60, 600);

    private static WorkerUpdatePayload ParsePayload(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return new WorkerUpdatePayload();
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerUpdatePayload>(payloadJson, JsonOptions)
                ?? new WorkerUpdatePayload();
        }
        catch (JsonException ex)
        {
            throw new WorkerUpdateException($"The worker.update payload is not valid JSON: {ex.Message}");
        }
    }
}
