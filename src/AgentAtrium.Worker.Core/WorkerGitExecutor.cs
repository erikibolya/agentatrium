using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Worker.Core;

/// <summary>Executes git/worktree and verify commands against the worker's local repository.</summary>
public sealed class WorkerGitExecutor : IWorkerCommandExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly GitWorktreeService _worktrees;
    private readonly ProcessCommandRunner _commands;
    private readonly WorkerPathMapper _paths;

    public WorkerGitExecutor(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        _commands = new ProcessCommandRunner();
        _paths = new WorkerPathMapper(config.PathMappings);
    }

    public async Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        switch (kind)
        {
            case WorkerCommandKinds.GitResolveHandle:
            {
                var request = Deserialize<WorkerWorktreeRequest>(payloadJson);
                var handle = await _worktrees.ResolveHandleAsync(
                    ToProject(request.Project),
                    ToTask(request.Task),
                    cancellationToken);
                return Serialize(handle);
            }
            case WorkerCommandKinds.GitCreate:
            {
                var request = Deserialize<WorkerWorktreeRequest>(payloadJson);
                var handle = await _worktrees.CreateAsync(
                    ToProject(request.Project),
                    ToTask(request.Task),
                    cancellationToken);
                return Serialize(handle);
            }
            case WorkerCommandKinds.GitEnsure:
            {
                var request = Deserialize<WorkerWorktreeRequest>(payloadJson);
                var result = await _worktrees.EnsureWithResultAsync(
                    ToProject(request.Project),
                    ToTask(request.Task),
                    cancellationToken);
                return Serialize(new WorkerWorktreeEnsure(result.Handle, result.Kind));
            }
            case WorkerCommandKinds.GitIsDirty:
            {
                var payload = Deserialize<HandlePayload>(payloadJson);
                return Serialize(await _worktrees.IsDirtyAsync(ToHandle(payload.Handle), cancellationToken));
            }
            case WorkerCommandKinds.GitCommitAll:
            {
                var payload = Deserialize<WorkerCommitRequest>(payloadJson);
                return Serialize(await _worktrees.CommitAllAsync(
                    ToHandle(payload.Handle),
                    payload.Message,
                    cancellationToken));
            }
            case WorkerCommandKinds.GitDiffStat:
            {
                var payload = Deserialize<HandlePayload>(payloadJson);
                return Serialize(await _worktrees.DiffStatAsync(ToHandle(payload.Handle), cancellationToken));
            }
            case WorkerCommandKinds.GitDiffStatAgainstBase:
            {
                var payload = Deserialize<HandlePayload>(payloadJson);
                return Serialize(await _worktrees.DiffStatAgainstBaseAsync(
                    ToHandle(payload.Handle),
                    cancellationToken));
            }
            case WorkerCommandKinds.GitResolveHead:
            {
                var payload = Deserialize<HandlePayload>(payloadJson);
                return Serialize(await _worktrees.ResolveHeadAsync(ToHandle(payload.Handle), cancellationToken));
            }
            case WorkerCommandKinds.GitRemove:
            {
                var payload = Deserialize<RemovePayload>(payloadJson);
                await _worktrees.RemoveAsync(ToHandle(payload.Handle), payload.Force, cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.GitMerge:
            {
                var payload = Deserialize<WorkerMergeRequest>(payloadJson);
                var result = await _worktrees.MergeIntoDefaultBranchAsync(
                    ToProject(payload.Project),
                    payload.SourceBranch,
                    payload.ExpectedCommitSha,
                    payload.Message,
                    cancellationToken);
                return Serialize(result);
            }
            case WorkerCommandKinds.GitIntegrateDefaultBranch:
            {
                var payload = Deserialize<WorkerIntegrationRequest>(payloadJson);
                var result = await _worktrees.IntegrateDefaultBranchAsync(
                    ToProject(payload.Project),
                    ToHandle(payload.Handle),
                    payload.ExpectedCommitSha,
                    payload.Strategy,
                    cancellationToken);
                return Serialize(result);
            }
            case WorkerCommandKinds.GitResetToCommit:
            {
                var payload = Deserialize<WorkerResetRequest>(payloadJson);
                await _worktrees.ResetToCommitAsync(
                    ToHandle(payload.Handle),
                    payload.CommitSha,
                    cancellationToken);
                return "null";
            }
            case WorkerCommandKinds.GitDeleteBranch:
            {
                var payload = Deserialize<WorkerDeleteBranchRequest>(payloadJson);
                return Serialize(await _worktrees.DeleteBranchAsync(
                    ToProject(payload.Project),
                    payload.Branch,
                    payload.Force,
                    cancellationToken));
            }
            case WorkerCommandKinds.FileWrite:
            {
                var payload = Deserialize<WorkerFileWriteRequest>(payloadJson);
                var path = _paths.Map(payload.Path);
                var bytes = Convert.FromBase64String(payload.Base64);
                if (bytes.Length > 20 * 1024 * 1024)
                {
                    throw new InvalidOperationException("The attachment is larger than the 20 MB worker limit.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!payload.Overwrite && File.Exists(path))
                {
                    throw new InvalidOperationException($"The attachment '{path}' already exists.");
                }

                await File.WriteAllBytesAsync(path, bytes, cancellationToken);
                return Serialize(new WorkerFileWriteResult(path, bytes.Length));
            }
            case WorkerCommandKinds.FilePrepareEvidence:
            {
                var payload = Deserialize<WorkerEvidencePathRequest>(payloadJson);
                var path = _paths.Map(payload.Path);
                Directory.CreateDirectory(path);

                // Self-ignoring: the builder's screenshots must never dirty the worktree.
                var atrium = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(atrium))
                {
                    var ignore = Path.Combine(atrium, ".gitignore");
                    if (!File.Exists(ignore))
                    {
                        await File.WriteAllTextAsync(ignore, "*\n", cancellationToken);
                    }
                }

                return Serialize(new WorkerEvidencePathResult(path));
            }
            case WorkerCommandKinds.FileCaptureEvidence:
            {
                var payload = Deserialize<WorkerEvidencePathRequest>(payloadJson);
                return Serialize(ReadEvidenceSnapshot(_paths.Map(payload.Path)));
            }
            case WorkerCommandKinds.CommandRun:
            {
                var payload = Deserialize<WorkerProcessRequest>(payloadJson);
                var timeout = payload.TimeoutMilliseconds < 0
                    ? Timeout.InfiniteTimeSpan
                    : TimeSpan.FromMilliseconds(payload.TimeoutMilliseconds);
                var result = await _commands.RunAsync(
                    payload.CommandLine,
                    _paths.Map(payload.WorkingDirectory),
                    timeout,
                    payload.Environment,
                    cancellationToken);
                return Serialize(new WorkerProcessResult(
                    result.ExitCode,
                    result.Stdout,
                    result.Stderr,
                    result.Duration,
                    result.TimedOut,
                    result.Truncated));
            }
            default:
                throw new InvalidOperationException($"Unknown git command '{kind}'.");
        }
    }

    private Project ToProject(WorkerProjectRef project) => new()
    {
        Name = project.Name,
        RepoPath = _paths.Map(project.RepoPath),
        DefaultBranch = project.DefaultBranch,
        SetupCommand = project.SetupCommand,
        VerifyCommand = project.VerifyCommand,
        WorktreeRoot = string.IsNullOrWhiteSpace(project.WorktreeRoot)
            ? null
            : _paths.Map(project.WorktreeRoot)
    };

    private static TaskItem ToTask(WorkerTaskRef task) => new()
    {
        Id = task.Id,
        Title = task.Title,
        Description = task.Description,
        AcceptanceCriteria = task.AcceptanceCriteria,
        Attempts = task.Attempts,
        MaxAttempts = task.MaxAttempts
    };

    private WorktreeHandle ToHandle(WorktreeHandle handle) =>
        handle with { Path = _paths.Map(handle.Path) };

    /// <summary>
    /// Reads the builder's evidence folder into one upload payload. A missing folder is an empty
    /// snapshot; unreadable or oversized files are skipped so one bad image cannot hide the rest.
    /// </summary>
    private static WorkerEvidenceSnapshot ReadEvidenceSnapshot(string path)
    {
        if (!Directory.Exists(path))
        {
            return WorkerEvidenceSnapshot.Empty(path);
        }

        string? manifestJson = null;
        var manifestPath = Path.Combine(path, ReviewEvidenceLimits.ManifestFileName);
        if (IsFlatFile(manifestPath) && new FileInfo(manifestPath).Length <= 1024 * 1024)
        {
            try
            {
                manifestJson = File.ReadAllText(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                manifestJson = null;
            }
        }

        var files = new List<WorkerEvidenceFile>();
        long total = 0;
        foreach (var filePath in Directory.EnumerateFiles(path)
                     .OrderBy(candidate => candidate, StringComparer.OrdinalIgnoreCase))
        {
            if (files.Count >= ReviewEvidenceLimits.MaxFiles)
            {
                break;
            }

            if (!ReviewEvidenceLimits.IsAllowedExtension(filePath) || !IsFlatFile(filePath))
            {
                continue;
            }

            var info = new FileInfo(filePath);
            if (info.Length <= 0 ||
                info.Length > ReviewEvidenceLimits.MaxFileBytes ||
                total + info.Length > ReviewEvidenceLimits.MaxTotalBytes)
            {
                continue;
            }

            try
            {
                var bytes = File.ReadAllBytes(filePath);
                total += bytes.Length;
                files.Add(new WorkerEvidenceFile(
                    info.Name,
                    Convert.ToBase64String(bytes),
                    bytes.Length));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A single unreadable image must not fail the whole capture.
            }
        }

        return new WorkerEvidenceSnapshot(path, manifestJson, files);
    }

    private static bool IsFlatFile(string path)
    {
        try
        {
            return File.Exists(path) &&
                   (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static T Deserialize<T>(string payloadJson) =>
        JsonSerializer.Deserialize<T>(payloadJson, JsonOptions)
        ?? throw new InvalidOperationException($"The '{typeof(T).Name}' payload was empty.");

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private sealed record HandlePayload(WorktreeHandle Handle);
    private sealed record RemovePayload(WorktreeHandle Handle, bool Force);
}
