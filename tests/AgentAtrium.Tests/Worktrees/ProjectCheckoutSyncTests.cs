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
        ConfigureRemote(repo, baseSha, remoteSha);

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
        ConfigureRemote(repo, baseSha, remoteSha);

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
        ConfigureRemote(repo, baseSha, remoteSha);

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
    public async Task Sync_FetchesTheRemoteBeforeMerging_WhenTheTrackingRefIsStale()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        ConfigureRemote(repo, baseSha, baseSha);

        // Advance the real remote while leaving the local remote-tracking ref at the old commit.
        repo.WriteFile("remote-advanced.txt", "remote\n");
        Assert.True(repo.Commit("chore: advance the remote").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var push = repo.PushToOrigin(remoteSha, ToyRepoFixture.BaseBranch);
        Assert.True(push.Succeeded, push.StandardError);
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        Assert.True(
            repo.RunGit("update-ref", "refs/remotes/origin/dev", baseSha).Succeeded,
            "The tracking ref must stay stale so the fetch is the only way to see the new remote commit.");

        // Without a fetch the stale tracking ref makes this look Ready and no merge would run.
        var stale = await service.InspectCheckoutAsync(project);
        Assert.Equal(ProjectCheckoutState.Ready, stale.State);
        Assert.Equal(0, stale.Behind);

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProjectSyncOutcome.Synchronized, result.Outcome);
        Assert.Equal(ProjectCheckoutState.BehindRemote, result.Before.State);
        Assert.Equal(1, result.Before.Behind);
        Assert.Equal(0, result.After.Ahead);
        Assert.Equal(0, result.After.Behind);
        Assert.Equal(remoteSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-advanced.txt")));
        Assert.Empty(result.CreatedBranches);
    }

    [Fact]
    public async Task Sync_WhenTheCheckoutIsOnlyBehind_FastForwardsWithoutAnAutoSyncBranch()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        ConfigureRemote(repo, baseSha, remoteSha);

        var result = await service.SyncCheckoutAsync(project);

        Assert.True(result.Succeeded, result.Message);
        // A strictly-behind checkout has no local commits: fast-forward it instead of creating a
        // merge commit, and never open an empty auto-sync PR for a no-op.
        Assert.Equal(ProjectSyncOutcome.Synchronized, result.Outcome);
        Assert.Equal(ProjectCheckoutState.BehindRemote, result.Before.State);
        Assert.Equal(ProjectCheckoutState.Ready, result.After.State);
        Assert.Equal(0, result.After.Ahead);
        Assert.Equal(0, result.After.Behind);
        Assert.Equal(remoteSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.Empty(result.CreatedBranches);
        Assert.Empty(result.ActiveLocalBranches);
        Assert.Empty(ListBranches(repo, "chore/auto-sync-*"));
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
        ConfigureRemote(repo, baseSha, baseSha);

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
        ConfigureRemote(repo, baseSha, remoteSha);

        const string stale = "chore/auto-sync-202601010101";
        Assert.True(repo.RunGit("branch", stale, baseSha).Succeeded);
        // Simulate the branch already pushed to the forge: the local branch has a remote
        // counterpart, so deleting only the local copy cannot close the open pull request.
        var stalePush = repo.PushToOrigin(baseSha, stale);
        Assert.True(stalePush.Succeeded, stalePush.StandardError);
        Assert.True(repo.FetchOrigin().Succeeded);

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
        Assert.True(repo.DeleteOriginBranch(stale).Succeeded);
        Assert.True(repo.FetchOrigin().Succeeded);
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
        ConfigureRemote(repo, baseSha, remoteSha);

        // A previous sync already deleted the local stale branch; only its remote counterpart (and
        // therefore the open pull request) is left behind.
        const string stale = "chore/auto-sync-202601010101";
        var stalePush = repo.PushToOrigin(baseSha, stale);
        Assert.True(stalePush.Succeeded, stalePush.StandardError);
        Assert.True(repo.FetchOrigin().Succeeded);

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
        Assert.True(repo.DeleteOriginBranch(stale).Succeeded);
        Assert.True(repo.FetchOrigin().Succeeded);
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
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);
        var localSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        ConfigureRemote(repo, baseSha, remoteSha);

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
        Assert.Equal(localSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "local-only.txt")));
    }

    [Fact]
    public async Task Sync_WaitsForTheSharedCheckoutMutationGate()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();

        var lease = await ProjectCheckoutMutationGate.Shared.AcquireAsync();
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

    [Fact]
    public async Task Sync_WhenTheFetchFails_BlocksWithoutMergingFromAStaleRef()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var missingRemote = Path.Combine(repo.Path, ".git", "missing-origin.git");
        Assert.True(repo.RunGit("remote", "add", "origin", missingRemote).Succeeded);

        var result = await service.SyncCheckoutAsync(project);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectSyncBlocker.RemoteUnavailable, result.Blocker);
        Assert.Contains("Could not refresh 'origin'", result.Message);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Empty(result.CreatedBranches);
    }

    [Fact]
    public async Task PushBranch_RefusesAStaleTipAndPublishesTheInspectedCommit()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        Assert.True(repo.RunGit("branch", "chore/auto-sync-push", head).Succeeded);

        Assert.Equal(head, await service.PushBranchAsync(project, "chore/auto-sync-push", head));
        Assert.Equal(head, await service.ResolveRemoteBranchShaAsync(project, "chore/auto-sync-push"));

        // The branch moved after inspection: publishing the old commit must be refused, not forced.
        repo.WriteFile("moved.txt", "moved\n");
        Assert.True(repo.Commit("chore: move the branch").Succeeded);
        var moved = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("branch", "-f", "chore/auto-sync-push", moved).Succeeded);

        var stale = await Assert.ThrowsAsync<WorktreeException>(
            () => service.PushBranchAsync(project, "chore/auto-sync-push", head));
        Assert.Equal(WorktreeFailureReason.StaleCommit, stale.Reason);
        Assert.Equal(head, await service.ResolveRemoteBranchShaAsync(project, "chore/auto-sync-push"));
    }

    [Fact]
    public async Task DeleteRemoteBranch_RefusesWithoutABackupAndDeletesOnlyAfterBothCopiesExist()
    {
        using var repo = new ToyRepoFixture();
        var project = CreateProject(repo);
        var service = CreateService();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        Assert.True(repo.PushToOrigin(head, "chore/auto-sync-stale").Succeeded);

        var missing = await Assert.ThrowsAsync<WorktreeException>(
            () => service.DeleteRemoteBranchAsync(
                project,
                "chore/auto-sync-stale",
                "atrium-backup/does-not-exist"));
        Assert.Contains("Refusing to delete", missing.Message);
        Assert.Equal(head, await service.ResolveRemoteBranchShaAsync(project, "chore/auto-sync-stale"));

        var backup = await service.CreateBackupBranchAsync(project, head, "chore-auto-sync-stale");
        // The local backup is not enough: without the pushed backup the delete must still refuse.
        await Assert.ThrowsAsync<WorktreeException>(
            () => service.DeleteRemoteBranchAsync(project, "chore/auto-sync-stale", backup));
        Assert.Equal(head, await service.ResolveRemoteBranchShaAsync(project, "chore/auto-sync-stale"));

        await service.PushBranchAsync(project, backup, head);
        await service.DeleteRemoteBranchAsync(project, "chore/auto-sync-stale", backup);

        Assert.Null(await service.ResolveRemoteBranchShaAsync(project, "chore/auto-sync-stale"));
        Assert.Equal(head, await service.ResolveRemoteBranchShaAsync(project, backup));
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

    /// <summary>
    /// Registers a real bare <c>origin</c> and points its <c>dev</c> branch at <paramref name="remoteSha"/>.
    /// The local remote-tracking ref is refreshed by a real fetch, exactly like production, so a test
    /// that advances the remote afterwards can prove the sync fetches before it decides.
    /// </summary>
    private static void ConfigureRemote(ToyRepoFixture repo, string baseSha, string remoteSha)
    {
        repo.AddBareOrigin();

        var basePush = repo.PushToOrigin(baseSha, ToyRepoFixture.BaseBranch);
        Assert.True(basePush.Succeeded, basePush.StandardError);

        if (!string.Equals(baseSha, remoteSha, StringComparison.Ordinal))
        {
            var remotePush = repo.PushToOrigin(remoteSha, ToyRepoFixture.BaseBranch);
            Assert.True(remotePush.Succeeded, remotePush.StandardError);
        }

        var fetch = repo.FetchOrigin();
        Assert.True(fetch.Succeeded, fetch.StandardError);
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
