using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Git;

/// <summary>
/// Runs git worktree operations for one task run. Every git invocation uses
/// <see cref="ProcessStartInfo.ArgumentList"/> and a bounded timeout, so paths with spaces and
/// other shell metacharacters are passed as single arguments and a hung credential prompt cannot
/// stall the supervisor.
/// </summary>
/// <remarks>
/// One worktree per task: the branch is <c>atrium/&lt;task-id&gt;</c> and the path is
/// <c>{WorktreeRoot}/&lt;task-id&gt;</c>, defaulting to
/// <c>&lt;RepoPath&gt;/.atrium/worktrees</c>. Existing branches and paths are never reused; the
/// caller gets a typed <see cref="WorktreeException"/> with git's stderr so it can record the
/// reason and leave the checkout for inspection. Removing a worktree keeps its branch.
/// </remarks>
public sealed class GitWorktreeService : IWorktreeService
{
    private const string GitExecutable = "git";
    private const string BranchPrefix = "atrium/";

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private readonly ILogger<GitWorktreeService> _logger;

    public GitWorktreeService(ILogger<GitWorktreeService> logger)
    {
        _logger = logger;
    }

    public async Task<WorktreeHandle> CreateAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var repositoryPath = ResolveRepositoryPath(project);
        await EnsureRepositoryAsync(repositoryPath, cancellationToken);

        var taskKey = task.Id.ToString("N");
        var branch = BranchPrefix + taskKey;
        var worktreeRoot = ResolveWorktreeRoot(project, repositoryPath);
        var worktreePath = Path.GetFullPath(Path.Combine(worktreeRoot, taskKey));
        var baseRef = await ResolveBaseRefAsync(repositoryPath, project.DefaultBranch, cancellationToken);

        // Git happily checks out into an existing empty directory. That would be a silent reuse
        // of a path the supervisor does not control, so refuse it before git gets the chance.
        if (IsExistingEmptyDirectory(worktreePath))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DuplicatePath,
                $"Worktree path '{worktreePath}' already exists and is empty; refusing to reuse it.");
        }

        try
        {
            Directory.CreateDirectory(worktreeRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"Could not create worktree root '{worktreeRoot}'.",
                innerException: ex);
        }

        _logger.LogInformation(
            "Creating worktree {WorktreePath} on {Branch} from {BaseRef}",
            worktreePath,
            branch,
            baseRef.Display);

        var add = await RunGitAsync(
            repositoryPath,
            ["worktree", "add", "-b", branch, worktreePath, baseRef.Ref],
            cancellationToken);

        if (!add.Succeeded)
        {
            // Classify by the state on disk instead of git's localized message. A path that
            // exists is the strongest signal: a previous checkout may still hold files.
            if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            {
                throw Failure(
                    WorktreeFailureReason.DuplicatePath,
                    $"Worktree path '{worktreePath}' already exists; refusing to reuse it",
                    add);
            }

            if (await BranchExistsAsync(repositoryPath, branch, cancellationToken))
            {
                throw Failure(
                    WorktreeFailureReason.DuplicateBranch,
                    $"Branch '{branch}' already exists; refusing to reuse it",
                    add);
            }

            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git worktree add failed for '{worktreePath}'",
                add);
        }

        return new WorktreeHandle(worktreePath, branch, baseRef.Display);
    }

    public async Task<bool> IsDirtyAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = RequireWorktreePath(handle);
        return await IsDirtyCoreAsync(worktreePath, cancellationToken);
    }

    public async Task<string> CommitAllAsync(
        WorktreeHandle handle,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var worktreePath = RequireWorktreePath(handle);

        var add = await RunGitAsync(worktreePath, ["add", "-A"], cancellationToken);
        if (!add.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git add failed in '{worktreePath}'",
                add);
        }

        // Checking the index first keeps "nothing to commit" out of git's localized text.
        var status = await RunGitAsync(worktreePath, ["status", "--porcelain"], cancellationToken);
        if (!status.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git status failed in '{worktreePath}'",
                status);
        }

        if (string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            throw new WorktreeException(
                WorktreeFailureReason.NothingToCommit,
                $"Worktree '{worktreePath}' has no changes to commit.");
        }

        var commit = await RunGitAsync(worktreePath, ["commit", "-m", message], cancellationToken);
        if (!commit.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git commit failed in '{worktreePath}'",
                commit);
        }

        var head = await RunGitAsync(worktreePath, ["rev-parse", "HEAD"], cancellationToken);
        if (!head.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD failed in '{worktreePath}'",
                head);
        }

        var sha = head.StandardOutput.Trim();
        if (sha.Length == 0)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD returned no commit id in '{worktreePath}'.");
        }

        _logger.LogInformation("Committed {CommitSha} in {WorktreePath}", sha, worktreePath);
        return sha;
    }

    public async Task RemoveAsync(
        WorktreeHandle handle,
        bool force,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = RequireWorktreePath(handle);
        var repositoryRoot = await ResolveRepositoryRootAsync(worktreePath, cancellationToken);

        var arguments = new List<string> { "worktree", "remove" };
        if (force)
        {
            arguments.Add("--force");
        }

        arguments.Add(worktreePath);

        // Run from the main worktree, never from the directory being deleted: on Windows a process
        // whose working directory is the removed tree can keep it locked.
        var remove = await RunGitAsync(repositoryRoot, arguments, cancellationToken);
        if (remove.Succeeded)
        {
            _logger.LogInformation(
                "Removed worktree {WorktreePath}; branch {Branch} kept",
                worktreePath,
                handle.Branch);
            return;
        }

        if (!force && await IsDirtyForRemovalAsync(worktreePath, cancellationToken))
        {
            throw Failure(
                WorktreeFailureReason.DirtyWorktree,
                $"Worktree '{worktreePath}' has uncommitted changes; use force to remove it",
                remove);
        }

        throw Failure(
            WorktreeFailureReason.CommandFailed,
            $"git worktree remove failed for '{worktreePath}'",
            remove);
    }

    public async Task<string> DiffStatAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = RequireWorktreePath(handle);

        var diff = await RunGitAsync(worktreePath, ["diff", "--stat"], cancellationToken);
        if (!diff.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git diff --stat failed in '{worktreePath}'",
                diff);
        }

        return diff.StandardOutput.Trim();
    }

    private static string ResolveRepositoryPath(Project project)
    {
        if (string.IsNullOrWhiteSpace(project.RepoPath))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.RepoPath is required.");
        }

        try
        {
            return Path.GetFullPath(project.RepoPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Project.RepoPath '{project.RepoPath}' is not a valid path.",
                innerException: ex);
        }
    }

    private async Task EnsureRepositoryAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repositoryPath))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Repository path '{repositoryPath}' does not exist or is not a directory.");
        }

        var revParse = await RunGitAsync(repositoryPath, ["rev-parse", "--git-dir"], cancellationToken);
        if (!revParse.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"'{repositoryPath}' is not a git repository",
                revParse);
        }
    }

    private static string ResolveWorktreeRoot(Project project, string repositoryPath)
    {
        var root = string.IsNullOrWhiteSpace(project.WorktreeRoot)
            ? Path.Combine(repositoryPath, ".atrium", "worktrees")
            : project.WorktreeRoot.Trim();

        if (!Path.IsPathRooted(root))
        {
            root = Path.Combine(repositoryPath, root);
        }

        return Path.GetFullPath(root);
    }

    private async Task<BaseRefSelection> ResolveBaseRefAsync(
        string repositoryPath,
        string? defaultBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.DefaultBranch is required.");
        }

        var branchName = defaultBranch.Trim();

        var remoteRef = $"refs/remotes/origin/{branchName}";
        if (await RefExistsAsync(repositoryPath, remoteRef, cancellationToken))
        {
            return new BaseRefSelection("origin/" + branchName, remoteRef);
        }

        var localRef = $"refs/heads/{branchName}";
        if (await RefExistsAsync(repositoryPath, localRef, cancellationToken))
        {
            return new BaseRefSelection(branchName, localRef);
        }

        // Last chance for a tag, sha or a caller-provided ref; git's stderr explains a miss.
        var verify = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--verify", $"{branchName}^{{commit}}"],
            cancellationToken);

        if (verify.Succeeded)
        {
            return new BaseRefSelection(branchName, branchName);
        }

        throw Failure(
            WorktreeFailureReason.BaseRefNotFound,
            $"Base ref '{branchName}' was not found in '{repositoryPath}'",
            verify);
    }

    private async Task<bool> RefExistsAsync(
        string repositoryPath,
        string reference,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--verify", "--quiet", $"{reference}^{{commit}}"],
            cancellationToken);

        return result.Succeeded;
    }

    private async Task<bool> BranchExistsAsync(
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"],
            cancellationToken);

        return result.Succeeded;
    }

    private async Task<string> ResolveRepositoryRootAsync(
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var list = await RunGitAsync(
            worktreePath,
            ["worktree", "list", "--porcelain"],
            cancellationToken);

        if (!list.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"Could not list worktrees for '{worktreePath}'",
                list);
        }

        foreach (var line in list.StandardOutput.Split('\n'))
        {
            var value = line.TrimEnd('\r');
            if (!value.StartsWith("worktree ", StringComparison.Ordinal))
            {
                continue;
            }

            var root = value["worktree ".Length..];
            if (!string.IsNullOrWhiteSpace(root))
            {
                return Path.GetFullPath(root);
            }
        }

        throw new WorktreeException(
            WorktreeFailureReason.InvalidRepository,
            $"Git reported no worktree root for '{worktreePath}'.");
    }

    private async Task<bool> IsDirtyCoreAsync(
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var status = await RunGitAsync(
            worktreePath,
            ["status", "--porcelain"],
            cancellationToken);

        if (!status.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git status failed in '{worktreePath}'",
                status);
        }

        return !string.IsNullOrWhiteSpace(status.StandardOutput);
    }

    private async Task<bool> IsDirtyForRemovalAsync(
        string worktreePath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await IsDirtyCoreAsync(worktreePath, cancellationToken);
        }
        catch (WorktreeException)
        {
            // The removal error is the better report; a status failure must not mask it.
            return false;
        }
    }

    private static string RequireWorktreePath(WorktreeHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        if (string.IsNullOrWhiteSpace(handle.Path))
        {
            throw new WorktreeException(
                WorktreeFailureReason.WorktreeNotFound,
                "The worktree handle has no path.");
        }

        string path;
        try
        {
            path = Path.GetFullPath(handle.Path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.WorktreeNotFound,
                $"Worktree path '{handle.Path}' is not a valid path.",
                innerException: ex);
        }

        if (!Directory.Exists(path))
        {
            throw new WorktreeException(
                WorktreeFailureReason.WorktreeNotFound,
                $"Worktree path '{path}' does not exist.");
        }

        return path;
    }

    private async Task<GitResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = GitExecutable,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new WorktreeException(
                    WorktreeFailureReason.CommandFailed,
                    $"Could not start '{GitExecutable}' in '{workingDirectory}'.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"Could not start '{GitExecutable}' in '{workingDirectory}'.",
                innerException: ex);
        }

        process.StandardInput.Close();

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            throw new WorktreeException(
                WorktreeFailureReason.Timeout,
                $"git {string.Join(' ', arguments)} timed out after " +
                $"{CommandTimeout.TotalSeconds:0} seconds in '{workingDirectory}'.");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;

        _logger.LogDebug(
            "git {Arguments} in {WorkingDirectory} exited {ExitCode}",
            string.Join(' ', arguments),
            workingDirectory,
            process.ExitCode);

        return new GitResult(process.ExitCode, output, error);
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process ended between the timeout and the kill.
        }
    }

    private static WorktreeException Failure(
        WorktreeFailureReason reason,
        string summary,
        GitResult result)
    {
        var stderr = result.StandardError.Trim();
        var message = stderr.Length == 0 ? summary : $"{summary}: {stderr}";

        return new WorktreeException(
            reason,
            message,
            result.StandardError,
            result.StandardOutput,
            result.ExitCode);
    }

    private static bool IsExistingEmptyDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        return !Directory.EnumerateFileSystemEntries(path).Any();
    }

    private readonly record struct BaseRefSelection(string Display, string Ref);

    private readonly record struct GitResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public bool Succeeded => ExitCode == 0;
    }
}
