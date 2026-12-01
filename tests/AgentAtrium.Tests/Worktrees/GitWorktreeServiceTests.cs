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
        Assert.Equal(expectedPath, handle.Path);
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

        Assert.Matches("^[0-9a-f]{40}$", sha);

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
    public async Task Remove_DeletesTheWorktreeAndKeepsTheBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        await service.RemoveAsync(handle, force: false);

        Assert.False(Directory.Exists(handle.Path));

        var branch = repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());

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
        Assert.False(string.IsNullOrWhiteSpace(exception.GitStderr));
        Assert.True(Directory.Exists(handle.Path));

        await service.RemoveAsync(handle, force: true);

        Assert.False(Directory.Exists(handle.Path));
        var branch = repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{handle.Branch}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Create_WithAnInvalidRepositoryPath_FailsTyped()
    {
        var invalidPath = Path.Combine(
            Path.GetTempPath(),
            "agentatrium-worktree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(invalidPath);

        try
        {
            var project = new Project
            {
                Name = "not a repository",
                RepoPath = invalidPath,
                DefaultBranch = ToyRepoFixture.BaseBranch
            };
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
    public async Task Create_WithSpacesInTheWorktreeRoot_Works()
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

        Assert.Matches("^[0-9a-f]{40}$", sha);

        var head = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.ToString());
        Assert.Equal(sha, head.StandardOutput.Trim());
    }

    [Fact]
    public async Task Create_PrefersTheOriginDefaultBranchWhenItExists()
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

        Assert.Equal("origin/" + ToyRepoFixture.BaseBranch, handle.BaseRef);

        var originSha = repo.RunGit(
            "rev-parse",
            $"refs/remotes/origin/{ToyRepoFixture.BaseBranch}");
        var headSha = Git(repo, handle.Path, "rev-parse", "HEAD");
        Assert.True(originSha.Succeeded, originSha.ToString());
        Assert.True(headSha.Succeeded, headSha.ToString());
        Assert.Equal(originSha.StandardOutput.Trim(), headSha.StandardOutput.Trim());
    }

    [Fact]
    public async Task DiffStat_ReportsWorkingTreeChanges()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);

        Assert.Equal(string.Empty, await service.DiffStatAsync(handle));

        await File.AppendAllTextAsync(Path.Combine(handle.Path, "README.md"), "more\n");

        var diff = await service.DiffStatAsync(handle);

        Assert.Contains("README.md", diff, StringComparison.Ordinal);
        Assert.Contains("1 file changed", diff, StringComparison.Ordinal);
    }

    private static GitWorktreeService CreateService() => new(NullLogger<GitWorktreeService>.Instance);

    private static Project CreateProject(ToyRepoFixture repo, string? worktreeRoot = null) => new()
    {
        Name = "Toy repository",
        RepoPath = repo.Path,
        DefaultBranch = ToyRepoFixture.BaseBranch,
        WorktreeRoot = worktreeRoot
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

    private static CommandResult Git(
        ToyRepoFixture repo,
        string worktreePath,
        params string[] arguments) =>
        repo.RunGit(["-C", worktreePath, .. arguments]);
}
