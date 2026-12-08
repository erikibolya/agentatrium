using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Worktrees;

/// <summary>
/// The project checkout is the shared merge target. These tests use a real toy repository with a
/// local remote-tracking ref: behind and diverged checkouts must be refused, and the explicit sync
/// must merge the remote and replace a stale auto-sync branch without discarding local work.
/// </summary>
public sealed class ProjectCheckoutSyncTests
{
    [Fact]
    public async Task Inspect_ReportsWrongBranchAndDirtyCheckout()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();

        var clean = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.Ready, clean.State);

        repo.WriteFile("dirty-main.txt", "dirty\n");
        var dirty = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.DirtyCheckout, dirty.State);
        File.Delete(Path.Combine(repo.Path, "dirty-main.txt"));

        var checkout = repo.RunGit("checkout", "-b", "release");
        Assert.True(checkout.Succeeded, checkout.StandardError);
        var wrong = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.WrongBranch, wrong.State);
        Assert.Equal("release", wrong.CurrentBranch);
    }

    [Fact]
    public async Task Inspect_AndMerge_RefuseACheckoutBehindItsRemote()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewedSha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        ConfigureRemote(repo, remoteSha);

        var status = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.BehindRemote, status.State);
        Assert.Equal(0, status.Ahead);
        Assert.Equal(1, status.Behind);
        Assert.Equal("refs/remotes/origin/dev", status.UpstreamRef);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, reviewedSha));
        Assert.Equal(WorktreeFailureReason.BehindRemote, exception.Reason);
        Assert.False(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
    }

    [Fact]
    public async Task Inspect_AndMerge_RefuseADivergedCheckout()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewedSha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);
        ConfigureRemote(repo, remoteSha);

        var status = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.DivergedFromRemote, status.State);
        Assert.Equal(1, status.Ahead);
        Assert.Equal(1, status.Behind);

        var exception = await Assert.ThrowsAsync<WorktreeException>(
            () => service.MergeIntoDefaultBranchAsync(project, handle.Branch, reviewedSha));
        Assert.Equal(WorktreeFailureReason.DivergedFromRemote, exception.Reason);
        Assert.False(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
    }

    [Fact]
    public async Task Sync_MergesTheRemoteAndReplacesAStaleAutoSyncBranchWithABackup()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var task = CreateTask(project);
        var service = CreateService();
        var handle = await service.CreateAsync(project, task);
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed.txt"), "reviewed\n");
        var reviewedSha = await service.CommitAllAsync(handle, "feat: reviewed work");

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);
        ConfigureRemote(repo, remoteSha);

        var stale = repo.RunGit("branch", "chore/auto-sync-202601010101", baseSha);
        Assert.True(stale.Succeeded, stale.StandardError);

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, result.Outcome);
        Assert.Equal(ProjectCheckoutState.DivergedFromRemote, result.Before.State);
        Assert.Equal(ProjectCheckoutState.Ready, result.After.State);
        Assert.Equal(0, result.After.Behind);
        Assert.True(result.After.Ahead >= 1);
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "local-only.txt")));

        Assert.DoesNotContain(
            "chore/auto-sync-202601010101",
            ListBranches(repo, "chore/auto-sync-*"));
        Assert.NotEmpty(ListBranches(repo, "atrium-backup/*"));
        var fresh = ListBranches(repo, "chore/auto-sync-*");
        Assert.Single(fresh);
        Assert.NotEqual("chore/auto-sync-202601010101", fresh[0]);
        Assert.Equal(
            repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(),
            repo.RunGit("rev-parse", fresh[0]).StandardOutput.Trim());

        // The repaired checkout is a valid merge target again.
        var merge = await service.MergeIntoDefaultBranchAsync(project, handle.Branch, reviewedSha);
        Assert.Equal(WorktreeMergeKind.Merged, merge.Kind);
        Assert.True(File.Exists(Path.Combine(repo.Path, "reviewed.txt")));
    }

    [Fact]
    public async Task Sync_WhenTheCheckoutIsDirty_BlocksWithoutTouchingBranches()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("branch", "chore/auto-sync-202601010101", head).Succeeded);
        repo.WriteFile("dirty-main.txt", "dirty\n");

        var result = await service.SyncCheckoutAsync(project);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectSyncBlocker.DirtyCheckout, result.Blocker);
        Assert.Contains("chore/auto-sync-202601010101", ListBranches(repo, "chore/auto-sync-*"));
        Assert.Empty(ListBranches(repo, "atrium-backup/*"));
    }

    private static void ConfigureRemote(ToyRepoFixture repo, string remoteSha)
    {
        var remote = repo.RunGit("remote", "add", "origin", repo.Path);
        Assert.True(remote.Succeeded, remote.StandardError);
        var update = repo.RunGit("update-ref", "refs/remotes/origin/dev", remoteSha);
        Assert.True(update.Succeeded, update.StandardError);
    }

    private static IReadOnlyList<string> ListBranches(ToyRepoFixture repo, string pattern)
    {
        var result = repo.RunGit("branch", "--list", pattern, "--format=%(refname:short)");
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static GitWorktreeService CreateService() =>
        new(NullLogger<GitWorktreeService>.Instance);

    private static Project CreateProject(ToyRepoFixture repo) => new()
    {
        Name = "checkout-sync-project",
        RepoPath = repo.Path,
        DefaultBranch = ToyRepoFixture.BaseBranch,
        VerifyCommand = repo.WorktreeVerifyCommandLine,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static TaskItem CreateTask(Project project) => new()
    {
        Project = project,
        Title = "Inspect the checkout",
        Description = "A real git checkout is inspected and repaired.",
        AcceptanceCriteria = "The checkout is a safe merge target.",
        Status = WorkItemStatus.Ready,
        Attempts = 0,
        AgentAttempts = 0,
        MaxAttempts = 3,
        CreatedAt = DateTimeOffset.UtcNow,
        AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1)
    };
}
