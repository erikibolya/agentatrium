using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>One self-update plan shared by the running worker and the detached applier.</summary>
public sealed record WorkerUpdatePlan(
    string SourcePath,
    string InstallDirectory,
    string StagingDirectory,
    string BackupDirectory,
    string PlanFilePath,
    string ApplierDirectory,
    int WorkerProcessId,
    string? ExpectedCommit);

/// <summary>
/// The process seam for a self-update. The default implementation publishes the worker from the
/// checkout and starts the detached applier; tests substitute it so no real build or restart runs.
/// </summary>
public interface IWorkerUpdateProcess
{
    /// <summary>
    /// Builds and publishes the worker source into the plan's staging directory. Returns the staged
    /// build's commit when it can be read. Throws when the publish fails; the old worker stays up.
    /// </summary>
    Task<string?> BuildAsync(WorkerUpdatePlan plan, CancellationToken cancellationToken);

    /// <summary>
    /// Starts the detached applier that stops this process, swaps the staged build into place and
    /// starts the new worker. Throws when the applier cannot be started.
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

    public async Task<string?> BuildAsync(WorkerUpdatePlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var project = Path.Combine(
            plan.SourcePath,
            "src",
            "AgentAtrium.Worker",
            "AgentAtrium.Worker.csproj");
        if (!File.Exists(project))
        {
            throw new WorkerUpdateException(
                $"The update source '{plan.SourcePath}' does not contain src/AgentAtrium.Worker/AgentAtrium.Worker.csproj.");
        }

        Directory.CreateDirectory(plan.StagingDirectory);
        var configuration = string.IsNullOrWhiteSpace(config.UpdateBuildConfiguration)
            ? "Release"
            : config.UpdateBuildConfiguration.Trim();

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(config.UpdateDotnetPath)
                    ? "dotnet"
                    : config.UpdateDotnetPath,
                WorkingDirectory = plan.SourcePath,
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
        process.StartInfo.ArgumentList.Add(plan.StagingDirectory);
        process.StartInfo.ArgumentList.Add("/p:UseAppHost=true");
        process.StartInfo.ArgumentList.Add("--nologo");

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
                $"dotnet publish failed with exit code {process.ExitCode}.{Environment.NewLine}{Tail(errors, 1500)}{Environment.NewLine}{Tail(output, 500)}");
        }

        return ReadStagedCommit(plan.StagingDirectory);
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

        // The applier must not run from the install directory: Windows locks a running executable
        // and cannot move the folder that contains it. Copy the current worker beside the plan and
        // start that copy; it applies the plan without being inside the directory it replaces.
        CopyDirectory(plan.InstallDirectory, plan.ApplierDirectory);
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
                $"The running worker could not be copied to '{plan.ApplierDirectory}' for the detached updater.");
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
                $"The install directory '{source}' does not exist, so the updater cannot be staged.");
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
/// Executes one <c>worker.update</c> command. It validates the source, publishes to a staging
/// directory, checks the staged build matches the platform's expected commit and only then starts
/// the detached applier. Any failure is reported before the old process is stopped, so a broken
/// checkout or publish never takes the worker down.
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
        var sourcePath = _mapper.Map(payload.SourcePath);
        if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
        {
            throw new WorkerUpdateException(
                $"The update source checkout '{sourcePath}' does not exist on this worker.");
        }

        var installDirectory = ResolveInstallDirectory();
        var root = Path.Combine(
            Path.GetTempPath(),
            "AgentAtrium",
            "update-" + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(root);
        var plan = new WorkerUpdatePlan(
            sourcePath,
            installDirectory,
            Path.Combine(root, "staging"),
            Path.Combine(root, "backup"),
            Path.Combine(root, "plan.json"),
            Path.Combine(root, "applier"),
            Environment.ProcessId,
            WorkerBuildDrift.Normalize(payload.ExpectedCommit));

        var stagedCommit = await _process.BuildAsync(plan, cancellationToken);
        if (plan.ExpectedCommit is { } expected &&
            stagedCommit is { } staged &&
            !string.Equals(expected, staged, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkerUpdateException(
                $"The source checkout builds commit '{staged}', but the platform expects '{expected}'. The old worker keeps running; sync the checkout and retry.");
        }

        _process.StartApplier(plan);

        return JsonSerializer.Serialize(
            new WorkerUpdateResult(
                "scheduled",
                stagedCommit ?? "unknown",
                "The detached updater will stop this process, swap the staged build and restart the worker."),
            JsonOptions);
    }

    private string ResolveInstallDirectory()
    {
        var configured = _config.UpdateInstallDirectory?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    private static WorkerUpdatePayload ParsePayload(string payloadJson)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<WorkerUpdatePayload>(payloadJson, JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.SourcePath))
            {
                throw new WorkerUpdateException("The worker.update payload has no source path.");
            }

            return payload;
        }
        catch (JsonException ex)
        {
            throw new WorkerUpdateException($"The worker.update payload is not valid JSON: {ex.Message}");
        }
    }
}
