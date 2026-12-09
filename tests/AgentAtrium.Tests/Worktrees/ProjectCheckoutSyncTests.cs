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
    public async Task Sync_WhenTheCheckoutIsOnlyBehind_MergesAndCreatesAFreshAutoSyncBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        ConfigureRemote(repo, remoteSha);

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        // The sync uses --no-ff, so a behind checkout becomes one merge commit ahead and gets a
        // fresh auto-sync branch for the forge PR.
        Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, result.Outcome);
        Assert.Equal(ProjectCheckoutState.BehindRemote, result.Before.State);
        Assert.Equal(ProjectCheckoutState.Ready, result.After.State);
        Assert.Equal(1, result.After.Ahead);
        Assert.Equal(0, result.After.Behind);
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        var branch = Assert.Single(result.CreatedBranches);
        Assert.Contains(branch, result.ActiveLocalBranches);
    }

    [Fact]
    public async Task Sync_WhenTheCheckoutIsAhead_CreatesOneFreshBranchAndReusesItOnTheNextTick()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local integration work").Succeeded);
        ConfigureRemote(repo, baseSha);

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, result.Outcome);
        Assert.Equal(ProjectCheckoutState.Ready, result.Before.State);
        Assert.Equal(1, result.Before.Ahead);
        var branch = Assert.Single(result.CreatedBranches);
        Assert.Contains(branch, result.ActiveLocalBranches);
        Assert.Equal(
            repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(),
            repo.RunGit("rev-parse", branch).StandardOutput.Trim());

        // A second tick must reuse the branch at the current head instead of creating another.
        var again = await service.SyncCheckoutAsync(project);

        Assert.True(again.Succeeded, again.Message);
        Assert.Empty(again.CreatedBranches);
        Assert.Single(again.ActiveLocalBranches);
        Assert.Equal(branch, again.ActiveLocalBranches[0]);
        Assert.Single(ListBranches(repo, "chore/auto-sync-*"));
    }

    [Fact]
    public async Task Sync_WhenTheCheckoutHasNoRemote_ReportsNoRemoteWithoutABranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProjectSyncOutcome.NoRemote, result.Outcome);
        Assert.Empty(result.CreatedBranches);
        Assert.Empty(result.ActiveLocalBranches);
        Assert.Empty(ListBranches(repo, "chore/auto-sync-*"));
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

    [Fact]
    public async Task Sync_WhenAStaleAutoSyncBranchHasAnOpenPullRequest_NamesItAndStillRepairsLocalDev()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);
        ConfigureRemote(repo, remoteSha);

        const string stale = "chore/auto-sync-202601010101";
        Assert.True(repo.RunGit("branch", stale, baseSha).Succeeded);
        // Simulate the branch already pushed to the forge: the local branch has a remote
        // counterpart, so deleting only the local copy cannot close the open pull request.
        Assert.True(
            repo.RunGit("update-ref", $"refs/remotes/origin/{stale}", $"refs/heads/{stale}").Succeeded);

        var result = await service.SyncCheckoutAsync(project);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectSyncOutcome.AutoSyncPullRequestOpen, result.Outcome);
        Assert.Equal(ProjectSyncBlocker.AutoSyncPullRequestOpen, result.Blocker);
        Assert.Contains($"origin/{stale}", result.OpenPullRequestBranches);
        Assert.Contains($"origin/{stale}", result.Message);
        // The local default was still repaired: remote and local commits are both present.
        Assert.Equal(ProjectCheckoutState.Ready, result.After.State);
        Assert.Equal(0, result.After.Behind);
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "local-only.txt")));

        // The stale local branch is backed up, and no second branch (and second PR) is created
        // while the old pull request is still open.
        Assert.DoesNotContain(stale, ListBranches(repo, "chore/auto-sync-*"));
        Assert.NotEmpty(ListBranches(repo, "atrium-backup/*"));
        Assert.Empty(ListBranches(repo, "chore/auto-sync-*"));

        // Close the pull request (delete the remote branch) and sync again: now a fresh branch is
        // created from the repaired local default.
        Assert.True(repo.RunGit("update-ref", "-d", $"refs/remotes/origin/{stale}").Succeeded);
        var repaired = await service.SyncCheckoutAsync(project);

        Assert.True(repaired.Succeeded, repaired.Message);
        Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, repaired.Outcome);
        Assert.Single(ListBranches(repo, "chore/auto-sync-*"));
        Assert.Equal(
            repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(),
            repo.RunGit("rev-parse", ListBranches(repo, "chore/auto-sync-*")[0]).StandardOutput.Trim());
    }

    [Fact]
    public async Task Sync_WhenOnlyTheRemoteAutoSyncBranchRemains_ReportsItInsteadOfCreatingAnother()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);
        ConfigureRemote(repo, remoteSha);

        // A previous sync already deleted the local stale branch; only its remote counterpart (and
        // therefore the open pull request) is left behind.
        const string stale = "chore/auto-sync-202601010101";
        Assert.True(
            repo.RunGit("update-ref", $"refs/remotes/origin/{stale}", baseSha).Succeeded);

        var result = await service.SyncCheckoutAsync(project);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectSyncOutcome.AutoSyncPullRequestOpen, result.Outcome);
        Assert.Contains($"origin/{stale}", result.OpenPullRequestBranches);
        Assert.Contains($"origin/{stale}", result.Message);
        // Local dev was still repaired, but no fresh branch was created while the old PR is open.
        Assert.Equal(ProjectCheckoutState.Ready, result.After.State);
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "local-only.txt")));
        Assert.Empty(ListBranches(repo, "chore/auto-sync-*"));
        Assert.Empty(ListBranches(repo, "atrium-backup/*"));

        // Once the stale remote branch is gone, the next sync creates exactly one fresh branch at
        // the repaired local default.
        Assert.True(repo.RunGit("update-ref", "-d", $"refs/remotes/origin/{stale}").Succeeded);
        var repaired = await service.SyncCheckoutAsync(project);

        Assert.True(repaired.Succeeded, repaired.Message);
        Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, repaired.Outcome);
        Assert.Single(ListBranches(repo, "chore/auto-sync-*"));
    }

    [Fact]
    public async Task Sync_WhenTheMergeCommandTimesOut_AbortsAndLeavesTheCheckoutClean()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        ConfigureRemote(repo, remoteSha);

        WriteSlowMergeHook(repo);
        var timeoutService = CreateService(TimeSpan.FromSeconds(1));

        var result = await timeoutService.SyncCheckoutAsync(project);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectSyncBlocker.MergeTimeout, result.Blocker);
        Assert.True(
            File.Exists(Path.Combine(repo.Path, ".git", "hook-ran")),
            "The slow pre-merge-commit hook did not run; the timeout test would be vacuous.");
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "MERGE_HEAD")));
        Assert.True(string.IsNullOrWhiteSpace(repo.RunGit("status", "--porcelain").StandardOutput));
        Assert.Equal(baseSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
    }

    [Fact]
    public async Task Sync_WaitsForTheSharedCheckoutMutationGate()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var lease = await ProjectCheckoutMutationGate.AcquireAsync();
        try
        {
            var sync = service.SyncCheckoutAsync(project);
            var completed = await Task.WhenAny(sync, Task.Delay(TimeSpan.FromMilliseconds(300)));
            Assert.NotSame(sync, completed);

            lease.Dispose();
            var result = await sync;
            Assert.True(result.Succeeded, result.Message);
        }
        finally
        {
            lease.Dispose();
        }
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

    private static GitWorktreeService CreateService(TimeSpan commandTimeout) =>
        new(NullLogger<GitWorktreeService>.Instance, commandTimeout);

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
