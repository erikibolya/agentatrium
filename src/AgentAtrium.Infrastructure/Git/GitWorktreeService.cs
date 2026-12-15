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
    private readonly ProjectCheckoutMutationGate _checkoutGate;

    public GitWorktreeService(ILogger<GitWorktreeService> logger)
        : this(logger, DefaultCommandTimeout, ProjectCheckoutMutationGate.Shared)
    {
    }

    /// <summary>Production constructor: the DI-provided gate carries the supervisor lease authority.</summary>
    public GitWorktreeService(
        ILogger<GitWorktreeService> logger,
        ProjectCheckoutMutationGate checkoutGate)
        : this(logger, DefaultCommandTimeout, checkoutGate)
    {
    }

    /// <summary>Test seam for a bounded merge that leaves a partially applied checkout.</summary>
    internal GitWorktreeService(ILogger<GitWorktreeService> logger, TimeSpan commandTimeout)
        : this(logger, commandTimeout, ProjectCheckoutMutationGate.Shared)
    {
    }

    internal GitWorktreeService(
        ILogger<GitWorktreeService> logger,
        TimeSpan commandTimeout,
        ProjectCheckoutMutationGate checkoutGate)
    {
        if (commandTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(commandTimeout), "The command timeout must be positive.");
        }

        _logger = logger;
        _commandTimeout = commandTimeout;
        _checkoutGate = checkoutGate;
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
        Guid? workerId = null,
        string? expectedCommitSha = null)
    {
        var result = await EnsureWithResultAsync(
            project,
            task,
            cancellationToken,
            workerId,
            expectedCommitSha);
        return result.Handle;
    }

    public async Task<WorktreeEnsureResult> EnsureWithResultAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? expectedCommitSha = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var context = await ResolveContextAsync(project, task, cancellationToken);

        if (context.WorktreeRoot.IsDefault)
        {
            EnsureDefaultRootIsIgnored(context.RepositoryPath);
        }

        // Release this task's own stale active-task lock before recovery touches the checkout.
        // A lock owned by another active task is refused and never unlocked.
        await ReleaseOwnActiveTaskLockForPathAsync(
            context.RepositoryPath,
            context.Path,
            task.Id,
            cancellationToken);

        // A worktree can be registered under an old WorktreeRoot. The project repository is the
        // source of truth for its own worktrees, so adopt the registered path instead of creating
        // a second checkout. Stale registrations are pruned by the lookup.
        var registered = await FindWorktreeForBranchAsync(
            context.RepositoryPath,
            context.Branch,
            task.Id,
            cancellationToken);

        if (registered is not null)
        {
            var registeredPath = GetFullPath(
                registered,
                WorktreeFailureReason.InvalidWorktreeRoot,
                "registered worktree path");

            if (!await ContainsReviewedCommitAsync(
                    registeredPath,
                    expectedCommitSha,
                    cancellationToken))
            {
                // The retained branch moved away from the reviewed history. Keep that tip on an
                // audit branch and recreate the task branch from the current base.
                await RecreateTaskBranchFromBaseAsync(
                    registeredPath,
                    context.Branch,
                    context.BaseRef.Ref,
                    cancellationToken);

                _logger.LogInformation(
                    "Recreated registered worktree {WorktreePath} on {Branch} from {BaseRef}; the previous tip was kept for audit.",
                    registeredPath,
                    context.Branch,
                    context.BaseRef.Display);

                return new WorktreeEnsureResult(
                    new WorktreeHandle(registeredPath, context.Branch, context.BaseRef.Display),
                    WorktreeEnsureKind.Recreated);
            }

            await SyncReusedBranchWithBaseAsync(
                registeredPath,
                context.BaseRef.Ref,
                cancellationToken);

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
                var repaired = false;
                if (!string.Equals(current, context.Branch, StringComparison.Ordinal))
                {
                    // The deterministic path belongs to this task. A checkout left on another
                    // branch (an old integration checkout or a manual switch) must not fail every
                    // retry with DuplicatePath. Preserve the other branch, including any
                    // uncommitted work, then switch the path back to the task branch.
                    await PreserveBranchForAuditAsync(context, current, cancellationToken);

                    var branchExists = await BranchExistsAsync(
                        context.RepositoryPath,
                        context.Branch,
                        cancellationToken);
                    var checkout = branchExists
                        ? await RunGitAsync(
                            context.Path,
                            ["checkout", context.Branch],
                            cancellationToken)
                        : await RunGitAsync(
                            context.Path,
                            ["checkout", "-b", context.Branch, context.BaseRef.Display],
                            cancellationToken);

                    if (!checkout.Succeeded)
                    {
                        throw Failure(
                            WorktreeFailureReason.CommandFailed,
                            $"Worktree path '{context.Path}' is on branch '{current}' and could not be switched to '{context.Branch}'",
                            checkout);
                    }

                    repaired = true;
                    _logger.LogInformation(
                        "Repaired worktree {WorktreePath} from branch {PreviousBranch} to {Branch}; the previous branch was kept for audit.",
                        context.Path,
                        current,
                        context.Branch);

                    if (!branchExists)
                    {
                        // The task branch did not exist; it was just created from the current
                        // base, so there is no reviewed history to lose.
                        return new WorktreeEnsureResult(
                            new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display),
                            WorktreeEnsureKind.Recreated);
                    }
                }

                if (!await ContainsReviewedCommitAsync(
                        context.Path,
                        expectedCommitSha,
                        cancellationToken))
                {
                    // The task branch no longer contains the reviewed commit (or it never did).
                    // Keep the old branch as an audit ref and start the task branch again from the
                    // current base, so the run can continue instead of blocking on a stale HEAD.
                    await RecreateTaskBranchFromBaseAsync(
                        context.Path,
                        context.Branch,
                        context.BaseRef.Ref,
                        cancellationToken);

                    _logger.LogInformation(
                        "Recreated worktree {WorktreePath} on {Branch} from {BaseRef}; the previous tip was kept for audit.",
                        context.Path,
                        context.Branch,
                        context.BaseRef.Display);

                    return new WorktreeEnsureResult(
                        new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display),
                        WorktreeEnsureKind.Recreated);
                }

                await SyncReusedBranchWithBaseAsync(
                    context.Path,
                    context.BaseRef.Ref,
                    cancellationToken);

                _logger.LogInformation(
                    "Adopting existing worktree {WorktreePath} on {Branch}",
                    context.Path,
                    context.Branch);
                return new WorktreeEnsureResult(
                    new WorktreeHandle(context.Path, context.Branch, context.BaseRef.Display),
                    repaired ? WorktreeEnsureKind.Recreated : WorktreeEnsureKind.Adopted);
            }

            if (IsExistingEmptyDirectory(context.Path))
            {
                // An empty directory is safe to reuse only for the deterministic task path.
                TryDeleteEmptyDirectory(context.Path);
            }
            else
            {
                // The path exists but is not a usable git worktree: an orphaned directory left
                // behind after its .git/worktrees metadata vanished or broke, or unrelated files
                // occupying the deterministic path. The task branch and its commits live in the
                // repository refs, so move the orphan aside for inspection and check the kept
                // branch out again instead of failing every retry.
                var orphanPath = QuarantineOrphanDirectory(context.Path);
                _logger.LogInformation(
                    "Moved orphan directory {WorktreePath} to {OrphanPath} before recreating the worktree on {Branch}",
                    context.Path,
                    orphanPath,
                    context.Branch);
            }

            // Broken or stale worktree registrations can keep the task branch marked as checked
            // out at this path after the orphan directory was removed or the metadata was lost.
            await PruneStaleWorktreesAsync(context.RepositoryPath, cancellationToken);

            if (await BranchExistsAsync(context.RepositoryPath, context.Branch, cancellationToken))
            {
                var adopted = await AddExistingBranchAsync(context, cancellationToken);
                await SyncReusedBranchWithBaseAsync(adopted.Path, context.BaseRef.Ref, cancellationToken);
                return new WorktreeEnsureResult(adopted, WorktreeEnsureKind.Recreated);
            }

            return new WorktreeEnsureResult(
                await CreateAsync(project, task, cancellationToken),
                WorktreeEnsureKind.Created);
        }

        if (await BranchExistsAsync(context.RepositoryPath, context.Branch, cancellationToken))
        {
            var adopted = await AddExistingBranchAsync(context, cancellationToken);
            await SyncReusedBranchWithBaseAsync(adopted.Path, context.BaseRef.Ref, cancellationToken);
            return new WorktreeEnsureResult(adopted, WorktreeEnsureKind.Recreated);
        }

        return new WorktreeEnsureResult(
            await CreateAsync(project, task, cancellationToken),
            WorktreeEnsureKind.Created);
    }

    /// <summary>
    /// Brings a reused task branch up to date with the current default-branch tip before a new
    /// run starts, so verify and the builder see platform/test fixes merged since the worktree was
    /// first created. A dirty worktree or a merge conflict is left untouched (the merge is
    /// aborted) rather than discarding work or blocking the retry.
    /// </summary>
    private async Task<bool> SyncReusedBranchWithBaseAsync(
        string worktreePath,
        string baseRef,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseRef))
        {
            return false;
        }

        var contains = await RunGitAsync(
            worktreePath,
            ["merge-base", "--is-ancestor", baseRef, "HEAD"],
            cancellationToken);
        if (contains.Succeeded)
        {
            return false;
        }

        if (contains.ExitCode != 1)
        {
            return false;
        }

        var status = await RunGitAsync(worktreePath, ["status", "--porcelain"], cancellationToken);
        if (!status.Succeeded || !string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            return false;
        }

        var merge = await RunGitAsync(worktreePath, ["merge", "--no-edit", baseRef], cancellationToken);
        if (merge.Succeeded)
        {
            _logger.LogInformation(
                "Updated reused worktree {WorktreePath} with the current {BaseRef} before the next run",
                worktreePath,
                baseRef);
            return true;
        }

        await RunGitAsync(worktreePath, ["merge", "--abort"], cancellationToken);
        _logger.LogInformation(
            "Reused worktree {WorktreePath} could not be fast-merged with {BaseRef}; leaving the task branch unchanged for the builder",
            worktreePath,
            baseRef);
        return false;
    }

    /// <summary>
    /// True when no reviewed commit was supplied, or when the supplied commit is still reachable
    /// from the checkout's <c>HEAD</c>. An integration commit that contains the reviewed commit is
    /// therefore still adopted; only a branch whose history no longer contains it is recreated.
    /// </summary>
    private async Task<bool> ContainsReviewedCommitAsync(
        string worktreePath,
        string? expectedCommitSha,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedCommitSha))
        {
            return true;
        }

        var reviewed = expectedCommitSha.Trim();
        var head = await RunGitAsync(worktreePath, ["rev-parse", "HEAD"], cancellationToken);
        if (!head.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD failed in '{worktreePath}'",
                head);
        }

        if (string.Equals(head.StandardOutput.Trim(), reviewed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ancestor = await RunGitAsync(
            worktreePath,
            ["merge-base", "--is-ancestor", reviewed, head.StandardOutput.Trim()],
            cancellationToken);

        if (ancestor.Succeeded)
        {
            return true;
        }

        if (ancestor.ExitCode == 1)
        {
            return false;
        }

        throw Failure(
            WorktreeFailureReason.CommandFailed,
            $"git merge-base --is-ancestor failed in '{worktreePath}' while checking reviewed commit '{reviewed}'",
            ancestor);
    }

    /// <summary>
    /// Keeps work found on another branch before the deterministic path is switched back to its
    /// task branch. A dirty checkout is committed on that branch first so no uncommitted file is
    /// discarded; a clean branch is left exactly as it was. The branch itself is never deleted.
    /// </summary>
    private async Task PreserveBranchForAuditAsync(
        WorktreeContext context,
        string currentBranch,
        CancellationToken cancellationToken)
    {
        if (!await IsDirtyCoreAsync(context.Path, cancellationToken))
        {
            return;
        }

        if (string.Equals(currentBranch, "HEAD", StringComparison.Ordinal))
        {
            var auditBranch = await ReserveAuditBranchNameAsync(
                context.RepositoryPath,
                context.Branch,
                cancellationToken);
            var detach = await RunGitAsync(
                context.Path,
                ["checkout", "-b", auditBranch],
                cancellationToken);
            if (!detach.Succeeded)
            {
                throw Failure(
                    WorktreeFailureReason.CommandFailed,
                    $"Detached worktree '{context.Path}' could not be preserved on audit branch '{auditBranch}'",
                    detach);
            }

            currentBranch = auditBranch;
        }

        var add = await RunGitAsync(context.Path, ["add", "-A"], cancellationToken);
        if (!add.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git add failed while preserving branch '{currentBranch}' in '{context.Path}'",
                add);
        }

        var commit = await RunGitAsync(
            context.Path,
            [
                "commit",
                "-m",
                $"chore: keep {currentBranch} work before task worktree recovery"
            ],
            cancellationToken);
        if (!commit.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"Uncommitted work on branch '{currentBranch}' in '{context.Path}' could not be preserved",
                commit);
        }

        _logger.LogInformation(
            "Committed uncommitted work on branch {Branch} in {WorktreePath} before switching the path to {TaskBranch}.",
            currentBranch,
            context.Path,
            context.Branch);
    }

    /// <summary>
    /// Preserves the current task branch tip under an <c>atrium-audit/</c> ref and creates the task
    /// branch again from the current base. The old branch is never deleted.
    /// </summary>
    private async Task RecreateTaskBranchFromBaseAsync(
        string worktreePath,
        string branch,
        string baseRef,
        CancellationToken cancellationToken)
    {
        var head = await RunGitAsync(worktreePath, ["rev-parse", "HEAD"], cancellationToken);
        if (!head.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git rev-parse HEAD failed in '{worktreePath}'",
                head);
        }

        var oldTip = head.StandardOutput.Trim();
        var auditBranch = await ReserveAuditBranchNameAsync(
            worktreePath,
            branch,
            cancellationToken,
            oldTip);

        var rename = await RunGitAsync(
            worktreePath,
            ["branch", "-m", auditBranch],
            cancellationToken);
        if (!rename.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"Branch '{branch}' in '{worktreePath}' could not be kept as audit branch '{auditBranch}'",
                rename);
        }

        var recreate = await RunGitAsync(
            worktreePath,
            ["checkout", "-b", branch, baseRef],
            cancellationToken);
        if (!recreate.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"Worktree '{worktreePath}' could not recreate branch '{branch}' from '{baseRef}'",
                recreate);
        }

        _logger.LogInformation(
            "Kept branch {Branch} at {OldTip} as audit branch {AuditBranch}; recreated the task branch from {BaseRef}.",
            branch,
            oldTip,
            auditBranch,
            baseRef);
    }

    private async Task<string> ReserveAuditBranchNameAsync(
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken,
        string? tip = null)
    {
        var slug = branch.Replace('/', '-').Trim('-');
        if (slug.Length == 0)
        {
            slug = "task";
        }

        var suffix = tip is null || tip.Length == 0
            ? string.Empty
            : "-" + tip[..Math.Min(8, tip.Length)];
        var candidate = $"atrium-audit/{slug}{suffix}";
        var counter = 1;

        while (await BranchExistsAsync(repositoryPath, candidate, cancellationToken))
        {
            counter++;
            candidate = $"atrium-audit/{slug}{suffix}-{counter}";
        }

        return candidate;
    }

    private async Task<string?> FindWorktreeForBranchAsync(
        string repositoryPath,
        string branch,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var registrations = await ReadWorktreeRegistrationsAsync(
            repositoryPath,
            cancellationToken);

        var branchRef = "refs/heads/" + branch;
        string? match = null;
        var stale = false;

        foreach (var registration in registrations)
        {
            if (registration.Path is null ||
                !string.Equals(registration.BranchRef, branchRef, StringComparison.Ordinal))
            {
                continue;
            }

            var candidatePath = GetFullPath(
                registration.Path,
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
                    // The registration points at a directory that is no longer a linked worktree,
                    // for example an orphan whose .git file or administrative metadata vanished.
                    // Mark it stale so prune can clear it even though the directory still exists.
                    stale = true;
                    continue;
                }

                if (registration.Locked)
                {
                    await ReleaseLockForTaskAsync(
                        repositoryPath,
                        candidatePath,
                        registration.LockReason,
                        taskId,
                        cancellationToken);
                }

                match = candidatePath;
                break;
            }

            if (registration.Locked)
            {
                if (WorktreeLockReason.IsActiveTaskFor(registration.LockReason, taskId))
                {
                    // The task's own lock survived the interrupted attempt even though the
                    // checkout directory is gone; release it before pruning the stale metadata.
                    await UnlockWorktreeAsync(
                        repositoryPath,
                        candidatePath,
                        registration.LockReason,
                        cancellationToken);
                    stale = true;
                    continue;
                }

                throw LockedWorktreeFailure(candidatePath, registration.LockReason, taskId);
            }

            stale = true;
        }

        if (stale)
        {
            // Remove worktree metadata whose directory vanished or is no longer a linked
            // worktree. The branch itself is kept.
            await PruneStaleWorktreesAsync(repositoryPath, cancellationToken);
        }

        return match;
    }

    /// <summary>
    /// Releases this task's own stale <c>active task &lt;id&gt;</c> lock on one path, if any.
    /// Another active task's lock is never released: it is a typed <see cref="LockedWorktree"/>
    /// failure. Unqualified locks stay untouched so existing manual/human lock protection and
    /// git's own error reporting are preserved.
    /// </summary>
    private async Task ReleaseOwnActiveTaskLockForPathAsync(
        string repositoryPath,
        string worktreePath,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var registrations = await ReadWorktreeRegistrationsAsync(
            repositoryPath,
            cancellationToken);

        foreach (var registration in registrations)
        {
            if (registration.Path is null ||
                !WorktreePathComparer.AreEquivalent(registration.Path, worktreePath) ||
                !registration.Locked)
            {
                continue;
            }

            await ReleaseLockForTaskAsync(
                repositoryPath,
                worktreePath,
                registration.LockReason,
                taskId,
                cancellationToken);
            return;
        }
    }

    private async Task ReleaseLockForTaskAsync(
        string repositoryPath,
        string worktreePath,
        string? lockReason,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        if (WorktreeLockReason.IsActiveTaskFor(lockReason, taskId))
        {
            await UnlockWorktreeAsync(repositoryPath, worktreePath, lockReason, cancellationToken);
            return;
        }

        if (WorktreeLockReason.TryReadActiveTaskId(lockReason, out var owner) && owner != taskId)
        {
            throw new WorktreeException(
                WorktreeFailureReason.LockedWorktree,
                $"Worktree '{worktreePath}' is locked by another active task ({owner:D}: {lockReason}); it was not unlocked or removed.");
        }
    }

    private WorktreeException LockedWorktreeFailure(
        string worktreePath,
        string? lockReason,
        Guid taskId)
    {
        if (WorktreeLockReason.TryReadActiveTaskId(lockReason, out var owner) && owner != taskId)
        {
            return new WorktreeException(
                WorktreeFailureReason.LockedWorktree,
                $"Worktree registration '{worktreePath}' is locked by another active task ({owner:D}: {lockReason}); it was not unlocked or removed.");
        }

        return new WorktreeException(
            WorktreeFailureReason.LockedWorktree,
            $"Worktree registration '{worktreePath}' is locked but its directory is missing. Run 'git worktree unlock \"{worktreePath}\"' (or remove the registration) before retrying.");
    }

    private async Task UnlockWorktreeAsync(
        string repositoryPath,
        string worktreePath,
        string? lockReason,
        CancellationToken cancellationToken)
    {
        var unlock = await RunGitAsync(
            repositoryPath,
            ["worktree", "unlock", worktreePath],
            cancellationToken);

        if (!unlock.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git worktree unlock failed for '{worktreePath}'",
                unlock);
        }

        _logger.LogInformation(
            "Released stale active-task lock ({LockReason}) on worktree {WorktreePath}",
            lockReason ?? WorktreeLockReason.ActiveTaskPrefix + "(unknown)",
            worktreePath);
    }

    private async Task<IReadOnlyList<RegisteredWorktree>> ReadWorktreeRegistrationsAsync(
        string repositoryPath,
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

        var registrations = new List<RegisteredWorktree>();
        foreach (var block in list.StandardOutput.Split(
                     "\n\n",
                     StringSplitOptions.RemoveEmptyEntries))
        {
            string? path = null;
            string? branch = null;
            var locked = false;
            string? lockReason = null;

            foreach (var rawLine in block.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    path = line["worktree ".Length..];
                }
                else if (line.StartsWith("branch ", StringComparison.Ordinal))
                {
                    branch = line["branch ".Length..];
                }
                else if (string.Equals(line, "locked", StringComparison.Ordinal) ||
                         line.StartsWith("locked ", StringComparison.Ordinal))
                {
                    locked = true;
                    lockReason = line.Length > "locked".Length
                        ? line["locked".Length..].Trim()
                        : null;
                }
            }

            registrations.Add(new RegisteredWorktree(path, branch, locked, lockReason));
        }

        return registrations;
    }

    private async Task PruneStaleWorktreesAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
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
        var repositoryRoot = await ResolveRepositoryRootAsync(worktreePath, cancellationToken);

        // A stale active-task lock held by this same task must not block recovery or survive a
        // failed removal. Release only our own task's lock; another running task's lock stays.
        if (TryGetTaskIdFromBranch(handle.Branch, out var taskId))
        {
            await ReleaseOwnActiveTaskLockForPathAsync(
                repositoryRoot,
                worktreePath,
                taskId,
                cancellationToken);
        }

        // Check dirtiness before removal so a lock or permission failure is never misreported as
        // dirty; whatever git reports for the removal itself is kept verbatim below.
        if (!force && await IsDirtyCoreAsync(worktreePath, cancellationToken))
        {
            throw new WorktreeException(
                WorktreeFailureReason.DirtyWorktree,
                $"Worktree '{worktreePath}' has uncommitted changes; use force to remove it.");
        }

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

    public async Task<bool> HeadContainsPathAsync(
        WorktreeHandle handle,
        string repositoryRelativePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRelativePath);

        var worktreePath = RequireWorktreePath(handle);
        var normalized = repositoryRelativePath.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0
            || normalized.Contains("../", StringComparison.Ordinal)
            || normalized.StartsWith("..", StringComparison.Ordinal))
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"The repository-relative path '{repositoryRelativePath}' is not safe.");
        }

        var tree = await RunGitAsync(
            worktreePath,
            ["ls-tree", "-r", "--name-only", "HEAD", "--", normalized],
            cancellationToken);

        if (!tree.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git ls-tree HEAD failed in '{worktreePath}'",
                tree);
        }

        return tree.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(path => path.StartsWith(normalized + "/", StringComparison.Ordinal)
                || string.Equals(path, normalized, StringComparison.Ordinal));
    }

    public async Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
        Project project,
        string sourceBranch,
        string expectedCommitSha,
        string? message = null,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? integrationCommitSha = null)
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

        // The review preflight is the same inspection the visible checkout status uses: the merge
        // target must be on the default branch, clean and not behind (or diverged from) its
        // remote. A stale base is refused here even when a caller skips the coordinator.
        var checkout = await InspectCheckoutAsync(project, cancellationToken);
        switch (checkout.State)
        {
            case ProjectCheckoutState.RepositoryMissing:
                throw new WorktreeException(
                    WorktreeFailureReason.InvalidRepository,
                    checkout.Detail ?? $"Repository path '{repositoryPath}' is not a usable git checkout.");

            case ProjectCheckoutState.WrongBranch:
                throw new WorktreeException(
                    WorktreeFailureReason.WrongBranch,
                    $"The project checkout '{repositoryPath}' is on '{checkout.CurrentBranch}', not the default branch '{defaultBranch}'. Check out the default branch before approving the merge.");

            case ProjectCheckoutState.DirtyCheckout:
                throw new WorktreeException(
                    WorktreeFailureReason.DirtyRepository,
                    $"The project checkout '{repositoryPath}' has uncommitted changes; the merge was not attempted.");

            case ProjectCheckoutState.BehindRemote:
                throw new WorktreeException(
                    WorktreeFailureReason.BehindRemote,
                    checkout.Detail ??
                    $"The project checkout '{repositoryPath}' is behind '{checkout.UpstreamRef}' by {checkout.Behind} commit(s); sync the default branch before approving the merge.",
                    gitStdout: checkout.UpstreamSha);

            case ProjectCheckoutState.DivergedFromRemote:
                throw new WorktreeException(
                    WorktreeFailureReason.DivergedFromRemote,
                    checkout.Detail ??
                    $"The project checkout '{repositoryPath}' and '{checkout.UpstreamRef}' have diverged ({checkout.Ahead} ahead, {checkout.Behind} behind); reconcile the default branch before approving the merge.",
                    gitStdout: checkout.UpstreamSha);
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
        var reviewedTip = expectedCommitSha.Trim();
        if (!string.Equals(sourceTip, reviewedTip, StringComparison.OrdinalIgnoreCase))
        {
            // A crash after an automatic integration can leave the run branch on the verified
            // integration commit, which contains the reviewed commit. Only that exact recorded tip
            // is accepted, and only after proving it still contains the reviewed work; any other
            // moved tip stays a stale review.
            var recordedIntegrationTip = integrationCommitSha?.Trim();
            if (string.IsNullOrEmpty(recordedIntegrationTip) ||
                !string.Equals(sourceTip, recordedIntegrationTip, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorktreeException(
                    WorktreeFailureReason.StaleCommit,
                    $"Run branch '{sourceBranch}' is at '{sourceTip}', not the approved commit '{reviewedTip}'. The review is stale; do not merge.");
            }

            var reviewedAncestor = await RunGitAsync(
                repositoryPath,
                ["merge-base", "--is-ancestor", reviewedTip, sourceTip],
                cancellationToken);
            if (!reviewedAncestor.Succeeded)
            {
                if (reviewedAncestor.ExitCode != 1)
                {
                    throw Failure(
                        WorktreeFailureReason.MergeFailed,
                        $"git merge-base --is-ancestor failed for the recorded integration of '{sourceBranch}'",
                        reviewedAncestor);
                }

                throw new WorktreeException(
                    WorktreeFailureReason.StaleCommit,
                    $"Run branch '{sourceBranch}' is at the recorded integration commit '{sourceTip}', but the approved commit '{reviewedTip}' is not an ancestor. The review is stale; do not merge.");
            }

            _logger.LogInformation(
                "Run branch {Branch} is on the recorded integration commit {Integration}; the verified tip contains reviewed commit {Reviewed}.",
                sourceBranch,
                sourceTip,
                reviewedTip);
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

    /// <summary>
    /// Reads the project's shared checkout without changing it. It is the single source of the
    /// review preflight: branch, cleanliness and the relation to the remote-tracking default
    /// branch. A missing remote-tracking ref is reported as <see cref="ProjectCheckoutState.Ready"/>
    /// with no upstream, because a checkout without a fetched remote cannot be behind it.
    /// </summary>
    public async Task<ProjectCheckoutStatus> InspectCheckoutAsync(
        Project project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var defaultBranch = project.DefaultBranch?.Trim();
        if (string.IsNullOrWhiteSpace(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.DefaultBranch is required to inspect the review merge target.");
        }

        if (string.IsNullOrWhiteSpace(project.RepoPath) || !Directory.Exists(project.RepoPath.Trim()))
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.RepositoryMissing,
                defaultBranch,
                string.Empty,
                null,
                null,
                null,
                0,
                0,
                $"The project repository '{project.RepoPath}' does not exist.");
        }

        var repositoryPath = ResolveRepositoryPath(project);
        try
        {
            await EnsureRepositoryAsync(repositoryPath, cancellationToken);
        }
        catch (WorktreeException ex) when (ex.Reason == WorktreeFailureReason.InvalidRepository)
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.RepositoryMissing,
                defaultBranch,
                string.Empty,
                null,
                null,
                null,
                0,
                0,
                ex.Message);
        }

        var branchResult = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--abbrev-ref", "HEAD"],
            cancellationToken);
        var currentBranch = branchResult.Succeeded ? branchResult.StandardOutput.Trim() : string.Empty;

        var headResult = await RunGitAsync(repositoryPath, ["rev-parse", "HEAD"], cancellationToken);
        var headSha = headResult.Succeeded ? headResult.StandardOutput.Trim() : null;

        if (!branchResult.Succeeded ||
            string.IsNullOrWhiteSpace(currentBranch) ||
            string.Equals(currentBranch, "HEAD", StringComparison.Ordinal))
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.WrongBranch,
                defaultBranch,
                string.IsNullOrWhiteSpace(currentBranch) ? "(detached)" : currentBranch,
                headSha,
                null,
                null,
                0,
                0,
                $"The project checkout '{repositoryPath}' is not on a named branch; check out '{defaultBranch}' before merging.");
        }

        if (!string.Equals(currentBranch, defaultBranch, StringComparison.Ordinal))
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.WrongBranch,
                defaultBranch,
                currentBranch,
                headSha,
                null,
                null,
                0,
                0,
                $"The project checkout '{repositoryPath}' is on '{currentBranch}', not the default branch '{defaultBranch}'.");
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
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.DirtyCheckout,
                defaultBranch,
                currentBranch,
                headSha,
                null,
                null,
                0,
                0,
                $"The project checkout '{repositoryPath}' has uncommitted changes.");
        }

        var upstream = await ResolveUpstreamAsync(repositoryPath, defaultBranch, cancellationToken);
        if (upstream is not { Ref: var upstreamRef, Sha: { } upstreamSha })
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.Ready,
                defaultBranch,
                currentBranch,
                headSha,
                upstream?.Ref,
                upstream?.Sha,
                0,
                0,
                upstream is null
                    ? $"The project checkout '{repositoryPath}' has no remote-tracking default branch; it cannot be behind a remote."
                    : $"The remote-tracking ref '{upstream.Value.Ref}' is not available locally; the checkout was not compared to a remote.");
        }

        var counts = await RunGitAsync(
            repositoryPath,
            ["rev-list", "--left-right", "--count", $"HEAD...{upstreamRef}"],
            cancellationToken);
        if (!counts.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git rev-list failed while comparing '{repositoryPath}' with '{upstreamRef}'",
                counts);
        }

        var (ahead, behind) = ParseLeftRightCounts(counts.StandardOutput);
        var unpublished = ahead > 0
            ? await ReadUnpublishedCommitsAsync(repositoryPath, upstreamRef, cancellationToken)
            : [];
        DateTimeOffset? oldestUnpublishedAt = unpublished.Count > 0 ? unpublished[0].CommittedAt : null;
        if (behind == 0)
        {
            return new ProjectCheckoutStatus(
                ProjectCheckoutState.Ready,
                defaultBranch,
                currentBranch,
                headSha,
                upstreamRef,
                upstreamSha,
                ahead,
                0,
                ahead == 0
                    ? null
                    : $"The project checkout '{repositoryPath}' is ahead of '{upstreamRef}' by {ahead} commit(s); local work is not pushed yet.",
                oldestUnpublishedAt,
                unpublished);
        }

        var state = ahead == 0
            ? ProjectCheckoutState.BehindRemote
            : ProjectCheckoutState.DivergedFromRemote;

        var detail = ahead == 0
            ? $"The project checkout '{repositoryPath}' is behind '{upstreamRef}' by {behind} commit(s); a reviewed branch would be merged into a stale base."
            : $"The project checkout '{repositoryPath}' and '{upstreamRef}' have diverged ({ahead} ahead, {behind} behind); reconcile the default branch before merging.";

        return new ProjectCheckoutStatus(
            state,
            defaultBranch,
            currentBranch,
            headSha,
            upstreamRef,
            upstreamSha,
            ahead,
            behind,
            detail,
            oldestUnpublishedAt,
            unpublished);
    }

    /// <summary>
    /// Lists the commits in <paramref name="upstreamRef"/>..HEAD oldest first with their committer
    /// time, so the publish policy can measure the oldest unpublished commit durably from git.
    /// A log failure degrades to an empty list rather than hiding the checkout state.
    /// </summary>
    private async Task<IReadOnlyList<UnpublishedCommitInfo>> ReadUnpublishedCommitsAsync(
        string repositoryPath,
        string upstreamRef,
        CancellationToken cancellationToken)
    {
        var log = await RunGitAsync(
            repositoryPath,
            ["log", "--reverse", "--format=%H%x09%ct", $"{upstreamRef}..HEAD"],
            cancellationToken);
        if (!log.Succeeded)
        {
            return [];
        }

        var commits = new List<UnpublishedCommitInfo>();
        foreach (var line in log.StandardOutput.Split(
                     '\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf('\t');
            if (separator <= 0 || separator == line.Length - 1)
            {
                continue;
            }

            var sha = line[..separator].Trim();
            if (sha.Length == 0 ||
                !long.TryParse(
                    line[(separator + 1)..].Trim(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var seconds))
            {
                continue;
            }

            commits.Add(new UnpublishedCommitInfo(
                sha,
                DateTimeOffset.FromUnixTimeSeconds(seconds)));
        }

        return commits;
    }

    /// <summary>
    /// Reads the tip of one local branch in the project's shared checkout without changing it.
    /// This is the merge target the repeated-merge guard keys on, so a missing repository is a
    /// typed failure rather than an empty head; only a genuinely absent branch returns null.
    /// </summary>
    public async Task<string?> ResolveBranchHeadAsync(
        Project project,
        string branch,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);

        // Worker routing is owned by WorkerGitWorktreeService; this local service only receives a
        // project whose checkout is on this machine.
        _ = workerId;

        var repositoryPath = ResolveRepositoryPath(project);
        await EnsureRepositoryAsync(repositoryPath, cancellationToken);

        var normalizedBranch = branch.Trim();
        var result = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--verify", "--quiet", $"refs/heads/{normalizedBranch}^{{commit}}"],
            cancellationToken);

        if (result.Succeeded)
        {
            var sha = result.StandardOutput.Trim();
            return sha.Length == 0 ? null : sha;
        }

        // `--quiet` suppresses the missing-ref diagnostic. Any other failure keeps its stderr so
        // the caller fails closed instead of treating an unreadable checkout as a missing branch.
        if (string.IsNullOrWhiteSpace(result.StandardError))
        {
            return null;
        }

        throw Failure(
            WorktreeFailureReason.CommandFailed,
            $"git rev-parse failed for branch '{normalizedBranch}' in '{repositoryPath}'",
            result);
    }

    /// <summary>
    /// True when <paramref name="commitSha"/> is already an ancestor of the project's default
    /// branch. The comparison uses the default branch ref, not <c>HEAD</c>, so a checkout that was
    /// inspected on another branch cannot change the answer.
    /// </summary>
    public async Task<bool> IsCommitAncestorOfDefaultBranchAsync(
        Project project,
        string commitSha,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);

        // Worker routing is owned by WorkerGitWorktreeService; this local service only receives a
        // project whose checkout is on this machine.
        _ = workerId;

        var defaultBranch = project.DefaultBranch?.Trim();
        if (string.IsNullOrWhiteSpace(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.DefaultBranch is required to check whether a commit is already merged.");
        }

        var repositoryPath = ResolveRepositoryPath(project);
        await EnsureRepositoryAsync(repositoryPath, cancellationToken);

        var ancestor = await RunGitAsync(
            repositoryPath,
            [
                "merge-base",
                "--is-ancestor",
                commitSha.Trim(),
                $"refs/heads/{defaultBranch}"
            ],
            cancellationToken);

        if (ancestor.Succeeded)
        {
            return true;
        }

        if (ancestor.ExitCode == 1)
        {
            return false;
        }

        throw Failure(
            WorktreeFailureReason.CommandFailed,
            $"git merge-base --is-ancestor failed for '{commitSha}' and '{defaultBranch}' in '{repositoryPath}'",
            ancestor);
    }

    /// <summary>
    /// Repairs a stale project checkout and replaces a stale local auto-sync branch, if one exists.
    /// The default branch is merged with its remote-tracking ref only when the checkout is on the
    /// default branch and clean. A stale auto-sync branch is always backed up before deletion, and
    /// a fresh branch is created from the current local default so the external sync can open a
    /// new pull request. A conflict, dirty checkout or unreachable checkout is returned as a typed
    /// blocker and nothing is discarded.
    /// </summary>
    public async Task<ProjectSyncResult> SyncCheckoutAsync(
        Project project,
        bool replaceStaleAutoSyncBranches = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        // The sync repair and the review merge both write the shared checkout. Serialize them so a
        // human sync cannot race an autonomous merge into the same working tree. The gate also
        // refuses a passive app instance that does not own the durable supervisor lease.
        using var lease = await _checkoutGate.AcquireAsync(cancellationToken);

        var before = await InspectCheckoutAsync(project, cancellationToken);
        if (before.State is ProjectCheckoutState.RepositoryMissing or
            ProjectCheckoutState.WrongBranch or
            ProjectCheckoutState.DirtyCheckout)
        {
            var blocker = before.State switch
            {
                ProjectCheckoutState.RepositoryMissing => ProjectSyncBlocker.RepositoryMissing,
                ProjectCheckoutState.WrongBranch => ProjectSyncBlocker.WrongBranch,
                _ => ProjectSyncBlocker.DirtyCheckout
            };

            return new ProjectSyncResult(
                ProjectSyncOutcome.Blocked,
                blocker,
                before.Detail,
                before,
                before,
                [],
                [],
                [],
                [],
                []);
        }

        var repositoryPath = ResolveRepositoryPath(project);
        var defaultBranch = project.DefaultBranch!.Trim();

        // A local remote-tracking ref is only as fresh as the last fetch. Merging it without
        // refreshing first hides a remote that advanced (including after this platform's own
        // auto-sync PR merged), so inspect again only after the worker has fetched the remote.
        var remote = await ResolveDefaultRemoteAsync(repositoryPath, defaultBranch, cancellationToken);
        if (remote is not null)
        {
            var fetch = await FetchRemoteAsync(repositoryPath, remote, cancellationToken);
            if (!fetch.Succeeded)
            {
                return new ProjectSyncResult(
                    ProjectSyncOutcome.Blocked,
                    ProjectSyncBlocker.RemoteUnavailable,
                    $"Could not refresh '{remote}' before synchronizing '{defaultBranch}': {fetch.Detail}",
                    before,
                    before,
                    [],
                    [],
                    [],
                    [],
                    []);
            }

            // The merge decision and the reported Before/After must describe the refreshed remote,
            // never the remote-tracking ref from a previous tick.
            before = await InspectCheckoutAsync(project, cancellationToken);
        }

        var merged = false;
        var conflicts = new List<string>();

        if (before.State is ProjectCheckoutState.BehindRemote or ProjectCheckoutState.DivergedFromRemote &&
            before.UpstreamRef is { Length: > 0 } upstreamRef)
        {
            var mergeMessage = $"chore: sync {defaultBranch} with {DisplayRemoteRef(upstreamRef)}";
            var mergeArguments = before.State == ProjectCheckoutState.BehindRemote
                // A strictly-behind checkout has no local work to preserve. Fast-forward it instead
                // of inventing a merge commit, which would leave the checkout one commit ahead and
                // produce an empty auto-sync pull request on every remote change.
                ? new List<string> { "merge", "--ff-only", upstreamRef }
                : new List<string> { "merge", "--no-ff", "--no-edit", "-m", mergeMessage, upstreamRef };
            GitResult merge;
            try
            {
                // The merge is deliberately non-cancellable: abandoning it mid-flight can leave the
                // checkout with MERGE_HEAD or a staged tree. The command still has its own bounded
                // timeout; a timeout is cleaned up before the typed blocker escapes.
                merge = await RunGitAsync(
                    repositoryPath,
                    mergeArguments,
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is WorktreeException or IOException)
            {
                var cleanup = await CleanupFailedMergeAsync(repositoryPath);
                var timedOut = ex is WorktreeException typed && typed.Reason == WorktreeFailureReason.Timeout;
                var detail = timedOut
                    ? $"Merging '{DisplayRemoteRef(upstreamRef)}' into '{defaultBranch}' timed out; the checkout was restored."
                    : $"Merging '{DisplayRemoteRef(upstreamRef)}' into '{defaultBranch}' failed: {ex.Message}";

                return new ProjectSyncResult(
                    ProjectSyncOutcome.Blocked,
                    timedOut ? ProjectSyncBlocker.MergeTimeout : ProjectSyncBlocker.MergeFailed,
                    detail + (cleanup is null ? string.Empty : $" Cleanup also reported: {cleanup}"),
                    before,
                    await InspectCheckoutAsync(project, cancellationToken),
                    [],
                    [],
                    [],
                    [],
                    []);
            }

            if (!merge.Succeeded)
            {
                conflicts = await ReadConflictPathsAsync(repositoryPath);
                // The same abort/reset/clean recovery the review merge uses: a failed sync merge
                // must never leave the shared checkout with MERGE_HEAD or a staged tree.
                var cleanup = await CleanupFailedMergeAsync(repositoryPath);
                var detail = conflicts.Count == 0
                    ? $"Merging '{DisplayRemoteRef(upstreamRef)}' into '{defaultBranch}' failed: {merge.StandardError.Trim()}"
                    : $"Merging '{DisplayRemoteRef(upstreamRef)}' into '{defaultBranch}' hit a conflict in {string.Join(", ", conflicts)}; the merge was aborted and the checkout was left clean.";
                if (cleanup is not null)
                {
                    detail += $" Cleanup also reported: {cleanup}";
                }

                return new ProjectSyncResult(
                    ProjectSyncOutcome.Blocked,
                    ProjectSyncBlocker.MergeConflict,
                    detail,
                    before,
                    await InspectCheckoutAsync(project, cancellationToken),
                    [],
                    [],
                    [],
                    [],
                    conflicts);
            }

            merged = true;
        }

        var afterMerge = await InspectCheckoutAsync(project, cancellationToken);
        IReadOnlyList<string> replaced = [];
        IReadOnlyList<string> created = [];
        IReadOnlyList<string> backups = [];
        IReadOnlyList<string> openPullRequests = [];
        IReadOnlyList<string> activeBranches = [];
        IReadOnlyList<string> activeRemoteBranches = [];

        if (replaceStaleAutoSyncBranches)
        {
            var replacement = await ReplaceStaleAutoSyncBranchesAsync(
                repositoryPath,
                defaultBranch,
                afterMerge,
                cancellationToken);

            if (replacement.OpenPullRequests.Count > 0)
            {
                // The local branch was replaced, but a remote counterpart still exists. Keep the
                // local repair and report the open PR instead of treating it as a failed repair.
                replaced = replacement.Replaced;
                created = replacement.Created;
                backups = replacement.Backups;
                openPullRequests = replacement.OpenPullRequests;
                activeBranches = replacement.Active;
                activeRemoteBranches = replacement.ActiveRemote;
            }
            else if (!replacement.Succeeded)
            {
                return new ProjectSyncResult(
                    ProjectSyncOutcome.Blocked,
                    ProjectSyncBlocker.AutoSyncBranchReplacementFailed,
                    replacement.Error,
                    before,
                    await InspectCheckoutAsync(project, cancellationToken),
                    replacement.Replaced,
                    replacement.Created,
                    replacement.Backups,
                    replacement.OpenPullRequests,
                    [],
                    replacement.Active,
                    replacement.ActiveRemote);
            }
            else
            {
                replaced = replacement.Replaced;
                created = replacement.Created;
                backups = replacement.Backups;
                openPullRequests = replacement.OpenPullRequests;
                activeBranches = replacement.Active;
                activeRemoteBranches = replacement.ActiveRemote;
            }
        }

        var after = await InspectCheckoutAsync(project, cancellationToken);

        if (openPullRequests.Count > 0)
        {
            // The local default was repaired and the stale local branches were backed up, but the
            // old auto-sync branches still exist on the remote, so their pull requests are still
            // open. Never report a clean success while those PRs can keep the forge dirty; name
            // them and let a human close or supersede them before a fresh branch is pushed.
            var detail =
                $"Merged the remote into '{defaultBranch}' and cleared the stale local auto-sync branch(es), " +
                $"but the remote branch(es) {string.Join(", ", openPullRequests)} still exist. " +
                "Close or supersede their pull request(s), then run sync again to create a fresh auto-sync branch. " +
                $"The local default is ahead of its remote by {after.Ahead} commit(s); Backups: {(backups.Count == 0 ? "none" : string.Join(", ", backups))}.";

            return new ProjectSyncResult(
                ProjectSyncOutcome.AutoSyncPullRequestOpen,
                ProjectSyncBlocker.AutoSyncPullRequestOpen,
                detail,
                before,
                after,
                replaced,
                created,
                backups,
                openPullRequests,
                conflicts,
                activeBranches,
                activeRemoteBranches);
        }

        var outcome = replaced.Count > 0 || created.Count > 0
            ? ProjectSyncOutcome.AutoSyncBranchReplaced
            : merged
                ? ProjectSyncOutcome.Synchronized
                : before.UpstreamRef is null
                    ? ProjectSyncOutcome.NoRemote
                    : ProjectSyncOutcome.UpToDate;

        var message = outcome switch
        {
            ProjectSyncOutcome.AutoSyncBranchReplaced =>
                $"Replaced {replaced.Count} stale auto-sync branch(es) with {created.Count} fresh branch(es) from '{defaultBranch}'. Backups: {string.Join(", ", backups)}.",
            ProjectSyncOutcome.Synchronized =>
                before.State == ProjectCheckoutState.BehindRemote
                    ? $"Fast-forwarded '{defaultBranch}' to '{DisplayRemoteRef(before.UpstreamRef!)}'. The checkout is ready for review merges."
                    : $"Merged '{DisplayRemoteRef(before.UpstreamRef!)}' into '{defaultBranch}'. The checkout is ready for review merges.",
            ProjectSyncOutcome.NoRemote =>
                "No remote-tracking default branch exists; nothing was synchronized.",
            _ =>
                after.Ahead > 0
                    ? $"The checkout is current with its remote and ahead by {after.Ahead} commit(s); no stale auto-sync branch needed replacement."
                    : "The checkout is already current with its remote."
        };

        return new ProjectSyncResult(
            outcome,
            ProjectSyncBlocker.None,
            message,
            before,
            after,
            replaced,
            created,
            backups,
            openPullRequests,
            conflicts,
            activeBranches,
            activeRemoteBranches);
    }

    /// <summary>
    /// Pushes a local branch to <c>origin</c> without force. The local tip must still equal
    /// <paramref name="expectedCommitSha"/>, so a branch that moved after inspection is never
    /// published silently.
    /// </summary>
    public async Task<string> PushBranchAsync(
        Project project,
        string branch,
        string expectedCommitSha,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCommitSha);

        var repositoryPath = ResolveRepositoryPath(project);
        var tip = await ResolveRefShaAsync(repositoryPath, $"refs/heads/{branch}", cancellationToken);
        if (!string.Equals(tip, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorktreeException(
                WorktreeFailureReason.StaleCommit,
                $"The local branch '{branch}' is at '{tip ?? "(missing)"}', not the inspected commit '{expectedCommitSha}'.");
        }

        var push = await RunGitAsync(
            repositoryPath,
            ["push", "origin", $"refs/heads/{branch}:refs/heads/{branch}"],
            cancellationToken,
            TimeSpan.FromMinutes(5));

        if (!push.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"git push failed for '{branch}'",
                push);
        }

        return tip!;
    }

    /// <summary>
    /// Returns the tip of a remote branch on <c>origin</c>, or <see langword="null"/> when the
    /// branch is already gone. A network or credential failure is a typed command failure.
    /// </summary>
    public async Task<string?> ResolveRemoteBranchShaAsync(
        Project project,
        string branch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);

        var repositoryPath = ResolveRepositoryPath(project);
        var result = await RunGitAsync(
            repositoryPath,
            ["ls-remote", "--heads", "origin", $"refs/heads/{branch}"],
            cancellationToken,
            TimeSpan.FromMinutes(5));

        if (!result.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"Could not read remote branch '{branch}'",
                result);
        }

        var line = result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        return line?.Split('\t', 2)[0];
    }

    /// <summary>
    /// Creates a local <c>atrium-backup/*</c> branch at <paramref name="sourceRef"/> and returns its
    /// name. The backup is the restore point before a stale auto-sync branch is superseded.
    /// </summary>
    public async Task<string> CreateBackupBranchAsync(
        Project project,
        string sourceRef,
        string label,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRef);

        var repositoryPath = ResolveRepositoryPath(project);
        var normalizedLabel = string.IsNullOrWhiteSpace(label)
            ? "auto-sync"
            : label.Replace('/', '-').Trim('-');

        for (var attempt = 0; attempt < 100; attempt++)
        {
            var suffix = attempt == 0
                ? string.Empty
                : $"-{attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            var candidate = $"{BuildBackupBranchName(normalizedLabel)}{suffix}";
            var exists = await RunGitAsync(
                repositoryPath,
                ["show-ref", "--verify", "--quiet", $"refs/heads/{candidate}"],
                cancellationToken);
            if (exists.Succeeded)
            {
                continue;
            }

            var create = await RunGitAsync(
                repositoryPath,
                ["branch", candidate, sourceRef],
                cancellationToken);
            if (!create.Succeeded)
            {
                throw Failure(
                    WorktreeFailureReason.CommandFailed,
                    $"Could not create backup branch '{candidate}'",
                    create);
            }

            return candidate;
        }

        throw new WorktreeException(
            WorktreeFailureReason.CommandFailed,
            $"Could not create a unique backup branch for '{normalizedLabel}'.");
    }

    /// <summary>
    /// Deletes a remote branch on <c>origin</c> only after <paramref name="backupBranch"/> exists
    /// both locally and on the remote. It is the hard guard for "never delete without a backup".
    /// </summary>
    public async Task DeleteRemoteBranchAsync(
        Project project,
        string branch,
        string backupBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupBranch);

        var repositoryPath = ResolveRepositoryPath(project);
        var localBackup = await ResolveRefShaAsync(
            repositoryPath,
            $"refs/heads/{backupBranch}",
            cancellationToken);
        var remoteBackup = await ResolveRemoteBranchShaAsync(project, backupBranch, cancellationToken);
        if (localBackup is null || remoteBackup is null)
        {
            var missing = localBackup is null && remoteBackup is null
                ? "locally or on origin"
                : localBackup is null
                    ? "locally"
                    : "on origin";
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"Refusing to delete remote branch '{branch}': backup '{backupBranch}' is missing {missing}.");
        }

        var delete = await RunGitAsync(
            repositoryPath,
            ["push", "origin", "--delete", $"refs/heads/{branch}"],
            cancellationToken,
            TimeSpan.FromMinutes(5));

        if (!delete.Succeeded)
        {
            throw Failure(
                WorktreeFailureReason.CommandFailed,
                $"Could not delete remote branch '{branch}'",
                delete);
        }
    }

    private async Task<string?> ResolveDefaultRemoteAsync(
        string repositoryPath,
        string defaultBranch,
        CancellationToken cancellationToken)
    {
        var configured = await RunGitAsync(
            repositoryPath,
            ["config", "--get", $"branch.{defaultBranch}.remote"],
            cancellationToken);
        var remote = configured.Succeeded ? configured.StandardOutput.Trim() : string.Empty;

        if (!string.IsNullOrWhiteSpace(remote) &&
            !string.Equals(remote, ".", StringComparison.Ordinal))
        {
            return remote;
        }

        var remotes = await RunGitAsync(repositoryPath, ["remote"], cancellationToken);
        if (remotes.Succeeded &&
            remotes.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("origin", StringComparer.Ordinal))
        {
            return "origin";
        }

        return null;
    }

    /// <summary>
    /// Refreshes (and prunes) one remote so every later comparison uses the current remote default.
    /// The fetch is bounded like a push and never prompts for credentials.
    /// </summary>
    private async Task<RemoteFetchResult> FetchRemoteAsync(
        string repositoryPath,
        string remote,
        CancellationToken cancellationToken)
    {
        try
        {
            var fetch = await RunGitAsync(
                repositoryPath,
                ["fetch", "--prune", remote],
                cancellationToken,
                TimeSpan.FromMinutes(5));

            return fetch.Succeeded
                ? new RemoteFetchResult(true, null)
                : new RemoteFetchResult(
                    false,
                    string.IsNullOrWhiteSpace(fetch.StandardError)
                        ? fetch.StandardOutput.Trim()
                        : fetch.StandardError.Trim());
        }
        catch (WorktreeException ex)
        {
            return new RemoteFetchResult(false, ex.Message);
        }
    }

    private readonly record struct RemoteFetchResult(bool Succeeded, string? Detail);

    private async Task<UpstreamTracking?> ResolveUpstreamAsync(
        string repositoryPath,
        string defaultBranch,
        CancellationToken cancellationToken)
    {
        var configured = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}"],
            cancellationToken);

        if (configured.Succeeded &&
            !string.IsNullOrWhiteSpace(configured.StandardOutput) &&
            !string.Equals(configured.StandardOutput.Trim(), "@{upstream}", StringComparison.Ordinal))
        {
            var symbolic = configured.StandardOutput.Trim();
            var fullRef = "refs/remotes/" + symbolic;
            var sha = await ResolveRefShaAsync(repositoryPath, fullRef, cancellationToken);
            return new UpstreamTracking(fullRef, sha);
        }

        var remoteResult = await RunGitAsync(
            repositoryPath,
            ["config", "--get", $"branch.{defaultBranch}.remote"],
            cancellationToken);
        var remote = remoteResult.Succeeded ? remoteResult.StandardOutput.Trim() : string.Empty;

        if (!string.IsNullOrWhiteSpace(remote) &&
            !string.Equals(remote, ".", StringComparison.Ordinal))
        {
            var mergeResult = await RunGitAsync(
                repositoryPath,
                ["config", "--get", $"branch.{defaultBranch}.merge"],
                cancellationToken);
            var mergeRef = mergeResult.Succeeded ? mergeResult.StandardOutput.Trim() : string.Empty;
            var remoteBranch = mergeRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? mergeRef["refs/heads/".Length..]
                : defaultBranch;

            var fullRef = $"refs/remotes/{remote}/{remoteBranch}";
            var sha = await ResolveRefShaAsync(repositoryPath, fullRef, cancellationToken);
            return new UpstreamTracking(fullRef, sha);
        }

        var remotes = await RunGitAsync(repositoryPath, ["remote"], cancellationToken);
        if (remotes.Succeeded &&
            remotes.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("origin", StringComparer.Ordinal))
        {
            var fullRef = $"refs/remotes/origin/{defaultBranch}";
            var sha = await ResolveRefShaAsync(repositoryPath, fullRef, cancellationToken);
            return new UpstreamTracking(fullRef, sha);
        }

        return null;
    }

    private async Task<string?> ResolveRefShaAsync(
        string repositoryPath,
        string reference,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--verify", "--quiet", $"{reference}^{{commit}}"],
            cancellationToken);

        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    private static (int Ahead, int Behind) ParseLeftRightCounts(string output)
    {
        var parts = output
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts.Length >= 2 &&
               int.TryParse(parts[0], out var ahead) &&
               int.TryParse(parts[1], out var behind)
            ? (ahead, behind)
            : (0, 0);
    }

    private static string DisplayRemoteRef(string reference) =>
        reference.StartsWith("refs/remotes/", StringComparison.Ordinal)
            ? reference["refs/remotes/".Length..]
            : reference;

    private async Task<AutoSyncReplacement> ReplaceStaleAutoSyncBranchesAsync(
        string repositoryPath,
        string defaultBranch,
        ProjectCheckoutStatus checkout,
        CancellationToken cancellationToken)
    {
        var listed = await RunGitAsync(
            repositoryPath,
            ["branch", "--list", "chore/auto-sync-*", "--format=%(refname:short)"],
            cancellationToken);

        if (!listed.Succeeded)
        {
            return AutoSyncReplacement.Failed(
                "Could not list auto-sync branches: " + listed.StandardError.Trim());
        }

        var branches = listed.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var replaced = new List<string>();
        var created = new List<string>();
        var backups = new List<string>();
        var openPullRequests = new List<string>();
        var active = new List<string>();
        var activeRemote = new List<string>();
        var head = checkout.HeadSha;
        if (string.IsNullOrWhiteSpace(head))
        {
            return AutoSyncReplacement.Failed(
                "The default branch has no HEAD commit, so a fresh auto-sync branch cannot be created.");
        }

        var freshExists = false;
        foreach (var branch in branches)
        {
            if (string.Equals(branch, defaultBranch, StringComparison.Ordinal) ||
                string.Equals(branch, checkout.CurrentBranch, StringComparison.Ordinal))
            {
                continue;
            }

            var tip = await ResolveRefShaAsync(repositoryPath, $"refs/heads/{branch}", cancellationToken);
            if (string.Equals(tip, head, StringComparison.OrdinalIgnoreCase))
            {
                freshExists = true;
                active.Add(branch);
                continue;
            }

            // A local auto-sync branch with a remote-tracking counterpart was pushed, so an open
            // pull request may still point at it. Deleting the local branch does not close that PR.
            // Record the remote branch so the caller can name the blocker instead of claiming a
            // clean replacement while the forge is still dirty.
            var remotes = await FindRemoteCounterpartsAsync(repositoryPath, branch, cancellationToken);
            if (remotes is null)
            {
                return AutoSyncReplacement.Failed(
                    $"Could not inspect remote branches for stale auto-sync branch '{branch}'.",
                    replaced,
                    created,
                    backups);
            }

            foreach (var remote in remotes)
            {
                if (!openPullRequests.Contains(remote, StringComparer.Ordinal))
                {
                    openPullRequests.Add(remote);
                }
            }

            var backup = BuildBackupBranchName(branch);
            var backupResult = await RunGitAsync(
                repositoryPath,
                ["branch", backup, $"refs/heads/{branch}"],
                cancellationToken);
            if (!backupResult.Succeeded)
            {
                return AutoSyncReplacement.Failed(
                    $"Could not back up stale auto-sync branch '{branch}': {backupResult.StandardError.Trim()}",
                    replaced,
                    created,
                    backups);
            }

            backups.Add(backup);

            var delete = await RunGitAsync(
                repositoryPath,
                ["branch", "-D", branch],
                cancellationToken);
            if (!delete.Succeeded)
            {
                return AutoSyncReplacement.Failed(
                    $"Stale auto-sync branch '{branch}' was backed up as '{backup}' but could not be deleted: {delete.StandardError.Trim()}",
                    replaced,
                    created,
                    backups);
            }

            replaced.Add(branch);
        }

        // A stale auto-sync branch can also exist only on the remote: a previous sync already
        // deleted the local copy, but its pull request is still open. Look at every
        // origin/chore/auto-sync-* ref, not just the local branches, so the forge cannot keep a
        // stale PR open behind a "success". A remote branch at the current default head is the
        // active auto-sync branch and is not stale.
        var remoteAutoSync = await RunGitAsync(
            repositoryPath,
            ["branch", "--remotes", "--list", "*/chore/auto-sync-*", "--format=%(refname:short)"],
            cancellationToken);

        if (!remoteAutoSync.Succeeded)
        {
            return AutoSyncReplacement.Failed(
                "Could not list remote auto-sync branches: " + remoteAutoSync.StandardError.Trim(),
                replaced,
                created,
                backups);
        }

        foreach (var remote in remoteAutoSync.StandardOutput
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Distinct(StringComparer.Ordinal))
        {
            var remoteSha = await ResolveRefShaAsync(
                repositoryPath,
                $"refs/remotes/{remote}",
                cancellationToken);

            if (remoteSha is null)
            {
                continue;
            }

            if (string.Equals(remoteSha, head, StringComparison.OrdinalIgnoreCase))
            {
                // A remote branch already at the current default head is the active auto-sync
                // branch, not a stale one. Reuse it instead of creating a duplicate PR.
                if (!activeRemote.Contains(remote, StringComparer.Ordinal))
                {
                    activeRemote.Add(remote);
                }

                continue;
            }

            if (!openPullRequests.Contains(remote, StringComparer.Ordinal))
            {
                openPullRequests.Add(remote);
            }
        }

        // An open remote auto-sync branch means the forge still has a PR for it. Do not create a
        // second branch (and a second PR) until a human closes or supersedes the old one.
        if (openPullRequests.Count > 0)
        {
            return AutoSyncReplacement.BlockedByOpenPullRequests(
                replaced,
                backups,
                openPullRequests,
                active,
                activeRemote);
        }

        // The external sync needs a branch only when the local default is ahead of its remote.
        // With nothing ahead, removing the stale branch is the whole repair; an empty PR would
        // only be churn.
        if (checkout.Ahead > 0 && !freshExists)
        {
            var fresh = await BuildFreshAutoSyncBranchNameAsync(repositoryPath, cancellationToken);
            var create = await RunGitAsync(
                repositoryPath,
                ["branch", fresh, head],
                cancellationToken);
            if (!create.Succeeded)
            {
                return AutoSyncReplacement.Failed(
                    $"Could not create a fresh auto-sync branch from '{defaultBranch}': {create.StandardError.Trim()}",
                    replaced,
                    created,
                    backups);
            }

            created.Add(fresh);
            active.Add(fresh);
        }

        return AutoSyncReplacement.Success(replaced, created, backups, active, activeRemote);
    }

    /// <summary>
    /// Returns the remote-tracking branches that correspond to <paramref name="branch"/>, or
    /// <see langword="null"/> when the remote refs could not be listed. A non-empty result means the
    /// local branch was pushed and may still have an open pull request.
    /// </summary>
    private async Task<IReadOnlyList<string>?> FindRemoteCounterpartsAsync(
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken)
    {
        var listed = await RunGitAsync(
            repositoryPath,
            ["branch", "--remotes", "--list", $"*/{branch}", "--format=%(refname:short)"],
            cancellationToken);

        if (!listed.Succeeded)
        {
            return null;
        }

        return listed.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string BuildBackupBranchName(string branch)
    {
        var leaf = branch.Replace('/', '-');
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        return $"atrium-backup/{leaf}-{timestamp}";
    }

    private async Task<string> BuildFreshAutoSyncBranchNameAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var candidate = $"chore/auto-sync-{stamp}";
        var suffix = 1;

        while (true)
        {
            var exists = await RunGitAsync(
                repositoryPath,
                ["show-ref", "--verify", "--quiet", $"refs/heads/{candidate}"],
                cancellationToken);

            if (!exists.Succeeded)
            {
                return candidate;
            }

            suffix++;
            candidate = $"chore/auto-sync-{stamp}-{suffix}";
        }
    }

    private async Task<List<string>> ReadConflictPathsAsync(string repositoryPath)
    {
        var unmerged = await RunGitAsync(
            repositoryPath,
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

    private static bool TryGetTaskIdFromBranch(string? branch, out Guid taskId)
    {
        taskId = default;
        if (string.IsNullOrWhiteSpace(branch))
        {
            return false;
        }

        var trimmed = branch.Trim();
        if (!trimmed.StartsWith(BranchPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var key = trimmed[BranchPrefix.Length..];
        return key.Length > 0 && Guid.TryParse(key, out taskId);
    }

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

        var baseRef = await ResolveBaseRefAsync(
            repositoryPath,
            project.DefaultBranch,
            task.BaseBranch,
            task.BaseCommit,
            cancellationToken);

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

    /// <summary>
    /// Moves an orphaned directory out of the deterministic worktree path next to where it was,
    /// preserving whatever files it held for inspection. The task branch is untouched.
    /// </summary>
    private static string QuarantineOrphanDirectory(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Could not resolve the parent directory of orphan worktree path '{path}'.");
        }

        var name = Path.GetFileName(trimmed);
        var orphanPath = Path.Combine(
            parent,
            $"{name}.orphan-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}");

        try
        {
            Directory.Move(trimmed, orphanPath);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidWorktreeRoot,
                $"Could not move orphan worktree directory '{path}' aside before recreating the worktree.",
                innerException: ex);
        }

        return orphanPath;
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
        string? taskBaseBranch,
        string? taskBaseCommit,
        CancellationToken cancellationToken)
    {
        // An implementation task created from an approved design starts from the frozen design
        // commit. The commit is authoritative; the branch is the human-readable fallback.
        var approvedCommit = taskBaseCommit?.Trim();
        if (!string.IsNullOrWhiteSpace(approvedCommit))
        {
            if (await RefExistsAsync(repositoryPath, approvedCommit, cancellationToken))
            {
                return new BaseRefSelection(approvedCommit, approvedCommit);
            }

            var commit = await RunGitAsync(
                repositoryPath,
                ["rev-parse", "--verify", $"{approvedCommit}^{{commit}}"],
                cancellationToken);

            if (commit.Succeeded)
            {
                return new BaseRefSelection(approvedCommit, approvedCommit);
            }

            throw Failure(
                WorktreeFailureReason.BaseRefNotFound,
                $"The approved design commit '{approvedCommit}' was not found in '{repositoryPath}'",
                commit);
        }

        var approvedBranch = taskBaseBranch?.Trim();
        if (!string.IsNullOrWhiteSpace(approvedBranch))
        {
            var localBranchRef = $"refs/heads/{approvedBranch}";
            if (await RefExistsAsync(repositoryPath, localBranchRef, cancellationToken))
            {
                return new BaseRefSelection(approvedBranch, localBranchRef);
            }

            var branchVerify = await RunGitAsync(
                repositoryPath,
                ["rev-parse", "--verify", $"{approvedBranch}^{{commit}}"],
                cancellationToken);

            if (branchVerify.Succeeded)
            {
                return new BaseRefSelection(approvedBranch, approvedBranch);
            }

            throw Failure(
                WorktreeFailureReason.BaseRefNotFound,
                $"The approved design branch '{approvedBranch}' was not found in '{repositoryPath}'",
                branchVerify);
        }

        if (string.IsNullOrWhiteSpace(defaultBranch))
        {
            throw new WorktreeException(
                WorktreeFailureReason.InvalidRepository,
                "Project.DefaultBranch is required.");
        }

        var branchName = defaultBranch.Trim();

        // The project checkout is the integration target: the reviewer merges into this local
        // default branch. Basing the run on origin instead would make every run start behind the
        // tree it is merged into, so once the checkout is ahead of its remote each review would
        // integrate a diverged tree and fail. The auto-sync/watchdog moves origin forward; the
        // branch base always follows the local integration branch.
        var localRef = $"refs/heads/{branchName}";
        if (await RefExistsAsync(repositoryPath, localRef, cancellationToken))
        {
            return new BaseRefSelection(branchName, localRef);
        }

        var remoteRef = $"refs/remotes/origin/{branchName}";
        if (await RefExistsAsync(repositoryPath, remoteRef, cancellationToken))
        {
            return new BaseRefSelection("origin/" + branchName, remoteRef);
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

    private readonly record struct UpstreamTracking(string Ref, string? Sha);

    private sealed record AutoSyncReplacement(
        bool Succeeded,
        string? Error,
        IReadOnlyList<string> Replaced,
        IReadOnlyList<string> Created,
        IReadOnlyList<string> Backups,
        IReadOnlyList<string> OpenPullRequests,
        IReadOnlyList<string> Active,
        IReadOnlyList<string> ActiveRemote)
    {
        public static AutoSyncReplacement Success(
            List<string> replaced,
            List<string> created,
            List<string> backups,
            List<string> active,
            List<string> activeRemote) =>
            new(true, null, replaced, created, backups, [], active, activeRemote);

        public static AutoSyncReplacement Failed(
            string error,
            List<string>? replaced = null,
            List<string>? created = null,
            List<string>? backups = null) =>
            new(false, error, replaced ?? [], created ?? [], backups ?? [], [], [], []);

        public static AutoSyncReplacement BlockedByOpenPullRequests(
            List<string> replaced,
            List<string> backups,
            List<string> openPullRequests,
            List<string> active,
            List<string> activeRemote) =>
            new(
                false,
                "A stale auto-sync branch still exists on the remote, so its pull request may still be open.",
                replaced,
                [],
                backups,
                openPullRequests,
                active,
                activeRemote);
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

    private sealed record RegisteredWorktree(
        string? Path,
        string? BranchRef,
        bool Locked,
        string? LockReason);
}
