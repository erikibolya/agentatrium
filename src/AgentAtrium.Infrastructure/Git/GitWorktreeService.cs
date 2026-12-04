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
/// <c>&lt;RepoPath&gt;/.atrium/worktrees</c>. <see cref="CreateAsync"/> is the first-attempt
/// operation and refuses an existing branch or path; <see cref="EnsureAsync"/> adopts its own
/// deterministic worktree, recreates it from a kept branch, or creates it when neither exists.
/// The caller gets a typed <see cref="WorktreeException"/> with git's stderr so it can record the
/// reason and leave the checkout for inspection. Removing a worktree keeps its branch.
/// </remarks>
public sealed class GitWorktreeService : IWorktreeService
{
    private const string GitExecutable = "git";
    private const string BranchPrefix = "atrium/";
    private const string DefaultAtriumDirectoryName = ".atrium";
    private const string DefaultWorktreeRootName = "worktrees";

    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(2);

    private readonly ILogger<GitWorktreeService> _logger;
    private readonly TimeSpan _commandTimeout;

    public GitWorktreeService(ILogger<GitWorktreeService> logger)
        : this(logger, DefaultCommandTimeout)
    {
    }

    /// <summary>Test seam for a bounded merge that leaves a partially applied checkout.</summary>
    internal GitWorktreeService(ILogger<GitWorktreeService> logger, TimeSpan commandTimeout)
    {
        if (commandTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(commandTimeout), "The command timeout must be positive.");
        }

        _logger = logger;
        _commandTimeout = commandTimeout;
    }

    public async Task<WorktreeHandle> ResolveHandleAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var context = await ResolveContextAsync(project, task, cancellationToken);

        // The default root is self-ignoring; writing the ignore file is idempotent and keeps the
        // main checkout clean even before git runs.
        if (context.WorktreeRoot.IsDefault)
        {
            EnsureDefaultRootIsIgnored(context.RepositoryPath);
        }

        return new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display);
    }

    public async Task<WorktreeHandle> CreateAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var context = await ResolveContextAsync(project, task, cancellationToken);

        // Git happily checks out into an existing empty directory. That would be a silent reuse
        // of a path the supervisor does not control, so refuse it before git gets the chance.
        if (IsExistingEmptyDirectory(context.Path))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DuplicatePath,
                $"Worktree path '{context.Path}' already exists and is empty; refusing to reuse it.");
        }

        if (context.WorktreeRoot.IsDefault)
        {
            EnsureDefaultRootIsIgnored(context.RepositoryPath);
        }

        EnsureWorktreeRoot(context.WorktreeRoot);

        _logger.LogInformation(
            "Creating worktree {WorktreePath} on {Branch} from {BaseRef}",
            context.Path,
            context.Branch,
            context.BaseRef.Display);

        var add = await RunGitAsync(
            context.RepositoryPath,
            ["worktree", "add", "-b", context.Branch, context.Path, context.BaseRef.Ref],
            cancellationToken);

        if (!add.Succeeded)
        {
            // Classify by the state on disk instead of git's localized message. A path that
            // exists is the strongest signal: a previous checkout may still hold files.
            if (Directory.Exists(context.Path) || File.Exists(context.Path))
            {
                throw Failure(
                    WorktreeFailureReason.DuplicatePath,
                    $"Worktree path '{context.Path}' already exists; refusing to reuse it",
                    add);
            }

            if (await BranchExistsAsync(context.RepositoryPath, context.Branch, cancellationToken))
            {
                throw Failure(
                    WorktreeFailureReason.DuplicateBranch,
                    $"Branch '{context.Branch}' already exists; refusing to reuse it",
                    add);
            }

            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git worktree add failed for '{context.Path}'",
                add);
        }

        return new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display);
    }

    public async Task<WorktreeHandle> EnsureAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        var result = await EnsureWithResultAsync(project, task, cancellationToken, workerId);
        return result.Handle;
    }

    public async Task<WorktreeEnsureResult> EnsureWithResultAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var context = await ResolveContextAsync(project, task, cancellationToken);

        if (context.WorktreeRoot.IsDefault)
        {
            EnsureDefaultRootIsIgnored(context.RepositoryPath);
        }

        // A worktree can be registered under an old WorktreeRoot. The project repository is the
        // source of truth for its own worktrees, so adopt the registered path instead of creating
        // a second checkout. Stale registrations are pruned by the lookup.
        var registered = await FindWorktreeForBranchAsync(
            context.RepositoryPath,
            context.Branch,
            cancellationToken);

        if (registered is not null)
        {
            var registeredPath = GetFullPath(
                registered,
                WorktreeFailureReason.InvalidWorktreeRoot,
                "registered worktree path");

            _logger.LogInformation(
                "Adopting registered worktree {WorktreePath} on {Branch}",
                registeredPath,
                context.Branch);
            return new WorktreeEnsureResult(
                new WorktreeHandle(registeredPath, context.Branch, context.BaseRef.Display),
                WorktreeEnsureKind.Adopted);
        }

        if (File.Exists(context.Path))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DuplicatePath,
                $"Worktree path '{context.Path}' is a file, not a worktree.");
        }

        if (Directory.Exists(context.Path))
        {
            // A plain directory inside the main checkout still lets `git rev-parse` succeed by
            // walking up. Compare --show-toplevel with the path so only a real linked worktree
            // root is adopted.
            var topLevel = await RunGitAsync(
                context.Path,
                ["rev-parse", "--show-toplevel"],
                cancellationToken);

            var isWorktreeRoot = topLevel.Succeeded &&
                                 WorktreePathComparer.AreEquivalent(
                                     topLevel.StandardOutput.Trim(),
                                     context.Path);

            if (isWorktreeRoot)
            {
                await EnsureBelongsToRepositoryAsync(context, context.Path, cancellationToken);

                var branch = await RunGitAsync(
                    context.Path,
                    ["rev-parse", "--abbrev-ref", "HEAD"],
                    cancellationToken);

                if (!branch.Succeeded)
                {
                    throw Failure(
                        WorktreeFailureReason.InvalidRepository,
                        $"Could not read the branch of worktree '{context.Path}'",
                        branch);
                }

                var current = branch.StandardOutput.Trim();
                if (string.Equals(current, context.Branch, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "Adopting existing worktree {WorktreePath} on {Branch}",
                        context.Path,
                        context.Branch);
                    return new WorktreeEnsureResult(
                        new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display),
                        WorktreeEnsureKind.Adopted);
                }

                throw new WorktreeException(
                    WorktreeFailureReason.DuplicatePath,
                    $"Worktree path '{context.Path}' is on branch '{current}', not '{context.Branch}'.");
            }

            if (!IsExistingEmptyDirectory(context.Path))
            {
                throw Failure(
                    WorktreeFailureReason.InvalidRepository,
                    $"Worktree path '{context.Path}' exists but is not a usable git worktree",
                    topLevel);
            }

            // An empty directory is safe to reuse only for the deterministic task path.
            TryDeleteEmptyDirectory(context.Path);

            if (await BranchExistsAsync(context.RepositoryPath, context.Branch, cancellationToken))
            {
                return new WorktreeEnsureResult(
                    await AddExistingBranchAsync(context, cancellationToken),
                    WorktreeEnsureKind.Recreated);
            }

            return new WorktreeEnsureResult(
                await CreateAsync(project, task, cancellationToken),
                WorktreeEnsureKind.Created);
        }

        if (await BranchExistsAsync(context.RepositoryPath, context.Branch, cancellationToken))
        {
            return new WorktreeEnsureResult(
                await AddExistingBranchAsync(context, cancellationToken),
                WorktreeEnsureKind.Recreated);
        }

        return new WorktreeEnsureResult(
            await CreateAsync(project, task, cancellationToken),
            WorktreeEnsureKind.Created);
    }

    private async Task<string?> FindWorktreeForBranchAsync(
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken)
    {
        var list = await RunGitAsync(
            repositoryPath,
            ["worktree", "list", "--porcelain"],
            cancellationToken);

        if (!list.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git worktree list failed in '{repositoryPath}'",
                list);
        }

        var branchRef = "refs/heads/" + branch;
        string? match = null;
        var stale = false;

        foreach (var block in list.StandardOutput.Split(
                     "\n\n",
                     StringSplitOptions.RemoveEmptyEntries))
        {
            string? path = null;
            string? foundBranch = null;
            var locked = false;

            foreach (var rawLine in block.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    path = line["worktree ".Length..];
                }
                else if (line.StartsWith("branch ", StringComparison.Ordinal))
                {
                    foundBranch = line["branch ".Length..];
                }
                else if (string.Equals(line, "locked", StringComparison.Ordinal) ||
                         line.StartsWith("locked ", StringComparison.Ordinal))
                {
                    locked = true;
                }
            }

            if (path is null ||
                !string.Equals(foundBranch, branchRef, StringComparison.Ordinal))
            {
                continue;
            }

            var candidatePath = GetFullPath(
                path,
                WorktreeFailureReason.InvalidRepository,
                "registered worktree path");

            // The main checkout is never a run worktree, even if a human left it on the task
            // branch. A real run worktree is linked, so its --git-dir differs from its common dir.
            if (WorktreePathComparer.AreEquivalent(candidatePath, repositoryPath))
            {
                continue;
            }

            if (Directory.Exists(candidatePath))
            {
                if (!await IsLinkedWorktreeAsync(candidatePath, cancellationToken))
                {
                    continue;
                }

                match = candidatePath;
                break;
            }

            if (locked)
            {
                throw new WorktreeException(
                    WorktreeFailureReason.LockedWorktree,
                    $"Worktree registration '{candidatePath}' is locked but its directory is missing. Run 'git worktree unlock \"{candidatePath}\"' (or remove the registration) before retrying.");
            }

            stale = true;
        }

        if (stale)
        {
            // Remove worktree metadata whose directory vanished. The branch itself is kept.
            var prune = await RunGitAsync(
                repositoryPath,
                ["worktree", "prune"],
                cancellationToken);

            if (!prune.Succeeded)
            {
                throw Failure(
                    WorktreeFailureReason.CommandFailed,
                    $"git worktree prune failed in '{repositoryPath}'",
                    prune);
            }
        }

        return match;
    }

    private async Task<bool> IsLinkedWorktreeAsync(
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var gitDirectory = await ResolveGitDirectoryAsync(
            worktreePath,
            "--git-dir",
            cancellationToken);
        var commonDirectory = await ResolveGitDirectoryAsync(
            worktreePath,
            "--git-common-dir",
            cancellationToken);

        return gitDirectory is not null &&
               commonDirectory is not null &&
               !WorktreePathComparer.AreEquivalent(gitDirectory, commonDirectory);
    }

    private async Task<string?> ResolveGitDirectoryAsync(
        string worktreePath,
        string option,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(worktreePath, ["rev-parse", option], cancellationToken);
        if (!result.Succeeded)
        {
            return null;
        }

        var reported = result.StandardOutput.Trim();
        return Path.IsPathRooted(reported)
            ? Path.GetFullPath(reported)
            : Path.GetFullPath(Path.Combine(worktreePath, reported));
    }

    private async Task EnsureBelongsToRepositoryAsync(
        WorktreeContext context,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var common = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--git-common-dir"],
            cancellationToken);

        if (!common.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"Could not resolve the repository of worktree '{worktreePath}'",
                common);
        }

        var reported = common.StandardOutput.Trim();
        var commonDirectory = Path.IsPathRooted(reported)
            ? GetFullPath(
                reported,
                WorktreeFailureReason.InvalidRepository,
                "git common directory")
            : GetFullPath(
                Path.Combine(worktreePath, reported),
                WorktreeFailureReason.InvalidRepository,
                "git common directory");

        if (!WorktreePathComparer.AreEquivalent(commonDirectory, context.GitCommonDirectory))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Worktree '{worktreePath}' belongs to repository '{commonDirectory}', not '{context.GitCommonDirectory}'.");
        }
    }

    private async Task<WorktreeHandle> AddExistingBranchAsync(
        WorktreeContext context,
        CancellationToken cancellationToken)
    {
        EnsureWorktreeRoot(context.WorktreeRoot);

        _logger.LogInformation(
            "Recreating worktree {WorktreePath} from kept branch {Branch}",
            context.Path,
            context.Branch);

        var add = await RunGitAsync(
            context.RepositoryPath,
            ["worktree", "add", context.Path, context.Branch],
            cancellationToken);

        if (!add.Succeeded)
        {
            if (Directory.Exists(context.Path) || File.Exists(context.Path))
            {
                throw Failure(
                    WorktreeFailureReason.DuplicatePath,
                    $"Worktree path '{context.Path}' appeared while recreating it",
                    add);
            }

            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git worktree add from kept branch '{context.Branch}' failed",
                add);
        }

        return new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display);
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

        // Check dirtiness before removal so a lock or permission failure is never misreported as
        // dirty; whatever git reports for the removal itself is kept verbatim below.
        if (!force && await IsDirtyCoreAsync(worktreePath, cancellationToken))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DirtyWorktree,
                $"Worktree '{worktreePath}' has uncommitted changes; use force to remove it.");
        }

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

        // Stage first so untracked files count as part of the run diff. The caller records this
        // before CommitAllAsync; after a commit the index matches HEAD and the stat is empty.
        var add = await RunGitAsync(worktreePath, ["add", "-A"], cancellationToken);
        if (!add.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git add failed in '{worktreePath}'",
                add);
        }

        var diff = await RunGitAsync(worktreePath, ["diff", "--cached", "--stat"], cancellationToken);
        if (!diff.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git diff --cached --stat failed in '{worktreePath}'",
                diff);
        }

        return diff.StandardOutput.Trim();
    }

    public async Task<string> DiffStatAgainstBaseAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = RequireWorktreePath(handle);

        if (string.IsNullOrWhiteSpace(handle.BaseRef))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "The worktree handle has no base ref.");
        }

        // Three dots compare HEAD with the merge base, so a base branch that moved after the
        // worktree was created does not turn the base branch's own commits into run evidence.
        var diff = await RunGitAsync(
            worktreePath,
            ["diff", "--stat", $"{handle.BaseRef}...HEAD"],
            cancellationToken);

        if (!diff.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git diff --stat {handle.BaseRef}...HEAD failed in '{worktreePath}'",
                diff);
        }

        return diff.StandardOutput.Trim();
    }

    public async Task<string> ResolveHeadAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = RequireWorktreePath(handle);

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

        return sha;
    }

    public async Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
        Project project,
        string sourceBranch,
        string expectedCommitSha,
        string? message = null,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCommitSha);
        cancellationToken.ThrowIfCancellationRequested();

        var repositoryPath = ResolveRepositoryPath(project);
        await EnsureRepositoryAsync(repositoryPath, cancellationToken);

        var defaultBranch = project.DefaultBranch?.Trim();
        if (string.IsNullOrEmpty(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.DefaultBranch is required to merge a reviewed run.");
        }

        // AgentAtrium never auto-merges to a release branch. A human still owns main/master.
        if (IsProtectedBranch(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.ProtectedBranch,
                $"Project default branch '{defaultBranch}' is protected; AgentAtrium never auto-merges to main or master.");
        }

        if (string.Equals(defaultBranch, sourceBranch, StringComparison.Ordinal))
        {
            throw new WorktreeException(
                WorktreeFailureReason.MergeFailed,
                $"The source branch '{sourceBranch}' is already the default branch.");
        }

        var head = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--abbrev-ref", "HEAD"],
            cancellationToken);
        if (!head.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"Could not read the checked-out branch of '{repositoryPath}'",
                head);
        }

        var currentBranch = head.StandardOutput.Trim();
        if (!string.Equals(currentBranch, defaultBranch, StringComparison.Ordinal))
        {
            throw new WorktreeException(
                WorktreeFailureReason.WrongBranch,
                $"The project checkout '{repositoryPath}' is on '{currentBranch}', not the default branch '{defaultBranch}'. Check out the default branch before approving the merge.");
        }

        var status = await RunGitAsync(repositoryPath, ["status", "--porcelain"], cancellationToken);
        if (!status.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git status failed in '{repositoryPath}'",
                status);
        }

        if (!string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DirtyRepository,
                $"The project checkout '{repositoryPath}' has uncommitted changes; the merge was not attempted.");
        }

        var source = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--verify", "--quiet", $"refs/heads/{sourceBranch}"],
            cancellationToken);
        if (!source.Succeeded)
        {
            throw new WorktreeException(
                WorktreeFailureReason.BranchNotFound,
                $"Run branch '{sourceBranch}' does not exist in '{repositoryPath}'.");
        }

        var sourceTip = source.StandardOutput.Trim();
        if (!string.Equals(sourceTip, expectedCommitSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new WorktreeException(
                WorktreeFailureReason.StaleCommit,
                $"Run branch '{sourceBranch}' is at '{sourceTip}', not the approved commit '{expectedCommitSha}'. The review is stale; do not merge.");
        }

        var ancestor = await RunGitAsync(
            repositoryPath,
            ["merge-base", "--is-ancestor", sourceTip, "HEAD"],
            cancellationToken);

        if (ancestor.Succeeded)
        {
            var alreadyHead = await ResolveRepositoryHeadAsync(repositoryPath, cancellationToken);
            _logger.LogInformation(
                "Run branch {Branch} at {Commit} is already merged into {DefaultBranch} at {Head}; nothing moved.",
                sourceBranch,
                sourceTip,
                defaultBranch,
                alreadyHead);

            return new WorktreeMergeResult(WorktreeMergeKind.AlreadyMerged, alreadyHead, defaultBranch);
        }

        if (ancestor.ExitCode != 1)
        {
            // Exit code 1 is the documented "not an ancestor" answer. Anything else is a real git
            // failure and must not be read as a clean merge.
            throw Failure(
                WorktreeFailureReason.MergeFailed,
                $"git merge-base --is-ancestor failed for '{sourceBranch}'",
                ancestor);
        }

        var mergeMessage = string.IsNullOrWhiteSpace(message)
            ? $"chore: merge reviewed run {sourceBranch}"
            : message.Trim();

        _logger.LogInformation(
            "Merging reviewed run branch {Branch} at {Commit} into {DefaultBranch}",
            sourceBranch,
            sourceTip,
            defaultBranch);

        GitResult merge;
        try
        {
            // Merge the verified commit, not the mutable branch name. A commit pushed to the branch
            // between the tip check and the merge must never become part of the approved merge.
            // The merge is deliberately non-cancellable: abandoning it mid-flight can leave the
            // human's checkout with a partially applied index or MERGE_HEAD. The command still has
            // its own bounded timeout; a timeout is cleaned up before the exception escapes.
            merge = await RunGitAsync(
                repositoryPath,
                ["merge", "--no-ff", "--no-edit", "-m", mergeMessage, sourceTip],
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is WorktreeException or OperationCanceledException)
        {
            var cleanup = await CleanupFailedMergeAsync(repositoryPath);
            var reason = ex is WorktreeException worktreeFailure
                ? worktreeFailure.Reason
                : WorktreeFailureReason.MergeFailed;
            var detail = ex is WorktreeException typed
                ? typed.Message
                : "The merge was cancelled.";

            throw new WorktreeException(
                reason,
                $"The merge of '{sourceTip}' into '{defaultBranch}' did not complete; the checkout was restored. {detail}" +
                (cleanup is null ? string.Empty : $" Cleanup also reported: {cleanup}"),
                ex is WorktreeException withGit ? withGit.GitStderr : null,
                ex is WorktreeException withOutput ? withOutput.GitStdout : null,
                ex is WorktreeException withExit ? withExit.ExitCode : null,
                ex);
        }

        if (!merge.Succeeded)
        {
            // Never leave the human's checkout mid-merge. The run branch and its worktree stay
            // untouched so the conflict can be inspected or retried after a rebase.
            var cleanup = await CleanupFailedMergeAsync(repositoryPath);

            var conflict = merge.StandardError.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase) ||
                           merge.StandardError.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase) ||
                           merge.StandardOutput.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase);

            throw new WorktreeException(
                conflict ? WorktreeFailureReason.MergeConflict : WorktreeFailureReason.MergeFailed,
                (conflict
                    ? $"Merging '{sourceBranch}' into '{defaultBranch}' hit a conflict; the merge was aborted and the checkout was left clean."
                    : $"Merging '{sourceBranch}' into '{defaultBranch}' failed; the checkout was restored.") +
                (cleanup is null ? string.Empty : $" Cleanup also reported: {cleanup}"),
                merge.StandardError,
                merge.StandardOutput,
                merge.ExitCode);
        }

        var mergedHead = await ResolveRepositoryHeadAsync(repositoryPath, CancellationToken.None);
        return new WorktreeMergeResult(WorktreeMergeKind.Merged, mergedHead, defaultBranch);
    }

    public async Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
        Project project,
        WorktreeHandle handle,
        string expectedCommitSha,
        WorktreeIntegrationStrategy strategy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCommitSha);
        cancellationToken.ThrowIfCancellationRequested();

        var worktreePath = RequireWorktreePath(handle);
        var defaultBranch = project.DefaultBranch?.Trim();
        if (string.IsNullOrEmpty(defaultBranch))
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                "Project.DefaultBranch is required to integrate the default branch.");
        }

        var branch = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--abbrev-ref", "HEAD"],
            cancellationToken);
        if (!branch.Succeeded)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"Could not read the checked-out branch of '{worktreePath}': {branch.StandardError.Trim()}");
        }

        var currentBranch = branch.StandardOutput.Trim();
        if (!string.Equals(currentBranch, handle.Branch, StringComparison.Ordinal))
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"Worktree '{worktreePath}' is on '{currentBranch}', not the run branch '{handle.Branch}'.");
        }

        var head = await RunGitAsync(worktreePath, ["rev-parse", "HEAD"], cancellationToken);
        if (!head.Succeeded)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"Could not read HEAD in '{worktreePath}': {head.StandardError.Trim()}");
        }

        var headSha = head.StandardOutput.Trim();
        if (!string.Equals(headSha, expectedCommitSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.StaleCommit,
                $"Run branch '{handle.Branch}' is at '{headSha}', not the reviewed commit '{expectedCommitSha}'.");
        }

        var status = await RunGitAsync(
            worktreePath,
            ["status", "--porcelain", "--untracked-files=no"],
            cancellationToken);
        if (!status.Succeeded)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"git status failed in '{worktreePath}': {status.StandardError.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.DirtyWorktree,
                $"Worktree '{worktreePath}' has tracked changes; the default branch was not integrated.");
        }

        var sourceRef = $"refs/heads/{defaultBranch}";
        var source = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--verify", "--quiet", $"{sourceRef}^{{commit}}"],
            cancellationToken);
        if (!source.Succeeded)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"The project default branch '{defaultBranch}' does not exist in the run repository.");
        }

        var ancestor = await RunGitAsync(
            worktreePath,
            ["merge-base", "--is-ancestor", sourceRef, "HEAD"],
            cancellationToken);
        if (ancestor.Succeeded)
        {
            return WorktreeIntegrationResult.AlreadyIntegrated(headSha);
        }

        if (ancestor.ExitCode != 1)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.Failed,
                $"git merge-base --is-ancestor failed for '{defaultBranch}': {ancestor.StandardError.Trim()}");
        }

        var strategyArgument = strategy == WorktreeIntegrationStrategy.Theirs ? "theirs" : "ours";
        var message = $"chore: integrate {defaultBranch} into {handle.Branch} for review recovery";

        // The merge command is deliberately non-cancellable with its own bounded timeout, like the
        // main merge: abandoning it mid-flight would leave the run worktree with MERGE_HEAD. The
        // caller's cancellation is observed before and after this step.
        GitResult merge;
        try
        {
            merge = await RunGitAsync(
                worktreePath,
                ["merge", "--no-ff", "--no-edit", "-X", strategyArgument, "-m", message, sourceRef],
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is WorktreeException or OperationCanceledException)
        {
            var conflictPaths = await ReadUnmergedPathsAsync(worktreePath);
            var abortProblem = await AbortIntegrationMergeAsync(worktreePath);
            var reason = ex is WorktreeException typed
                ? $"{typed.Reason}: {typed.Message}"
                : ex.Message;
            var cleanupText = abortProblem is null ? string.Empty : $" Cleanup also reported: {abortProblem}";
            return conflictPaths.Count > 0
                ? WorktreeIntegrationResult.Failed(
                    WorktreeIntegrationOutcome.UnresolvedConflicts,
                    $"Integrating '{defaultBranch}' into '{handle.Branch}' stopped with conflicts: " +
                    string.Join(", ", conflictPaths) + $". {reason}{cleanupText}",
                    conflictPaths)
                : WorktreeIntegrationResult.Failed(
                    WorktreeIntegrationOutcome.Failed,
                    $"Integrating '{defaultBranch}' into '{handle.Branch}' did not complete: {reason}{cleanupText}");
        }

        if (merge.Succeeded)
        {
            var merged = await RunGitAsync(worktreePath, ["rev-parse", "HEAD"], CancellationToken.None);
            if (!merged.Succeeded || string.IsNullOrWhiteSpace(merged.StandardOutput))
            {
                await AbortIntegrationMergeAsync(worktreePath);
                return WorktreeIntegrationResult.Failed(
                    WorktreeIntegrationOutcome.Failed,
                    $"The integration merge completed but HEAD could not be read: {merged.StandardError.Trim()}");
            }

            var mergedSha = merged.StandardOutput.Trim();
            _logger.LogInformation(
                "Integrated {DefaultBranch} into {Branch} at {Commit} with strategy {Strategy}",
                defaultBranch,
                handle.Branch,
                mergedSha,
                strategy);
            return WorktreeIntegrationResult.Integrated(mergedSha);
        }

        var conflicted = await ReadUnmergedPathsAsync(worktreePath);
        var cleanup = await AbortIntegrationMergeAsync(worktreePath);
        var suffix = cleanup is null ? string.Empty : $" Cleanup also reported: {cleanup}";
        var gitDetail = merge.StandardError.Trim();
        if (string.IsNullOrWhiteSpace(gitDetail))
        {
            gitDetail = merge.StandardOutput.Trim();
        }

        if (conflicted.Count > 0)
        {
            return WorktreeIntegrationResult.Failed(
                WorktreeIntegrationOutcome.UnresolvedConflicts,
                $"Integrating '{defaultBranch}' into '{handle.Branch}' left conflicts the automatic resolver refuses: " +
                string.Join(", ", conflicted) + "." + suffix,
                conflicted);
        }

        return WorktreeIntegrationResult.Failed(
            WorktreeIntegrationOutcome.Failed,
            $"Integrating '{defaultBranch}' into '{handle.Branch}' failed: {gitDetail}{suffix}");
    }

    public async Task ResetToCommitAsync(
        WorktreeHandle handle,
        string commitSha,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);
        var worktreePath = RequireWorktreePath(handle);

        var verify = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--verify", "--quiet", $"{commitSha}^{{commit}}"],
            cancellationToken);
        if (!verify.Succeeded)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"Commit '{commitSha}' does not exist in worktree '{worktreePath}'.",
                verify.StandardError,
                verify.StandardOutput,
                verify.ExitCode);
        }

        var reset = await RunGitAsync(
            worktreePath,
            ["reset", "--hard", commitSha],
            cancellationToken);
        if (!reset.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git reset --hard '{commitSha}' failed in '{worktreePath}'",
                reset);
        }

        _logger.LogInformation(
            "Reset worktree {WorktreePath} on {Branch} to {Commit} after an integration attempt",
            worktreePath,
            handle.Branch,
            commitSha.Trim());
    }

    private async Task<IReadOnlyList<string>> ReadUnmergedPathsAsync(string worktreePath)
    {
        var unmerged = await RunGitAsync(
            worktreePath,
            ["ls-files", "--unmerged"],
            CancellationToken.None);

        if (!unmerged.Succeeded)
        {
            return [];
        }

        var paths = new List<string>();
        foreach (var rawLine in unmerged.StandardOutput.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf('\t');
            var path = separator >= 0 ? line[(separator + 1)..] : line;
            if (!string.IsNullOrWhiteSpace(path) &&
                !paths.Contains(path, StringComparer.Ordinal))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    /// <summary>
    /// Aborts an integration merge and leaves the run worktree on its original commit. Unlike the
    /// main-checkout cleanup this never resets a successful merge; the caller decides to reset.
    /// </summary>
    private async Task<string?> AbortIntegrationMergeAsync(string worktreePath)
    {
        var mergeHead = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"],
            CancellationToken.None);
        if (!mergeHead.Succeeded)
        {
            return null;
        }

        var abort = await RunGitAsync(
            worktreePath,
            ["merge", "--abort"],
            CancellationToken.None);
        if (abort.Succeeded)
        {
            return null;
        }

        return "git merge --abort failed: " + abort.StandardError.Trim();
    }

    /// <summary>
    /// Restores the main checkout after a failed, timed-out or cancelled merge. It aborts an
    /// in-progress merge with a non-cancellable token, then resets and cleans only if the tracked
    /// checkout is still dirty. The caller has already verified that the checkout was clean before
    /// the merge, so a reset/clean cannot discard the human's own work.
    /// </summary>
    /// <returns>A cleanup diagnostic, or <see langword="null"/> when the checkout is clean.</returns>
    private async Task<string?> CleanupFailedMergeAsync(string repositoryPath)
    {
        var problems = new List<string>();

        var mergeHead = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"],
            CancellationToken.None,
                DefaultCommandTimeout);

        if (mergeHead.Succeeded)
        {
            var abort = await RunGitAsync(
                repositoryPath,
                ["merge", "--abort"],
                CancellationToken.None,
                DefaultCommandTimeout);
            if (!abort.Succeeded)
            {
                problems.Add("git merge --abort failed: " + abort.StandardError.Trim());
            }
        }

        var status = await RunGitAsync(
            repositoryPath,
            ["status", "--porcelain"],
            CancellationToken.None,
                DefaultCommandTimeout);
        if (!status.Succeeded)
        {
            problems.Add("git status failed: " + status.StandardError.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            // A killed merge can leave a staged tree without MERGE_HEAD. The checkout was clean
            // before the merge, so resetting and cleaning only removes the failed merge's work.
            var reset = await RunGitAsync(
                repositoryPath,
                ["reset", "--hard", "HEAD"],
                CancellationToken.None,
                DefaultCommandTimeout);
            if (!reset.Succeeded)
            {
                problems.Add("git reset --hard HEAD failed: " + reset.StandardError.Trim());
            }

            var clean = await RunGitAsync(
                repositoryPath,
                ["clean", "-fd"],
                CancellationToken.None,
                DefaultCommandTimeout);
            if (!clean.Succeeded)
            {
                problems.Add("git clean -fd failed: " + clean.StandardError.Trim());
            }
        }

        var after = await RunGitAsync(
            repositoryPath,
            ["status", "--porcelain"],
            CancellationToken.None,
                DefaultCommandTimeout);
        var mergeHeadAfter = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"],
            CancellationToken.None,
                DefaultCommandTimeout);

        if (mergeHeadAfter.Succeeded)
        {
            problems.Add("MERGE_HEAD is still present after cleanup.");
        }

        if (!after.Succeeded)
        {
            problems.Add("the final git status failed: " + after.StandardError.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(after.StandardOutput))
        {
            problems.Add("the checkout is still dirty after cleanup: " + after.StandardOutput.Trim());
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    public async Task<bool> DeleteBranchAsync(
        Project project,
        string branch,
        bool force = false,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        cancellationToken.ThrowIfCancellationRequested();

        var repositoryPath = ResolveRepositoryPath(project);
        await EnsureRepositoryAsync(repositoryPath, cancellationToken);

        if (!await BranchExistsAsync(repositoryPath, branch, cancellationToken))
        {
            // The already-deleted branch is the desired end state, not a failure. A prune retry
            // must be able to persist BranchDeleted=true after a crash between the delete and the
            // decision payload update.
            _logger.LogInformation("Run branch {Branch} is already gone in {RepositoryPath}; prune is complete.", branch, repositoryPath);
            return true;
        }

        // -d refuses a branch that is not merged into the checked-out default branch's upstream.
        // The preview's local dev is ahead of origin/dev after a local merge, so -d incorrectly
        // refuses a branch that is merged into HEAD. The review caller has already merged and
        // verified the exact commit, so it passes force:true (-D); everyone else keeps -d.
        var flag = force ? "-D" : "-d";
        var delete = await RunGitAsync(repositoryPath, ["branch", flag, branch], cancellationToken);
        if (!delete.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git branch {flag} '{branch}' failed",
                delete);
        }

        _logger.LogInformation("Deleted run branch {Branch} in {RepositoryPath}", branch, repositoryPath);
        return true;
    }

    private async Task<string> ResolveRepositoryHeadAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var head = await RunGitAsync(repositoryPath, ["rev-parse", "HEAD"], cancellationToken);
        if (!head.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD failed in '{repositoryPath}'",
                head);
        }

        var sha = head.StandardOutput.Trim();
        if (sha.Length == 0)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD returned no commit id in '{repositoryPath}'.");
        }

        return sha;
    }

    private static bool IsProtectedBranch(string branch) =>
        string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(branch, "master", StringComparison.OrdinalIgnoreCase);

    private async Task<WorktreeContext> ResolveContextAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken)
    {
        var repositoryPath = ResolveRepositoryPath(project);
        var gitDirectory = await EnsureRepositoryAsync(repositoryPath, cancellationToken);
        var gitCommonDirectory = await ResolveGitCommonDirectoryAsync(
            repositoryPath,
            cancellationToken);

        var taskKey = task.Id.ToString("N");
        var branch = BranchPrefix + taskKey;
        var worktreeRoot = ResolveWorktreeRoot(project, repositoryPath, gitDirectory);
        var worktreePath = GetFullPath(
            Path.Combine(worktreeRoot.Path, taskKey),
            WorktreeFailureReason.InvalidWorktreeRoot,
            "worktree path");

        if (worktreePath.Length > 1024)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Worktree path '{worktreePath}' exceeds the 1024-character Run.WorktreePath limit.");
        }

        if (branch.Length > 255)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Branch '{branch}' exceeds the 255-character Run.BranchName limit.");
        }

        var baseRef = await ResolveBaseRefAsync(repositoryPath, project.DefaultBranch, cancellationToken);

        return new WorktreeContext(
            repositoryPath,
            gitDirectory,
            gitCommonDirectory,
            worktreeRoot,
            worktreePath,
            branch,
            baseRef);
    }

    private async Task<string> ResolveGitCommonDirectoryAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var common = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--git-common-dir"],
            cancellationToken);

        if (!common.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"Could not resolve the git common directory of '{repositoryPath}'",
                common);
        }

        var reported = common.StandardOutput.Trim();
        return Path.IsPathRooted(reported)
            ? GetFullPath(
                reported,
                WorktreeFailureReason.InvalidRepository,
                "git common directory")
            : GetFullPath(
                Path.Combine(repositoryPath, reported),
                WorktreeFailureReason.InvalidRepository,
                "git common directory");
    }

    private static void EnsureWorktreeRoot(WorktreeRootSelection worktreeRoot)
    {
        try
        {
            Directory.CreateDirectory(worktreeRoot.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Could not create worktree root '{worktreeRoot.Path}'.",
                innerException: ex);
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Could not remove the empty worktree directory '{path}'.",
                innerException: ex);
        }
    }

    private static string GetFullPath(
        string path,
        WorktreeFailureReason reason,
        string description)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new WorktreeException(
                reason,
                $"The {description} '{path}' is not a valid path.",
                innerException: ex);
        }
    }

    private static bool IsSameOrDescendant(string path, string ancestor)
    {
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(candidate, parent, comparison))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;

        return candidate.StartsWith(prefix, comparison);
    }

    private static string ResolveRepositoryPath(Project project)
    {
        if (string.IsNullOrWhiteSpace(project.RepoPath))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.RepoPath is required.");
        }

        return GetFullPath(
            project.RepoPath.Trim(),
            WorktreeFailureReason.InvalidRepository,
            "repository path");
    }

    private async Task<string> EnsureRepositoryAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repositoryPath))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Repository path '{repositoryPath}' does not exist or is not a directory.");
        }

        var revParse = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--absolute-git-dir"],
            cancellationToken);

        if (!revParse.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.InvalidRepository,
                $"'{repositoryPath}' is not a git repository",
                revParse);
        }

        var gitDirectory = revParse.StandardOutput.Trim();
        if (gitDirectory.Length == 0)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                $"Git reported no git directory for '{repositoryPath}'.");
        }

        return GetFullPath(
            gitDirectory,
            WorktreeFailureReason.InvalidRepository,
            "git directory");
    }

    private static WorktreeRootSelection ResolveWorktreeRoot(
        Project project,
        string repositoryPath,
        string gitDirectory)
    {
        var isDefault = string.IsNullOrWhiteSpace(project.WorktreeRoot);
        var root = isDefault
            ? Path.Combine(repositoryPath, DefaultAtriumDirectoryName, DefaultWorktreeRootName)
            : project.WorktreeRoot!.Trim();

        if (!Path.IsPathRooted(root))
        {
            root = Path.Combine(repositoryPath, root);
        }

        root = GetFullPath(
            root,
            WorktreeFailureReason.InvalidWorktreeRoot,
            "worktree root");

        // A root inside .git would put agent files next to git's own state and can corrupt it.
        if (IsSameOrDescendant(root, gitDirectory) ||
            IsSameOrDescendant(root, Path.Combine(repositoryPath, ".git")))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Worktree root '{root}' is inside the repository git directory '{gitDirectory}'.");
        }

        return new WorktreeRootSelection(root, isDefault);
    }

    private static void EnsureDefaultRootIsIgnored(string repositoryPath)
    {
        var atriumDirectory = Path.Combine(repositoryPath, DefaultAtriumDirectoryName);
        var ignoreFile = Path.Combine(atriumDirectory, ".gitignore");

        try
        {
            Directory.CreateDirectory(atriumDirectory);

            // Git ignores an untracked directory only if something inside ignores it. This file
            // makes the default root self-ignoring without touching the project's own .gitignore.
            if (!File.Exists(ignoreFile))
            {
                File.WriteAllText(ignoreFile, "*\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"Could not write '{ignoreFile}' so the default worktree root stays ignored.",
                innerException: ex);
        }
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
                return GetFullPath(
                    root,
                    WorktreeFailureReason.InvalidRepository,
                    "main worktree path");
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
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
        CancellationToken cancellationToken,
        TimeSpan? timeoutOverride = null)
    {
        var commandTimeout = timeoutOverride ?? _commandTimeout;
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
        // Pin diagnostics to English so typed failures and their stderr stay stable everywhere.
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANG"] = "C";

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
        timeout.CancelAfter(commandTimeout);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var (partialOutput, partialError) = await StopAndDrainAsync(process, standardOutput, standardError);
            throw new WorktreeException(
                WorktreeFailureReason.Timeout,
                $"git {string.Join(' ', arguments)} timed out after " +
                $"{commandTimeout.TotalSeconds:0} seconds in '{workingDirectory}'.",
                partialError,
                partialOutput);
        }
        catch (OperationCanceledException)
        {
            await StopAndDrainAsync(process, standardOutput, standardError);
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

    private static async Task<(string StandardOutput, string StandardError)> StopAndDrainAsync(
        Process process,
        Task<string> standardOutput,
        Task<string> standardError)
    {
        Kill(process);

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The kill already happened; draining below is still best effort.
        }

        return (await TryReadOutputAsync(standardOutput), await TryReadOutputAsync(standardError));
    }

    private static async Task<string> TryReadOutputAsync(Task<string> output)
    {
        try
        {
            return await output.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // The process ended between the timeout and the kill, or cannot be killed; draining
            // below still collects whatever output was produced.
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

        try
        {
            return !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Could not inspect worktree path '{path}'.",
                innerException: ex);
        }
    }

    private readonly record struct WorktreeRootSelection(string Path, bool IsDefault);

    private readonly record struct BaseRefSelection(string Display, string Ref);

    private sealed record WorktreeContext(
        string RepositoryPath,
        string GitDirectory,
        string GitCommonDirectory,
        WorktreeRootSelection WorktreeRoot,
        string Path,
        string Branch,
        BaseRefSelection BaseRef);

    private readonly record struct GitResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public bool Succeeded => ExitCode == 0;
    }
}
