using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Worktrees;

public sealed class GitWorktreeServiceTests
{
    [Fact]
    public async Task Create_UsesTaskBranchAndDefaultWorktreeRoot()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        var handle = await service.CreateAsync(project, task);

        var expectedPath = ExpectedWorktreePath(repo, task);
        AssertPathEqual(expectedPath, handle.Path);
        Assert.Equal("atrium/" + task.Id.ToString("N"), handle.Branch);
        Assert.Equal(ToyRepoFixture.BaseBranch, handle.BaseRef);
        Assert.True(Directory.Exists(handle.Path));

        var branch = Git(repo, handle.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(branch.Succeeded, branch.ToString());
        Assert.Equal(handle.Branch, branch.StandardOutput.Trim());

        var baseSha = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch);
        var headSha = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(baseSha.Succeeded, baseSha.ToString());
        Assert.True(headSha.Succeeded, headSha.ToString());
        Assert.Equal(baseSha.StandardOutput.Trim(), headSha.StandardOutput.Trim());

        var status = Git(repo, handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
    }

    [Fact]
    public async Task Create_DefaultRoot_IsSelfIgnoringAndKeepsTheMainCheckoutClean()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        var handle = await service.CreateAsync(project, task);

        var ignoreFile = Path.Combine(repo.Path, ".atrium", ".gitignore");
        Assert.Equal("*\n", await File.ReadAllTextAsync(ignoreFile));
        AssertMainCheckoutClean(repo);

        await service.RemoveAsync(handle, force: false);

        Assert.True(File.Exists(ignoreFile));
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Create_DefaultRoot_DoesNotOverwriteAnExistingIgnoreFile()
    {
        using var repo = new ToyRepoFixture();
        var atriumDirectory = Path.Combine(repo.Path, ".atrium");
        Directory.CreateDirectory(atriumDirectory);
        var ignoreFile = Path.Combine(atriumDirectory, ".gitignore");
        const string content = "*\n# keep this line\n";
        await File.WriteAllTextAsync(ignoreFile, content);
        var project = CreateProject(repo);
        var task = CreateTask(project);

        await CreateService().CreateAsync(project, task);

        Assert.Equal(content, await File.ReadAllTextAsync(ignoreFile));
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Create_WhenTheWorktreeAlreadyExists_FailsTypedWithGitStderr()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        await service.CreateAsync(project, task);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.DuplicatePath, exception.Reason);
        Assert.False(string.IsNullOrWhiteSpace(exception.GitStderr));
        Assert.Contains("already exists", exception.GitStderr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Directory.GetDirectories(Path.Combine(repo.Path, ".atrium", "worktrees")));
    }

    [Fact]
    public async Task Create_WhenTheBranchAlreadyExists_FailsTypedWithGitStderr()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var branch = "atrium/" + task.Id.ToString("N");
        var createBranch = repo.RunGit("branch", branch, ToyRepoFixture.BaseBranch);
        Assert.True(createBranch.Succeeded, createBranch.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.DuplicateBranch, exception.Reason);
        Assert.False(string.IsNullOrWhiteSpace(exception.GitStderr));
        Assert.Contains("already exists", exception.GitStderr, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(ExpectedWorktreePath(repo, task)));
    }

    [Fact]
    public async Task Create_WhenThePathIsAnEmptyDirectory_RejectsInsteadOfReusingIt()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var path = ExpectedWorktreePath(repo, task);
        Directory.CreateDirectory(path);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.DuplicatePath, exception.Reason);
        Assert.Empty(Directory.EnumerateFileSystemEntries(path));
    }

    [Fact]
    public async Task Create_WhenAFileOccupiesTheWorktreePath_FailsTyped()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var path = ExpectedWorktreePath(repo, task);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not a worktree\n");

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.DuplicatePath, exception.Reason);
        Assert.False(string.IsNullOrWhiteSpace(exception.GitStderr));
        Assert.Equal("not a worktree\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task IsDirty_TracksWorkingTreeChanges()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        Assert.False(await service.IsDirtyAsync(handle));

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "untracked.txt"), "dirty\n");
        Assert.True(await service.IsDirtyAsync(handle));

        await service.CommitAllAsync(handle, "feat: add untracked file");
        Assert.False(await service.IsDirtyAsync(handle));
    }

    [Fact]
    public async Task CommitAll_StagesEverythingReturnsShaAndLeavesCleanStatus()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        var sourceDirectory = Path.Combine(handle.Path, "src");
        Directory.CreateDirectory(sourceDirectory);
        await File.WriteAllTextAsync(Path.Combine(sourceDirectory, "app.txt"), "hello\n");
        await File.AppendAllTextAsync(Path.Combine(handle.Path, "README.md"), "more\n");

        var sha = await service.CommitAllAsync(handle, "feat: add app file");

        AssertCommitSha(sha);

        var head = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());

        var subject = Git(repo, handle.Path, "log", "-1", "--pretty=%s");
        Assert.True(subject.Succeeded, subject.ToString());
        Assert.Equal("feat: add app file", subject.StandardOutput.Trim());

        var status = Git(repo, handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.CommitAllAsync(handle, "chore: nothing changed"));
        Assert.Equal(WorktreeFailureReason.NothingToCommit, exception.Reason);
    }

    [Fact]
    public async Task CommitAll_WithASha256Repository_Returns64CharacterSha()
    {
        using var repo = new ToyRepoFixture(objectFormat: "sha256");
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "sha256.txt"), "sha256\n");
        var sha = await service.CommitAllAsync(handle, "feat: commit in a sha256 repository");

        Assert.Matches("^[0-9a-f]{64}$", sha);
        var head = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());
    }

    [Fact]
    public async Task DiffStat_StagesUntrackedFilesAndReportsThem()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "untracked.txt"), "new\n");

        var diff = await service.DiffStatAsync(handle);

        Assert.Contains("untracked.txt", diff, StringComparison.Ordinal);
        Assert.Contains("1 file changed", diff, StringComparison.Ordinal);

        var status = Git(repo, handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Contains("untracked.txt", status.StandardOutput);
        Assert.StartsWith("A", status.StandardOutput.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiffStat_IncludesStagedChanges()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "staged.txt"), "staged\n");
        var add = Git(repo, handle.Path, "add", "staged.txt");
        Assert.True(add.Succeeded, add.ToString());

        var diff = await service.DiffStatAsync(handle);

        Assert.Contains("staged.txt", diff, StringComparison.Ordinal);
        Assert.Contains("1 file changed", diff, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiffStat_IsEmptyAfterCommit()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "committed.txt"), "committed\n");
        AssertCommitSha(await service.CommitAllAsync(handle, "feat: commit before diff"));

        Assert.Equal(string.Empty, await service.DiffStatAsync(handle));
    }

    [Fact]
    public async Task Retry_ReusesTheKeptWorktreeAndBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var first = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(first.Path, "retry.txt"), "retry work\n");

        // The supervisor persists Run.WorktreePath/BranchName and rebuilds the handle on retry.
        var retry = new WorktreeHandle(first.Path, first.Branch, first.BaseRef);
        Assert.True(await service.IsDirtyAsync(retry));

        var sha = await service.CommitAllAsync(retry, "fix: retry work");
        AssertCommitSha(sha);

        var branch = Git(repo, first.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(branch.Succeeded, branch.ToString());
        Assert.Equal(first.Branch, branch.StandardOutput.Trim());

        var duplicate = await Assert.ThrowsAsync<WorktreeException>(
            () => service.CreateAsync(project, task));
        Assert.Equal(WorktreeFailureReason.DuplicatePath, duplicate.Reason);
    }

    [Fact]
    public async Task Remove_DeletesTheWorktreeAndKeepsTheBranchTip()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "work.txt"), "work\n");
        var sha = await service.CommitAllAsync(handle, "feat: work");

        await service.RemoveAsync(handle, force: false);

        Assert.False(Directory.Exists(handle.Path));

        var tip = repo.RunGit("rev-parse", $"refs/heads/{handle.Branch}");
        Assert.True(tip.Succeeded, tip.ToString());
        Assert.Equal(sha, tip.StandardOutput.Trim());

        var list = repo.RunGit("worktree", "list", "--porcelain");
        Assert.DoesNotContain(
            handle.Path.Replace('\\', '/'),
            list.StandardOutput,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Remove_RefusesADirtyWorktreeWithoutForceAndRemovesItWithForce()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "dirty.txt"), "dirty\n");

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.RemoveAsync(handle, force: false));

        Assert.Equal(WorktreeFailureReason.DirtyWorktree, exception.Reason);
        Assert.True(Directory.Exists(handle.Path));

        await service.RemoveAsync(handle, force: true);

        Assert.False(Directory.Exists(handle.Path));
        var branch = repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Remove_LockedWorktreeReportsCommandFailedWithGitStderr()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        var lockResult = repo.RunGit("worktree", "lock", handle.Path, "--reason", "test lock");
        Assert.True(lockResult.Succeeded, lockResult.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.RemoveAsync(handle, force: false));

        Assert.Equal(WorktreeFailureReason.CommandFailed, exception.Reason);
        Assert.Contains("locked", exception.GitStderr, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(handle.Path));
    }

    [Fact]
    public async Task Remove_UnlocksOwnStaleActiveTaskLockBeforeRemovalAndKeepsBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "kept.txt"), "kept\n");
        var sha = await service.CommitAllAsync(handle, "feat: keep committed work");
        var locked = repo.RunGit(
            "worktree",
            "lock",
            handle.Path,
            "--reason",
            WorktreeLockReason.ActiveTask(task.Id));
        Assert.True(locked.Succeeded, locked.ToString());

        await service.RemoveAsync(handle, force: true);

        Assert.False(Directory.Exists(handle.Path));
        var tip = repo.RunGit("rev-parse", $"refs/heads/{handle.Branch}");
        Assert.True(tip.Succeeded, tip.ToString());
        Assert.Equal(sha, tip.StandardOutput.Trim());
        var kept = repo.RunGit("show", $"{handle.Branch}:kept.txt");
        Assert.True(kept.Succeeded, kept.ToString());
        Assert.Equal("kept\n", kept.StandardOutput);
        Assert.DoesNotContain("locked", repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
    }

    [Fact]
    public async Task Remove_NeverUnlocksOrRemovesAnotherActiveTasksWorktree()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        var otherTaskId = Guid.NewGuid();
        var reason = WorktreeLockReason.ActiveTask(otherTaskId);
        var locked = repo.RunGit("worktree", "lock", handle.Path, "--reason", reason);
        Assert.True(locked.Succeeded, locked.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.RemoveAsync(handle, force: true));

        Assert.Equal(WorktreeFailureReason.LockedWorktree, exception.Reason);
        Assert.True(Directory.Exists(handle.Path));
        Assert.Contains(reason, repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
    }

    [Fact]
    public async Task Remove_WhenDirtyWithOwnStaleLock_StillReleasesTheLock()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "dirty.txt"), "dirty\n");
        var locked = repo.RunGit(
            "worktree",
            "lock",
            handle.Path,
            "--reason",
            WorktreeLockReason.ActiveTask(task.Id));
        Assert.True(locked.Succeeded, locked.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.RemoveAsync(handle, force: false));

        Assert.Equal(WorktreeFailureReason.DirtyWorktree, exception.Reason);
        Assert.DoesNotContain("locked", repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
    }

    [Fact]
    public async Task WorktreeLockReason_ReadsOnlyActiveTaskReasons()
    {
        var taskId = Guid.NewGuid();
        var reason = WorktreeLockReason.ActiveTask(taskId);

        Assert.True(WorktreeLockReason.TryReadActiveTaskId(reason, out var owner));
        Assert.Equal(taskId, owner);
        Assert.True(WorktreeLockReason.IsActiveTaskFor(reason, taskId));
        Assert.True(WorktreeLockReason.IsActiveTaskFor("ACTIVE TASK " + taskId.ToString("N"), taskId));
        Assert.False(WorktreeLockReason.IsActiveTaskFor(reason, Guid.NewGuid()));
        Assert.False(WorktreeLockReason.TryReadActiveTaskId("test lock", out _));
        Assert.False(WorktreeLockReason.TryReadActiveTaskId("active task not-a-guid", out _));
        Assert.False(WorktreeLockReason.TryReadActiveTaskId(null, out _));
    }

    [Fact]
    public async Task Create_WithAnInvalidRepositoryPath_FailsTyped()
    {
        var invalidPath = CreateInvalidRepositoryPath();

        try
        {
            var project = CreateProjectForPath(invalidPath);
            var task = CreateTask(project);

            var exception = await Assert.ThrowsAsync<WorktreeException>(
                () => CreateService().CreateAsync(project, task));

            Assert.Equal(WorktreeFailureReason.InvalidRepository, exception.Reason);
            Assert.Contains(
                "not a git repository",
                exception.GitStderr,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(invalidPath, recursive: true);
        }
    }

    [Fact]
    public async Task Create_WithAnInvalidRepositoryPath_UsesEnglishStderrUnderADifferentLocale()
    {
        var invalidPath = CreateInvalidRepositoryPath();
        var previousLcAll = Environment.GetEnvironmentVariable("LC_ALL");
        var previousLang = Environment.GetEnvironmentVariable("LANG");

        try
        {
            Environment.SetEnvironmentVariable("LC_ALL", "cs_CZ.UTF-8");
            Environment.SetEnvironmentVariable("LANG", "cs_CZ.UTF-8");

            var project = CreateProjectForPath(invalidPath);
            var task = CreateTask(project);

            var exception = await Assert.ThrowsAsync<WorktreeException>(
                () => CreateService().CreateAsync(project, task));

            Assert.Equal(WorktreeFailureReason.InvalidRepository, exception.Reason);
            Assert.Contains(
                "not a git repository",
                exception.GitStderr,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LC_ALL", previousLcAll);
            Environment.SetEnvironmentVariable("LANG", previousLang);
            Directory.Delete(invalidPath, recursive: true);
        }
    }

    [Fact]
    public async Task Create_WithAnInvalidWorktreeRootPath_FailsTyped()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        project.WorktreeRoot = "bad\0root";
        var task = CreateTask(project);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.InvalidWorktreeRoot, exception.Reason);
    }

    [Fact]
    public async Task Create_WithAWorktreeRootInsideDotGit_FailsTyped()
    {
        using var repo = new ToyRepoFixture();
        var root = Path.Combine(repo.Path, ".git", "atrium-worktrees");
        var project = CreateProject(repo, root);
        var task = CreateTask(project);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.InvalidWorktreeRoot, exception.Reason);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Create_WithARelativeWorktreeRoot_ResolvesUnderTheRepository()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo, Path.Combine("custom-root", "worktrees"));
        var task = CreateTask(project);

        var handle = await CreateService().CreateAsync(project, task);

        var expected = Path.GetFullPath(
            Path.Combine(repo.Path, "custom-root", "worktrees", task.Id.ToString("N")));
        AssertPathEqual(expected, handle.Path);
        Assert.True(Directory.Exists(handle.Path));
    }

    [Fact]
    public async Task Create_WithSpacesInTheWorktreeRoot_WorksAndRemoves()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo, Path.Combine(repo.Path, "worktrees with spaces"));
        var task = CreateTask(project);
        var service = CreateService();

        var handle = await service.CreateAsync(project, task);

        Assert.Contains("worktrees with spaces", handle.Path, StringComparison.Ordinal);
        Assert.True(Directory.Exists(handle.Path));

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "file with spaces.txt"), "ok\n");
        var sha = await service.CommitAllAsync(handle, "feat: write into a path with spaces");
        AssertCommitSha(sha);

        var head = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());

        await service.RemoveAsync(handle, force: false);

        Assert.False(Directory.Exists(handle.Path));
        var tip = repo.RunGit("rev-parse", $"refs/heads/{handle.Branch}");
        Assert.True(tip.Succeeded, tip.ToString());
        Assert.Equal(sha, tip.StandardOutput.Trim());
    }

    [Fact]
    public async Task Create_PrefersTheLocalIntegrationDefaultWhenOriginExists()
    {
        using var repo = new ToyRepoFixture();
        var remote = repo.RunGit(
            "remote",
            "add",
            "origin",
            repo.Path.Replace('\\', '/'));
        Assert.True(remote.Succeeded, remote.ToString());
        var fetch = repo.RunGit("fetch", "origin");
        Assert.True(fetch.Succeeded, fetch.ToString());

        var project = CreateProject(repo);
        var task = CreateTask(project);

        var handle = await CreateService().CreateAsync(project, task);

        Assert.Equal(ToyRepoFixture.BaseBranch, handle.BaseRef);
        Assert.False(handle.BaseRef.StartsWith("origin/", StringComparison.Ordinal));

        var localSha = repo.RunGit("rev-parse", $"refs/heads/{ToyRepoFixture.BaseBranch}");
        var headSha = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(localSha.Succeeded, localSha.ToString());
        Assert.True(headSha.Succeeded, headSha.ToString());
        Assert.Equal(localSha.StandardOutput.Trim(), headSha.StandardOutput.Trim());
    }

    [Fact]
    public async Task Create_WithAMissingBaseRef_FailsTyped()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        project.DefaultBranch = "missing-branch";
        var task = CreateTask(project);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().CreateAsync(project, task));

        Assert.Equal(WorktreeFailureReason.BaseRefNotFound, exception.Reason);
        Assert.False(string.IsNullOrWhiteSpace(exception.GitStderr));
        Assert.False(Directory.Exists(ExpectedWorktreePath(repo, task)));
    }

    [Fact]
    public async Task Ensure_AdoptsAnExistingWorktreeOnTheTaskBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        Assert.True(Directory.Exists(ensured.Handle.Path));
    }

    [Fact]
    public async Task Ensure_ReusedWorktree_MergesTheLatestDefaultBranchIntoTheTaskBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        repo.WriteFile("platform-fix.txt", "new platform/test fix\n");
        Assert.True(repo.Commit("feat: platform change").Succeeded);
        var latestBase = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim();

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        var ancestor = Git(repo, ensured.Handle.Path, "merge-base", "--is-ancestor", latestBase, "HEAD");
        Assert.True(ancestor.Succeeded, ancestor.ToString());
        Assert.True(File.Exists(Path.Combine(ensured.Handle.Path, "platform-fix.txt")));
        var status = Git(repo, ensured.Handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
    }

    [Fact]
    public async Task Ensure_ReusedWorktree_ConflictLeavesTheTaskBranchCleanWithoutPartialMerge()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(created.Path, "shared.txt"), "task version\n");
        var taskCommitSha = await service.CommitAllAsync(created, "feat: task change");
        repo.WriteFile("shared.txt", "platform version\n");
        Assert.True(repo.Commit("feat: conflicting platform change").Succeeded);

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        var head = Git(repo, ensured.Handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(taskCommitSha, head.StandardOutput.Trim());
        var mergeHead = Git(repo, ensured.Handle.Path, "rev-parse", "--verify", "--quiet", "MERGE_HEAD");
        Assert.False(mergeHead.Succeeded);
        var status = Git(repo, ensured.Handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
        Assert.Equal("task version\n", await File.ReadAllTextAsync(Path.Combine(ensured.Handle.Path, "shared.txt")));
    }

    [Fact]
    public async Task Ensure_RecreatesTheWorktreeFromAKeptBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        await service.RemoveAsync(created, force: false);

        Assert.False(Directory.Exists(created.Path));
        Directory.CreateDirectory(created.Path);
        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{created.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        Assert.True(Directory.Exists(ensured.Handle.Path));

        var head = Git(repo, ensured.Handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(branch.StandardOutput.Trim(), head.StandardOutput.Trim());
    }

    [Fact]
    public async Task Ensure_RecoversAnOrphanDirectoryAndKeepsTheTaskBranchCommits()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(
            Path.Combine(created.Path, "branch-work.txt"),
            "commits that must survive recovery\n");
        var commit = await service.CommitAllAsync(created, "feat: preserve branch commits");

        // Break the linked worktree's git metadata while leaving the directory, its files and
        // the task branch (with the commit above) in the repository. Every retry used to fail
        // with InvalidRepository on this existing directory.
        var adminRoot = Path.Combine(repo.Path, ".git", "worktrees");
        if (Directory.Exists(adminRoot))
        {
            Directory.Delete(adminRoot, recursive: true);
        }

        Assert.True(File.Exists(Path.Combine(created.Path, ".git")), "The broken .git link should remain.");
        await File.WriteAllTextAsync(Path.Combine(created.Path, "orphan-leftover.txt"), "orphan\n");

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        Assert.True(Directory.Exists(ensured.Handle.Path));

        var topLevel = Git(repo, ensured.Handle.Path, "rev-parse", "--show-toplevel");
        Assert.True(topLevel.Succeeded, topLevel.ToString());
        Assert.True(
            WorktreePathComparer.AreEquivalent(topLevel.StandardOutput.Trim(), ensured.Handle.Path),
            $"Expected a linked worktree rooted at '{ensured.Handle.Path}', got '{topLevel.StandardOutput.Trim()}'.");

        var branch = Git(repo, ensured.Handle.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(branch.Succeeded, branch.ToString());
        Assert.Equal(created.Branch, branch.StandardOutput.Trim());

        var head = Git(repo, ensured.Handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(commit, head.StandardOutput.Trim());

        var branchTip = repo.RunGit("rev-parse", $"refs/heads/{created.Branch}");
        Assert.True(branchTip.Succeeded, branchTip.ToString());
        Assert.Equal(commit, branchTip.StandardOutput.Trim());

        var preserved = repo.RunGit("show", $"{created.Branch}:branch-work.txt");
        Assert.True(preserved.Succeeded, preserved.ToString());
        Assert.Equal("commits that must survive recovery\n", preserved.StandardOutput);

        var status = Git(repo, ensured.Handle.Path, "status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(ensured.Handle.Path, "orphan-leftover.txt")));
    }

    [Fact]
    public async Task Ensure_RepairsACleanWorktreeLeftOnAnotherBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        var other = Git(repo, created.Path, "checkout", "-b", "chore/wrong-branch", ToyRepoFixture.BaseBranch);
        Assert.True(other.Succeeded, other.ToString());
        var wrong = Git(repo, created.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.Equal("chore/wrong-branch", wrong.StandardOutput.Trim());

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        var repaired = Git(repo, created.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(repaired.Succeeded, repaired.ToString());
        Assert.Equal(created.Branch, repaired.StandardOutput.Trim());
    }

    [Fact]
    public async Task Ensure_RecoversADirtyWorktreeOnAnotherBranchAndKeepsTheOldBranchForAudit()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        var other = Git(repo, created.Path, "checkout", "-b", "chore/wrong-dirty", ToyRepoFixture.BaseBranch);
        Assert.True(other.Succeeded, other.ToString());
        await File.WriteAllTextAsync(Path.Combine(created.Path, "committed-on-other.txt"), "committed\n");
        var otherTip = await service.CommitAllAsync(
            new WorktreeHandle(created.Path, "chore/wrong-dirty", ToyRepoFixture.BaseBranch),
            "chore: work on the other branch");
        await File.WriteAllTextAsync(Path.Combine(created.Path, "uncommitted.txt"), "keep me\n");

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        var current = Git(repo, created.Path, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(current.Succeeded, current.ToString());
        Assert.Equal(created.Branch, current.StandardOutput.Trim());

        // The other branch is never deleted: its committed and uncommitted work are both kept on
        // the branch for a human to inspect after the task path has moved back to the task branch.
        var otherHead = repo.RunGit("rev-parse", "refs/heads/chore/wrong-dirty");
        Assert.True(otherHead.Succeeded, otherHead.ToString());
        Assert.NotEqual(otherTip, otherHead.StandardOutput.Trim());
        var committed = repo.RunGit("show", "chore/wrong-dirty:committed-on-other.txt");
        Assert.True(committed.Succeeded, committed.ToString());
        Assert.Equal("committed\n", committed.StandardOutput);
        var uncommitted = repo.RunGit("show", "chore/wrong-dirty:uncommitted.txt");
        Assert.True(uncommitted.Succeeded, uncommitted.ToString());
        Assert.Equal("keep me\n", uncommitted.StandardOutput);
    }

    [Fact]
    public async Task Ensure_RecreatesTheTaskBranchWhenHeadNoLongerContainsTheReviewedCommit()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);
        var baseSha = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim();

        await File.WriteAllTextAsync(Path.Combine(created.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(created, "feat: reviewed work");

        // Simulate a checkout that was moved away from the reviewed history instead of on top of
        // it. The reviewed commit is no longer an ancestor of HEAD.
        var reset = Git(repo, created.Path, "reset", "--hard", baseSha);
        Assert.True(reset.Succeeded, reset.ToString());
        await File.WriteAllTextAsync(Path.Combine(created.Path, "unrelated.txt"), "unrelated\n");
        var unrelated = await service.CommitAllAsync(created, "chore: unrelated branch move");

        var ensured = await service.EnsureWithResultAsync(
            project,
            task,
            expectedCommitSha: reviewed);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        Assert.Equal(created.Branch, ensured.Handle.Branch);
        var head = Git(repo, created.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(baseSha, head.StandardOutput.Trim());

        var auditBranches = repo.RunGit(
            "for-each-ref",
            "--format=%(refname:short)",
            "refs/heads/atrium-audit/");
        Assert.True(auditBranches.Succeeded, auditBranches.ToString());
        var audit = auditBranches.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Single();
        var auditHead = repo.RunGit("rev-parse", audit);
        Assert.True(auditHead.Succeeded, auditHead.ToString());
        Assert.Equal(unrelated, auditHead.StandardOutput.Trim());
        var kept = repo.RunGit("show", $"{audit}:unrelated.txt");
        Assert.True(kept.Succeeded, kept.ToString());
        Assert.Equal("unrelated\n", kept.StandardOutput);
    }

    [Fact]
    public async Task Ensure_AdoptsAWorktreeWhoseHeadContainsTheReviewedCommit()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        await File.WriteAllTextAsync(Path.Combine(created.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(created, "feat: reviewed work");
        await File.WriteAllTextAsync(Path.Combine(created.Path, "integration.txt"), "integration\n");
        var integration = await service.CommitAllAsync(created, "chore: integrate dev for review");

        var ensured = await service.EnsureWithResultAsync(
            project,
            task,
            expectedCommitSha: reviewed);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        var head = Git(repo, created.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(integration, head.StandardOutput.Trim());
    }

    [Fact]
    public async Task Ensure_AdoptsAWorktreeFromAnOldWorktreeRoot()
    {
        using var repo = new ToyRepoFixture();
        var oldRoot = Path.Combine(repo.Path, "old-worktrees");
        var project = CreateProject(repo, oldRoot);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        project.WorktreeRoot = Path.Combine(repo.Path, "new-worktrees");

        var ensured = await service.EnsureAsync(project, task);

        AssertPathEqual(created.Path, ensured.Path);
        Assert.True(Directory.Exists(ensured.Path));
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "new-worktrees")));
    }

    [Fact]
    public async Task Ensure_PrunesAStaleRegistrationAndRecreatesAtTheNewRoot()
    {
        using var repo = new ToyRepoFixture();
        var oldRoot = Path.Combine(repo.Path, "old-worktrees");
        var project = CreateProject(repo, oldRoot);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        Directory.Delete(created.Path, recursive: true);
        project.WorktreeRoot = Path.Combine(repo.Path, "new-worktrees");

        var ensured = await service.EnsureAsync(project, task);

        Assert.NotEqual(created.Path, ensured.Path);
        Assert.StartsWith(Path.Combine(repo.Path, "new-worktrees"), ensured.Path);
        Assert.True(Directory.Exists(ensured.Path));

        var list = repo.RunGit("worktree", "list", "--porcelain");
        Assert.True(list.Succeeded, list.ToString());
        Assert.DoesNotContain(created.Path, list.StandardOutput);
    }

    [Fact]
    public async Task Ensure_NeverAdoptsTheMainCheckoutOnTheTaskBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var branch = "atrium/" + task.Id.ToString("N");
        var checkout = repo.RunGit("checkout", "-b", branch);
        Assert.True(checkout.Succeeded, checkout.ToString());
        var before = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().EnsureAsync(project, task));

        var currentBranch = repo.RunGit("rev-parse", "--abbrev-ref", "HEAD");
        Assert.Equal(branch, currentBranch.StandardOutput.Trim());
        Assert.Equal(before, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.False(Directory.Exists(ExpectedWorktreePath(repo, task)));
    }

    [Fact]
    public async Task Ensure_ReportsLockedStaleRegistrationAsActionableFailure()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);

        var locked = repo.RunGit("worktree", "lock", created.Path);
        Assert.True(locked.Succeeded, locked.ToString());
        Directory.Delete(created.Path, recursive: true);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.EnsureAsync(project, task));

        Assert.Equal(WorktreeFailureReason.LockedWorktree, exception.Reason);
        Assert.Contains("unlock", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ensure_UnlocksOwnStaleLockOnMissingRegistrationAndRecreatesFromKeptBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(created.Path, "kept.txt"), "kept\n");
        var sha = await service.CommitAllAsync(created, "feat: keep committed work");
        var locked = repo.RunGit(
            "worktree",
            "lock",
            created.Path,
            "--reason",
            WorktreeLockReason.ActiveTask(task.Id));
        Assert.True(locked.Succeeded, locked.ToString());
        Directory.Delete(created.Path, recursive: true);

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Recreated, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.True(Directory.Exists(ensured.Handle.Path));
        Assert.DoesNotContain("locked", repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
        var head = Git(repo, ensured.Handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());
        Assert.Equal("kept\n", await File.ReadAllTextAsync(Path.Combine(ensured.Handle.Path, "kept.txt")));
    }

    [Fact]
    public async Task Ensure_UnlocksOwnStaleLockOnExistingWorktreeBeforeAdoptingIt()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(created.Path, "kept.txt"), "kept\n");
        var sha = await service.CommitAllAsync(created, "feat: keep committed work");
        var locked = repo.RunGit(
            "worktree",
            "lock",
            created.Path,
            "--reason",
            WorktreeLockReason.ActiveTask(task.Id));
        Assert.True(locked.Succeeded, locked.ToString());

        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.DoesNotContain("locked", repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
        var head = Git(repo, ensured.Handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());
    }

    [Fact]
    public async Task Ensure_NeverUnlocksOrAdoptsAWorktreeLockedByAnotherActiveTask()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var created = await service.CreateAsync(project, task);
        var reason = WorktreeLockReason.ActiveTask(Guid.NewGuid());
        var locked = repo.RunGit("worktree", "lock", created.Path, "--reason", reason);
        Assert.True(locked.Succeeded, locked.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.EnsureWithResultAsync(project, task));

        Assert.Equal(WorktreeFailureReason.LockedWorktree, exception.Reason);
        Assert.True(Directory.Exists(created.Path));
        Assert.Contains(reason, repo.RunGit("worktree", "list", "--porcelain").StandardOutput);
    }

    [Fact]
    public async Task Ensure_AcceptsAValidWorktreeWhenTheProjectPathIsItselfLinked()
    {
        using var repo = new ToyRepoFixture();
        var projectPath = Path.Combine(
            Path.GetTempPath(),
            "agentatrium-fixtures",
            "project-view-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);

        try
        {
            var add = repo.RunGit("worktree", "add", "-b", "project-view", projectPath, ToyRepoFixture.BaseBranch);
            Assert.True(add.Succeeded, add.ToString());

            var project = CreateProjectForPath(projectPath);
            var task = CreateTask(project);
            var service = CreateService();

            var created = await service.CreateAsync(project, task);
            var ensured = await service.EnsureWithResultAsync(project, task);

            Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
            AssertPathEqual(created.Path, ensured.Handle.Path);
            Assert.True(Directory.Exists(ensured.Handle.Path));
        }
        finally
        {
            try
            {
                if (Directory.Exists(projectPath))
                {
                    Directory.Delete(projectPath, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort; the fixture temp directory is disposable.
            }
        }
    }

    [Fact]
    public async Task Ensure_AdoptsTheSameWorktreeWhenWindowsTempAndProjectPathCasingDiffersFromGit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new ToyRepoFixture();
        var mixedCaseProjectPath = ToggleAsciiCase(repo.Path);
        Assert.NotEqual(repo.Path, mixedCaseProjectPath, StringComparer.Ordinal);

        var project = CreateProjectForPath(mixedCaseProjectPath);
        var task = CreateTask(project);
        var service = CreateService();

        var created = await service.CreateAsync(project, task);
        var ensured = await service.EnsureWithResultAsync(project, task);

        Assert.Equal(WorktreeEnsureKind.Adopted, ensured.Kind);
        AssertPathEqual(created.Path, ensured.Handle.Path);
        Assert.True(WorktreePathComparer.AreEquivalent(created.Path, ensured.Handle.Path));
        Assert.True(Directory.Exists(ensured.Handle.Path));
        Assert.False(WorktreePathComparer.AreEquivalent(
            ensured.Handle.Path,
            Path.Combine(
                Path.GetDirectoryName(ensured.Handle.Path)!,
                "distinct-" + task.Id.ToString("N"))));
    }

    [Fact]
    public async Task Ensure_RejectsAWorktreeFromAnotherRepository()
    {
        using var repo = new ToyRepoFixture();
        using var foreign = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var path = ExpectedWorktreePath(repo, task);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var branch = "atrium/" + task.Id.ToString("N");
        var add = foreign.RunGit(
            "worktree",
            "add",
            "-b",
            branch,
            path,
            ToyRepoFixture.BaseBranch);
        Assert.True(add.Succeeded, add.ToString());

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => CreateService().EnsureAsync(project, task));

        Assert.Equal(WorktreeFailureReason.InvalidRepository, exception.Reason);
        Assert.Contains("belongs to repository", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveHandle_UsesOriginDefaultWhenTheLocalDefaultIsMissing()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim();
        var rename = repo.RunGit("branch", "-m", ToyRepoFixture.BaseBranch, "working");
        Assert.True(rename.Succeeded, rename.ToString());
        var remote = repo.RunGit("update-ref", $"refs/remotes/origin/{ToyRepoFixture.BaseBranch}", baseSha);
        Assert.True(remote.Succeeded, remote.ToString());

        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        var resolved = await service.ResolveHandleAsync(project, task);
        var ensured = await service.EnsureAsync(project, task);

        Assert.Equal("origin/" + ToyRepoFixture.BaseBranch, resolved.BaseRef);
        Assert.Equal("origin/" + ToyRepoFixture.BaseBranch, ensured.BaseRef);

        await File.WriteAllTextAsync(Path.Combine(ensured.Path, "agent-only.txt"), "committed work\n");
        await service.CommitAllAsync(ensured, "feat: agent work");

        var diff = await service.DiffStatAgainstBaseAsync(ensured);
        Assert.Contains("agent-only.txt", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", diff, StringComparison.Ordinal);
        Assert.Matches("1 file changed", diff);
    }

    [Fact]
    public async Task ResolveHandle_PrefersTheLocalIntegrationDefaultOverOrigin()
    {
        using var repo = new ToyRepoFixture();
        var localSha = repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim();
        var remote = repo.RunGit(
            "update-ref",
            $"refs/remotes/origin/{ToyRepoFixture.BaseBranch}",
            localSha);
        Assert.True(remote.Succeeded, remote.ToString());
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        var resolved = await service.ResolveHandleAsync(project, task);

        // The reviewer merges into the project checkout, so the run must start from that same
        // local default; origin only matters when the local branch is missing.
        Assert.Equal(ToyRepoFixture.BaseBranch, resolved.BaseRef);
        Assert.False(
            resolved.BaseRef.StartsWith("origin/", StringComparison.Ordinal),
            $"the local integration branch must win, got '{resolved.BaseRef}'");
    }

    [Fact]
    public async Task DiffStatAgainstBase_SeesWorkCommittedByTheAgent()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        var file = Path.Combine(handle.Path, "agent-committed.txt");
        await File.WriteAllTextAsync(file, "committed by the agent\n");

        var commitSha = await service.CommitAllAsync(handle, "feat: agent work");

        var working = await service.DiffStatAsync(handle);
        Assert.Equal(string.Empty, working);

        var committed = await service.DiffStatAgainstBaseAsync(handle);

        Assert.Contains("agent-committed.txt", committed, StringComparison.Ordinal);
        Assert.Matches("1 file changed", committed);

        var head = await service.ResolveHeadAsync(handle);
        Assert.Equal(commitSha, head);
        AssertCommitSha(head);
    }

    [Fact]
    public async Task DiffStatAgainstBase_WhenTheBranchIsCleanAtBase_ReturnsEmpty()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        var committed = await service.DiffStatAgainstBaseAsync(handle);
        var head = await service.ResolveHeadAsync(handle);

        Assert.Equal(string.Empty, committed);
        AssertCommitSha(head);
    }

    [Fact]
    public async Task Operations_WithAHandleForAMissingWorktree_FailTyped()
    {
        using var repo = new ToyRepoFixture();
        var service = CreateService();
        var handle = new WorktreeHandle(
            Path.Combine(repo.Path, "missing-worktree"),
            "atrium/missing",
            ToyRepoFixture.BaseBranch);

        var dirty = await Assert.ThrowsAsync<WorktreeException>(
            () => service.IsDirtyAsync(handle));
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, dirty.Reason);

        var diff = await Assert.ThrowsAsync<WorktreeException>(
            () => service.DiffStatAsync(handle));
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, diff.Reason);

        var remove = await Assert.ThrowsAsync<WorktreeException>(
            () => service.RemoveAsync(handle, force: false));
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, remove.Reason);

        var range = await Assert.ThrowsAsync<WorktreeException>(
            () => service.DiffStatAgainstBaseAsync(handle));
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, range.Reason);

        var head = await Assert.ThrowsAsync<WorktreeException>(
            () => service.ResolveHeadAsync(handle));
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, head.Reason);
    }

    [Fact]
    public async Task Merge_CreatesAMergeCommitOnTheDefaultBranchAndDeleteBranchRemovesTheMergedBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var merge = await service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha);

        Assert.Equal(WorktreeMergeKind.Merged, merge.Kind);
        Assert.Equal(ToyRepoFixture.BaseBranch, merge.DefaultBranch);
        Assert.True(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
        Assert.Equal(
            merge.CommitSha,
            repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());

        var parents = repo.RunGit("rev-list", "--parents", "-n", "1", "HEAD").StandardOutput.Trim();
        Assert.Equal(3, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(sha, repo.RunGit("rev-parse", "HEAD^2").StandardOutput.Trim());

        // The worktree must be removed before its branch can be deleted; ReviewService does this
        // in that order and only after a successful merge.
        await service.RemoveAsync(handle, force: false);
        Assert.True(await service.DeleteBranchAsync(project, handle.Branch));
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}").Succeeded);
        // Already deleted is the desired prune end state; a retry must report success.
        Assert.True(await service.DeleteBranchAsync(project, handle.Branch));
    }

    [Fact]
    public async Task DeleteBranch_ForceDeletesABranchMergedToHeadButNotTheRemote()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");
        var baseSha = repo.RunGit("rev-parse", $"refs/heads/{ToyRepoFixture.BaseBranch}")
            .StandardOutput.Trim();

        var merge = await service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha);
        Assert.Equal(WorktreeMergeKind.Merged, merge.Kind);
        await service.RemoveAsync(handle, force: false);

        // Simulate the preview clone: origin/<default> still points before the local merge, and
        // the run branch tracks it. git branch -d checks that upstream, not HEAD, and refuses.
        var remote = repo.RunGit("remote", "add", "origin", repo.Path);
        Assert.True(remote.Succeeded, remote.StandardError);
        var originRef = $"refs/remotes/origin/{ToyRepoFixture.BaseBranch}";
        var update = repo.RunGit("update-ref", originRef, baseSha);
        Assert.True(update.Succeeded, update.StandardError);
        var remoteConfig = repo.RunGit(
            "config",
            $"branch.{handle.Branch}.remote",
            "origin");
        Assert.True(remoteConfig.Succeeded, remoteConfig.StandardError);
        var mergeConfig = repo.RunGit(
            "config",
            $"branch.{handle.Branch}.merge",
            $"refs/heads/{ToyRepoFixture.BaseBranch}");
        Assert.True(mergeConfig.Succeeded, mergeConfig.StandardError);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.DeleteBranchAsync(project, handle.Branch));
        Assert.Equal(WorktreeFailureReason.CommandFailed, exception.Reason);
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}").Succeeded);

        // The review caller has already merged and verified the exact commit, so -D is safe.
        Assert.True(await service.DeleteBranchAsync(project, handle.Branch, force: true));
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}").Succeeded);
    }

    [Fact]
    public async Task Merge_WhenTheBranchIsAlreadyMerged_IsIdempotent()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var first = await service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha);
        var second = await service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha);

        Assert.Equal(WorktreeMergeKind.Merged, first.Kind);
        Assert.Equal(WorktreeMergeKind.AlreadyMerged, second.Kind);
        Assert.Equal(first.CommitSha, second.CommitSha);
        Assert.Equal(first.CommitSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
    }

    [Fact]
    public async Task Merge_WithTheRecordedIntegrationTip_MergesTheVerifiedTipAndTheReviewedWork()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(handle, "feat: reviewed work");

        repo.WriteFile("main-only.txt", "main\n");
        var mainCommit = repo.Commit("test: main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        var integration = await service.IntegrateDefaultBranchAsync(
            project,
            handle,
            reviewed,
            WorktreeIntegrationStrategy.Ours);
        Assert.True(integration.Succeeded, integration.Detail);
        Assert.NotNull(integration.CommitSha);
        Assert.NotEqual(reviewed, integration.CommitSha);

        // The run branch is on the recorded integration tip and the reviewed commit is still an
        // ancestor, so the verified tip is the merge subject.
        var merge = await service.MergeIntoDefaultBranchAsync(
            project,
            handle.Branch,
            reviewed,
            integrationCommitSha: integration.CommitSha);

        Assert.Equal(WorktreeMergeKind.Merged, merge.Kind);
        Assert.True(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "main-only.txt")));
        Assert.Equal(
            integration.CommitSha,
            repo.RunGit("rev-parse", "HEAD^2").StandardOutput.Trim());
    }

    [Fact]
    public async Task Merge_WhenTheRecordedIntegrationIsAlreadyMerged_IsAlreadyMerged()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(handle, "feat: reviewed work");

        repo.WriteFile("main-only.txt", "main\n");
        var mainCommit = repo.Commit("test: main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());

        var integration = await service.IntegrateDefaultBranchAsync(
            project,
            handle,
            reviewed,
            WorktreeIntegrationStrategy.Ours);
        Assert.True(integration.Succeeded, integration.Detail);
        Assert.NotNull(integration.CommitSha);

        var first = await service.MergeIntoDefaultBranchAsync(
            project,
            handle.Branch,
            integration.CommitSha);
        Assert.Equal(WorktreeMergeKind.Merged, first.Kind);

        var second = await service.MergeIntoDefaultBranchAsync(
            project,
            handle.Branch,
            reviewed,
            integrationCommitSha: integration.CommitSha);

        Assert.Equal(WorktreeMergeKind.AlreadyMerged, second.Kind);
        Assert.Equal(first.CommitSha, second.CommitSha);
        Assert.Equal(first.CommitSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
    }

    [Fact]
    public async Task Merge_WhenTheRecordedIntegrationDoesNotMatchTheBranchTip_IsStillStale()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(handle, "feat: reviewed work");

        await File.WriteAllTextAsync(Path.Combine(handle.Path, "unrelated.txt"), "unrelated\n");
        var moved = await service.CommitAllAsync(handle, "chore: unrelated branch move");
        Assert.NotEqual(reviewed, moved);
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var stale = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(
                project,
                handle.Branch,
                reviewed,
                integrationCommitSha: mainHead));

        Assert.Equal(WorktreeFailureReason.StaleCommit, stale.Reason);
        Assert.False(File.Exists(Path.Combine(repo.Path, "unrelated.txt")));
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Merge_WhenTheRecordedIntegrationDoesNotContainTheReviewedCommit_IsStillStale()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewed = await service.CommitAllAsync(handle, "feat: reviewed work");
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        // Move the run branch onto the base commit, which does not contain the reviewed work, and
        // present that exact tip as the recorded integration.
        await service.ResetToCommitAsync(handle, mainHead);

        var stale = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(
                project,
                handle.Branch,
                reviewed,
                integrationCommitSha: mainHead));

        Assert.Equal(WorktreeFailureReason.StaleCommit, stale.Reason);
        Assert.False(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Merge_RefusesMainAndMasterInsteadOfAutoMergingAReleaseBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");

        project.DefaultBranch = "main";
        var main = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));
        Assert.Equal(WorktreeFailureReason.ProtectedBranch, main.Reason);

        project.DefaultBranch = "master";
        var master = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));
        Assert.Equal(WorktreeFailureReason.ProtectedBranch, master.Reason);

        Assert.False(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
    }

    [Fact]
    public async Task Merge_RefusesAStaleCommitADirtyCheckoutAndTheWrongBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var stale = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, new string('a', 40)));
        Assert.Equal(WorktreeFailureReason.StaleCommit, stale.Reason);

        repo.WriteFile("dirty-main.txt", "dirty\n");
        var dirty = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));
        Assert.Equal(WorktreeFailureReason.DirtyRepository, dirty.Reason);
        File.Delete(Path.Combine(repo.Path, "dirty-main.txt"));

        project.DefaultBranch = "release";
        var wrongBranch = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));
        Assert.Equal(WorktreeFailureReason.WrongBranch, wrongBranch.Reason);

        Assert.False(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Merge_OnAConflict_AbortsAndLeavesTheCheckoutClean()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "conflict.txt"), "branch\n");
        var sha = await service.CommitAllAsync(handle, "feat: branch changes the file");

        repo.WriteFile("conflict.txt", "main\n");
        var mainCommit = repo.Commit("test: main changes the file");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var conflict = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));

        Assert.Equal(WorktreeFailureReason.MergeConflict, conflict.Reason);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            ToyRepoFixture.BaseBranch,
            repo.RunGit("rev-parse", "--abbrev-ref", "HEAD").StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));
        AssertMainCheckoutClean(repo);
        Assert.True(Directory.Exists(handle.Path));
    }

    [Fact]
    public async Task DeleteBranch_RefusesAnUnmergedBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        await service.CommitAllAsync(handle, "feat: unmerged work");
        await service.RemoveAsync(handle, force: false);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.DeleteBranchAsync(project, handle.Branch));

        Assert.Equal(WorktreeFailureReason.CommandFailed, exception.Reason);
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}").Succeeded);
        AssertMainCheckoutClean(repo);
    }

    [Fact]
    public async Task Merge_WhenTheMergeCommandTimesOut_AbortsAndLeavesTheCheckoutClean()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        // Setup uses the production timeout; only the merge itself is bounded to one second,
        // so a loaded test host cannot time out `git worktree add` and fail the test before
        // the merge path is reached.
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var sha = await service.CommitAllAsync(handle, "feat: reviewed work");
        var timeoutService = new GitWorktreeService(
            NullLogger<GitWorktreeService>.Instance,
            TimeSpan.FromSeconds(1));

        repo.WriteFile("main-only.txt", "main\n");
        var mainCommit = repo.Commit("test: main change");
        Assert.True(mainCommit.Succeeded, mainCommit.ToString());
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        WriteSlowMergeHook(repo);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => timeoutService.MergeIntoDefaultBranchAsync(project, handle.Branch, sha));

        Assert.Equal(WorktreeFailureReason.Timeout, exception.Reason);
        Assert.True(
            File.Exists(Path.Combine(repo.Path, ".git", "hook-ran")),
            "The slow pre-merge-commit hook did not run; the timeout test would be vacuous.");
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));
        Assert.True(string.IsNullOrWhiteSpace(repo.RunGit("status", "--porcelain").StandardOutput));
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(handle.Path), "The run worktree must stay after a failed merge.");
    }

    private static void WriteSlowMergeHook(ToyRepoFixture repo)
    {
        var hooks = Path.Combine(repo.Path, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "pre-merge-commit");
        File.WriteAllText(
            hook,
            "#!/bin/sh\n" +
            "echo ran > \"$(git rev-parse --git-dir)/hook-ran\"\n" +
            "sleep 10\n" +
            "exit 0\n");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                hook,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static GitWorktreeService CreateService() => new(NullLogger<GitWorktreeService>.Instance);

    private static Project CreateProject(ToyRepoFixture repo, string? worktreeRoot = null)
    {
        var project = CreateProjectForPath(repo.Path);
        project.WorktreeRoot = worktreeRoot;
        return project;
    }

    private static Project CreateProjectForPath(string repositoryPath) => new()
    {
        Name = "Toy repository",
        RepoPath = repositoryPath,
        DefaultBranch = ToyRepoFixture.BaseBranch
    };

    private static TaskItem CreateTask(Project project) => new()
    {
        ProjectId = project.Id,
        Title = "Implement the worktree service",
        Description = "Test task"
    };

    private static string ExpectedWorktreePath(ToyRepoFixture repo, TaskItem task) =>
        Path.GetFullPath(
            Path.Combine(repo.Path, ".atrium", "worktrees", task.Id.ToString("N")));

    private static string CreateInvalidRepositoryPath()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "agentatrium-worktree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertMainCheckoutClean(ToyRepoFixture repo)
    {
        var status = repo.RunGit("status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
    }

    private static void AssertCommitSha(string sha) =>
        Assert.Matches("^([0-9a-f]{40}|[0-9a-f]{64})$", sha);

    /// <summary>
    /// A git worktree registration returns the on-disk casing while a path composed by the test
    /// keeps the requested casing. Compare through the production comparer so Windows is
    /// case-insensitive and other platforms stay ordinal, while distinct paths still fail.
    /// </summary>
    private static void AssertPathEqual(string expected, string? actual)
    {
        Assert.True(
            WorktreePathComparer.AreEquivalent(expected, actual),
            $"Expected path '{expected}', but got '{actual ?? "<null>"}'.");
    }

    private static string ToggleAsciiCase(string path)
    {
        var characters = path.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            var character = characters[index];
            if (!char.IsLetter(character))
            {
                continue;
            }

            characters[index] = char.IsUpper(character)
                ? char.ToLowerInvariant(character)
                : char.ToUpperInvariant(character);
        }

        return new string(characters);
    }

    private static CommandResult Git(
        ToyRepoFixture repo,
        string worktreePath,
        params string[] arguments) =>
        repo.RunGit(["-C", worktreePath, .. arguments]);
}
