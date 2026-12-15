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
    private readonly ICommandRunner _commands;
    private readonly WorkerPathMapper _paths;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly Func<string, int> _sweepStaleTestHosts;

    public WorkerGitExecutor(
        WorkerConfig config,
        ICommandRunner? commands = null,
        Func<string, int>? sweepStaleTestHosts = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        _commands = commands ?? new ProcessCommandRunner();
        _paths = new WorkerPathMapper(config.PathMappings);
        _allowedRoots = WorkerPathMapper.AllowedLocalRoots(config);
        _sweepStaleTestHosts = sweepStaleTestHosts ?? StaleTestHostSweeper.Sweep;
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
                    cancellationToken,
                    expectedCommitSha: request.ExpectedCommitSha);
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
            case WorkerCommandKinds.GitHeadContainsPath:
            {
                var payload = Deserialize<HeadContainsPathPayload>(payloadJson);
                return Serialize(await _worktrees.HeadContainsPathAsync(
                    ToHandle(payload.Handle),
                    payload.Path,
                    cancellationToken));
            }
            case WorkerCommandKinds.GitResolveBranchHead:
            {
                var payload = Deserialize<WorkerBranchHeadRequest>(payloadJson);
                return Serialize(new WorkerBranchHeadResult(
                    await _worktrees.ResolveBranchHeadAsync(
                        ToProject(payload.Project),
                        payload.Branch,
                        cancellationToken)));
            }
            case WorkerCommandKinds.GitIsAncestor:
            {
                var payload = Deserialize<WorkerAncestryRequest>(payloadJson);
                return Serialize(await _worktrees.IsCommitAncestorOfDefaultBranchAsync(
                    ToProject(payload.Project),
                    payload.CommitSha,
                    cancellationToken));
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
                    cancellationToken,
                    integrationCommitSha: payload.IntegrationCommitSha);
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
            case WorkerCommandKinds.GitInspectCheckout:
            {
                var payload = Deserialize<WorkerCheckoutRequest>(payloadJson);
                return Serialize(await _worktrees.InspectCheckoutAsync(
                    ToProject(payload.Project),
                    cancellationToken));
            }
            case WorkerCommandKinds.GitSyncCheckout:
            {
                var payload = Deserialize<WorkerCheckoutRequest>(payloadJson);
                return Serialize(await _worktrees.SyncCheckoutAsync(
                    ToProject(payload.Project),
                    payload.ReplaceStaleAutoSyncBranches,
                    cancellationToken));
            }
            case WorkerCommandKinds.ForgePublishAutoSync:
                return Serialize(await PublishAutoSyncAsync(
                    Deserialize<WorkerAutoSyncPublishRequest>(payloadJson),
                    cancellationToken));
            case WorkerCommandKinds.ForgeSupersedeAutoSync:
                return Serialize(await SupersedeAutoSyncAsync(
                    Deserialize<WorkerAutoSyncSupersedeRequest>(payloadJson),
                    cancellationToken));
            case WorkerCommandKinds.FileWrite:
            {
                var payload = Deserialize<WorkerFileWriteRequest>(payloadJson);
                var path = _paths.MapInsideRoots(payload.Path, _allowedRoots);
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
                var path = _paths.MapInsideRoots(payload.Path, _allowedRoots);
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
                return Serialize(ReadEvidenceSnapshot(_paths.MapInsideRoots(payload.Path, _allowedRoots)));
            }
            case WorkerCommandKinds.CommandRun:
            {
                var payload = Deserialize<WorkerProcessRequest>(payloadJson);
                var timeout = payload.TimeoutMilliseconds < 0
                    ? Timeout.InfiniteTimeSpan
                    : TimeSpan.FromMilliseconds(payload.TimeoutMilliseconds);
                var workingDirectory = _paths.MapInsideRoots(payload.WorkingDirectory, _allowedRoots);
                if (payload.SweepStaleTestHosts)
                {
                    // An agent test run that outlived its session keeps the worktree's bin DLLs
                    // locked; the verify build would then fail with MSB3026/MSB3027.
                    _sweepStaleTestHosts(workingDirectory);
                }

                var result = await _commands.RunAsync(
                    payload.CommandLine,
                    workingDirectory,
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
        RepoPath = _paths.MapInsideRoots(project.RepoPath, _allowedRoots),
        DefaultBranch = project.DefaultBranch,
        SetupCommand = project.SetupCommand,
        VerifyCommand = project.VerifyCommand,
        WorktreeRoot = string.IsNullOrWhiteSpace(project.WorktreeRoot)
            ? null
            : _paths.MapInsideRoots(project.WorktreeRoot, _allowedRoots)
    };

    private static TaskItem ToTask(WorkerTaskRef task) => new()
    {
        Id = task.Id,
        Title = task.Title,
        Description = task.Description,
        AcceptanceCriteria = task.AcceptanceCriteria,
        Attempts = task.Attempts,
        MaxAttempts = task.MaxAttempts,
        BaseBranch = task.BaseBranch,
        BaseCommit = task.BaseCommit
    };

    private WorktreeHandle ToHandle(WorktreeHandle handle) =>
        handle with { Path = _paths.MapInsideRoots(handle.Path, _allowedRoots) };

    /// <summary>
    /// Pushes the auto-sync branch with the worker's normal git credentials and opens or reuses its
    /// pull request with the worker's authenticated <c>gh</c>. The body travels in a temporary file
    /// so multi-line text never becomes shell syntax.
    /// </summary>
    private async Task<WorkerAutoSyncPublishResult> PublishAutoSyncAsync(
        WorkerAutoSyncPublishRequest request,
        CancellationToken cancellationToken)
    {
        var project = ToProject(request.Project);
        var repositoryPath = _paths.MapInsideRoots(request.Project.RepoPath, _allowedRoots);

        await _worktrees.PushBranchAsync(
            project,
            request.Branch,
            request.CommitSha,
            cancellationToken);

        var existing = await FindOpenPullRequestsAsync(
            repositoryPath,
            request.Branch,
            cancellationToken);

        if (existing.Count > 0)
        {
            // A tick is idempotent: the same branch/head reuses its open pull request instead of
            // opening a duplicate. Pushing again is a no-op when the remote is already there.
            return new WorkerAutoSyncPublishResult(
                request.Branch,
                existing[0].Url,
                existing[0].Number,
                CreatedPullRequest: false,
                Pushed: true);
        }

        var bodyPath = Path.Combine(
            Path.GetTempPath(),
            $"agentatrium-autosync-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(bodyPath, request.Body, cancellationToken);

        try
        {
            var create = await RunGhAsync(
                repositoryPath,
                [
                    "pr", "create",
                    "--base", request.BaseBranch,
                    "--head", request.Branch,
                    "--title", request.Title,
                    "--body-file", bodyPath
                ],
                cancellationToken);

            if (create.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"gh pr create failed for '{request.Branch}': {TrimDiagnostic(create.Stderr)}");
            }

            var url = create.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase));

            // The URL is the durable PR id; a missing URL is a failed publish, not a success with
            // an empty link that would look open on the board.
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new InvalidOperationException(
                    $"gh pr create reported success but returned no pull-request URL: {TrimDiagnostic(create.Stdout)}");
            }

            return new WorkerAutoSyncPublishResult(
                request.Branch,
                url,
                NumberFromUrl(url),
                CreatedPullRequest: true,
                Pushed: true);
        }
        finally
        {
            try
            {
                File.Delete(bodyPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A temporary file left behind is harmless; the publish result is the evidence.
            }
        }
    }

    /// <summary>
    /// Supersedes stale auto-sync branches. For each one: create and push an
    /// <c>atrium-backup/*</c> ref, close its open pull requests, then delete the remote branch.
    /// The backup push happens before any close or delete, so no branch is lost.
    /// </summary>
    private async Task<WorkerAutoSyncSupersedeResult> SupersedeAutoSyncAsync(
        WorkerAutoSyncSupersedeRequest request,
        CancellationToken cancellationToken)
    {
        var project = ToProject(request.Project);
        var repositoryPath = _paths.MapInsideRoots(request.Project.RepoPath, _allowedRoots);
        var backups = new List<string>();
        var closed = new List<string>();
        var deleted = new List<string>();

        foreach (var raw in request.RemoteBranches)
        {
            var branch = NormalizeRemoteBranch(raw);
            if (string.IsNullOrWhiteSpace(branch))
            {
                continue;
            }

            var sha = await _worktrees.ResolveRemoteBranchShaAsync(
                project,
                branch,
                cancellationToken);
            if (sha is null)
            {
                // The branch is already gone; its pull request cannot be opened from it.
                continue;
            }

            var backup = await _worktrees.CreateBackupBranchAsync(
                project,
                sha,
                branch,
                cancellationToken);
            await _worktrees.PushBranchAsync(project, backup, sha, cancellationToken);
            backups.Add(backup);

            // Close the pull request before deleting its head branch. If gh fails, the branch and
            // the backup are both still present, so a human can retry without losing the ref.
            foreach (var pullRequest in await FindOpenPullRequestsAsync(
                         repositoryPath,
                         branch,
                         cancellationToken))
            {
                var close = await RunGhAsync(
                    repositoryPath,
                    [
                        "pr", "close",
                        pullRequest.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "--comment", request.Reason
                    ],
                    cancellationToken);
                if (close.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"gh pr close failed for '{branch}' (#{pullRequest.Number}): {TrimDiagnostic(close.Stderr)}");
                }

                if (pullRequest.Url is { Length: > 0 } url)
                {
                    closed.Add(url);
                }
            }

            await _worktrees.DeleteRemoteBranchAsync(project, branch, backup, cancellationToken);
            deleted.Add(branch);
        }

        return new WorkerAutoSyncSupersedeResult(backups, closed, deleted);
    }

    private async Task<IReadOnlyList<OpenPullRequest>> FindOpenPullRequestsAsync(
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken)
    {
        var list = await RunGhAsync(
            repositoryPath,
            ["pr", "list", "--head", branch, "--state", "open", "--json", "number,url"],
            cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"gh pr list failed for '{branch}': {TrimDiagnostic(list.Stderr)}");
        }

        try
        {
            using var document = JsonDocument.Parse(list.Stdout);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<OpenPullRequest>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("number", out var number) &&
                    number.TryGetInt32(out var value))
                {
                    var url = item.TryGetProperty("url", out var urlElement) &&
                              urlElement.ValueKind == JsonValueKind.String
                        ? urlElement.GetString()
                        : null;
                    result.Add(new OpenPullRequest(value, url));
                }
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"gh pr list returned malformed JSON: {ex.Message}",
                ex);
        }
    }

    private async Task<CommandResult> RunGhAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var commandLine = "gh " + string.Join(' ', arguments.Select(Quote));
        var result = await _commands.RunAsync(
            commandLine,
            workingDirectory,
            TimeSpan.FromMinutes(5),
            null,
            cancellationToken);

        if (result.TimedOut)
        {
            throw new InvalidOperationException($"gh timed out: {commandLine}");
        }

        return result;
    }

    private static string NormalizeRemoteBranch(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("origin/", StringComparison.Ordinal)
            ? trimmed["origin/".Length..]
            : trimmed;
    }

    private static int? NumberFromUrl(string url)
    {
        var leaf = url.TrimEnd('/').Split('/').LastOrDefault();
        return int.TryParse(leaf, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static string Quote(string value) =>
        OperatingSystem.IsWindows()
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string TrimDiagnostic(string value) =>
        value.Trim() is { Length: > 2000 } trimmed ? trimmed[..2000] + "…" : value.Trim();

    private readonly record struct OpenPullRequest(int Number, string? Url);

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

    private sealed record HeadContainsPathPayload(WorktreeHandle Handle, string Path);
    private sealed record RemovePayload(WorktreeHandle Handle, bool Force);
}
