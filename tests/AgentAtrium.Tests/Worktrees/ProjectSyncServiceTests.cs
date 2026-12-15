using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Worktrees;

/// <summary>
/// The platform, not a local watchdog, owns checkout synchronization. These tests cover the typed
/// decisions: behind/diverged/ahead, no remote, a stale auto-sync pull request that is superseded,
/// a publish failure that is surfaced, idempotent ticks and a project without a worker.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class ProjectSyncServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string NextHead = "2222222222222222222222222222222222222222";

    [Fact]
    public async Task Tick_ProjectWithoutWorker_IsNotInspected()
    {
        var project = await SeedProjectAsync(withWorker: false);
        var checkout = new FakeCheckout(Ready(ahead: 1));
        var service = CreateService(checkout, new FakeForge());

        var result = await service.RunTickAsync();

        Assert.Empty(result.Reports);
        Assert.Equal(0, checkout.InspectCalls);
        Assert.Equal(0, checkout.SyncCalls);
    }

    [Fact]
    public async Task Tick_BehindCheckout_FastForwardsTheRealCheckoutAndReportsSynchronized()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);

        repo.AddBareOrigin();
        Assert.True(repo.PushToOrigin(baseSha, ToyRepoFixture.BaseBranch).Succeeded);
        Assert.True(repo.PushToOrigin(remoteSha, ToyRepoFixture.BaseBranch).Succeeded);

        // Leave the local remote-tracking ref at the old commit. The first inspection therefore
        // reports Ready; only the service's fetch-driven sync can discover the advanced remote.
        Assert.True(repo.RunGit("update-ref", "refs/remotes/origin/dev", baseSha).Succeeded);

        var project = await SeedProjectAsync(repoPath: repo.Path);
        var checkout = new RealCheckout();
        var forge = new FakeForge();
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(project.Id, report.ProjectId);
        Assert.Equal(ProjectSyncState.Synchronized, report.State);
        Assert.Equal(ProjectCheckoutState.Ready, report.Checkout?.State);
        Assert.Equal(0, report.Checkout?.Ahead);
        Assert.Equal(0, report.Checkout?.Behind);
        Assert.Equal(remoteSha, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.Empty(report.SupersededBranches ?? []);
        Assert.Equal(0, forge.PublishCalls);
        Assert.Empty(forge.Superseded);

        // The next tick is a no-op: the checkout is current and no empty PR branch is produced.
        var again = await service.RunTickAsync();
        var second = Assert.Single(again.Reports);
        Assert.Equal(ProjectSyncState.UpToDate, second.State);
    }

    [Fact]
    public async Task Tick_DivergedCheckout_PublishesTheFreshAutoSyncBranch()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Diverged());
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Diverged(),
            after: Ready(ahead: 1),
            created: ["chore/auto-sync-202601010101"],
            active: ["chore/auto-sync-202601010101"]));
        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-202601010101"));
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal("chore/auto-sync-202601010101", report.Branch);
        Assert.Equal(Head, report.CommitSha);
        Assert.Equal("https://example.test/pr/7", report.PullRequestUrl);
        var published = Assert.Single(forge.Published);
        Assert.Equal("chore/auto-sync-202601010101", published.Branch);
        Assert.Equal(project.DefaultBranch, published.BaseBranch);
        Assert.Contains("CI is the gate", published.Body);
    }

    [Fact]
    public async Task Tick_AheadCheckout_PublishesTheFreshAutoSyncBranch()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Ready(ahead: 2));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Ready(ahead: 2),
            after: Ready(ahead: 2),
            created: ["chore/auto-sync-202601010102"],
            active: ["chore/auto-sync-202601010102"]));
        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-202601010102"));
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal("chore/auto-sync-202601010102", report.Branch);
        Assert.Single(forge.Published);
    }

    [Fact]
    public async Task Tick_NoRemote_ReportsNoRemoteWithoutPublishing()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Ready());
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.NoRemote,
            before: Ready(),
            after: Ready(),
            message: "No remote-tracking default branch exists."));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.NoRemote, report.State);
        Assert.Equal(0, forge.PublishCalls);
        Assert.Equal(0, forge.SupersedeCalls);
    }

    [Fact]
    public async Task Tick_StalePullRequest_IsSupersededBeforeTheReplacementIsPublished()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Ready(ahead: 1));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncPullRequestOpen,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            openPullRequests: ["origin/chore/auto-sync-202601010101"]));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            created: ["chore/auto-sync-202601020202"],
            active: ["chore/auto-sync-202601020202"]));

        var forge = new FakeForge();
        forge.SupersedeResults.Enqueue(new WorkerAutoSyncSupersedeResult(
            ["atrium-backup/chore-auto-sync-202601010101-202601020202"],
            ["https://example.test/pr/6"],
            ["chore/auto-sync-202601010101"]));
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-202601020202"));
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Superseded, report.State);
        Assert.Equal("chore/auto-sync-202601020202", report.Branch);
        Assert.Equal("https://example.test/pr/7", report.PullRequestUrl);
        Assert.Contains("chore/auto-sync-202601010101", report.SupersededBranches!);
        Assert.Contains("https://example.test/pr/6", report.SupersededPullRequests!);
        Assert.Contains(
            "atrium-backup/chore-auto-sync-202601010101-202601020202",
            report.BackupBranches!);
        Assert.Equal(2, checkout.SyncCalls);
        Assert.Equal(["supersede", "publish"], forge.Calls);
        var superseded = Assert.Single(forge.Superseded);
        Assert.Contains("origin/chore/auto-sync-202601010101", superseded.RemoteBranches);
    }

    [Fact]
    public async Task Tick_PublishFailure_IsSurfacedAsAFailedReportAndCanBeRetried()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Ready(ahead: 1));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            created: ["chore/auto-sync-202601010101"],
            active: ["chore/auto-sync-202601010101"]));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            created: ["chore/auto-sync-202601010101"],
            active: ["chore/auto-sync-202601010101"]));

        var forge = new FakeForge
        {
            PublishError = new ProjectSyncException("gh pr create failed: not authenticated")
        };
        var service = CreateService(checkout, forge);

        var failed = await service.RunTickAsync();

        var report = Assert.Single(failed.Reports);
        Assert.Equal(ProjectSyncState.Failed, report.State);
        Assert.Contains("gh pr create failed", report.Message);
        Assert.Contains("not authenticated", report.Error!);
        Assert.Equal(1, forge.PublishCalls);

        // A transient forge interruption is retried on the next tick, not hidden behind an old
        // success state.
        forge.PublishError = null;
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-202601010101"));
        var retried = await service.RunTickAsync();

        var recovered = Assert.Single(retried.Reports);
        Assert.Equal(ProjectSyncState.Published, recovered.State);
        Assert.Equal(2, forge.PublishCalls);
    }

    [Fact]
    public async Task Tick_SecondTickForTheSamePublishedHead_ReusesTheBranchAndPullRequest()
    {
        var project = await SeedProjectAsync();
        var checkout = new FakeCheckout(Ready(ahead: 1));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            created: ["chore/auto-sync-202601010101"],
            active: ["chore/auto-sync-202601010101"]));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.UpToDate,
            before: Ready(ahead: 1),
            after: Ready(ahead: 1),
            active: ["chore/auto-sync-202601010101"]));

        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-202601010101"));
        var service = CreateService(checkout, forge);

        var first = await service.RunTickAsync();
        var second = await service.RunTickAsync();

        Assert.Equal(ProjectSyncState.Published, Assert.Single(first.Reports).State);
        var report = Assert.Single(second.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal("https://example.test/pr/7", report.PullRequestUrl);
        Assert.Contains("Already published", report.Message);
        Assert.Equal(1, forge.PublishCalls);
        Assert.Single(forge.Published);
    }

    [Fact]
    public async Task Tick_ProjectWithAnActiveRun_IsSkippedWithoutTouchingTheCheckout()
    {
        var graph = await SeedTaskGraphAsync();
        var worker = NewWorker();
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;
            db.Workers.Add(worker);
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var checkout = new FakeCheckout(Ready(ahead: 1));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Busy, report.State);
        Assert.Contains("run is in flight", report.Message);
        Assert.Equal(0, checkout.InspectCalls);
        Assert.Equal(0, checkout.SyncCalls);
        Assert.Equal(0, forge.PublishCalls);
    }

    private static readonly DateTimeOffset RapidNow = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
    private const string SecondSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ThirdSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task Rapid_BelowThresholdWithQueuedWork_DoesNotPublishAndPersistsDurableBatchState()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-12);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var checkout = new FakeCheckout(Ready(2, oldest));
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, Ready(2, oldest), Ready(2, oldest)));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge, time);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Batching, report.State);
        Assert.Equal(PublishPolicy.Rapid, report.PublishPolicy);
        Assert.Equal(2, report.PendingCommitCount);
        Assert.Equal(oldest, report.OldestPendingCommitAt);
        Assert.Equal(oldest.AddMinutes(60), report.NextTriggerAt);
        Assert.Contains("waiting", report.WaitingReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([false], checkout.ReplaceFlags);
        Assert.Equal(0, forge.PublishCalls);
        Assert.Equal(0, forge.SupersedeCalls);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectSyncStates.AsNoTracking()
                .SingleAsync(state => state.ProjectId == project.Id);
            Assert.Equal(ProjectSyncState.Batching, row.State);
            Assert.Equal(PublishPolicy.Rapid, row.PublishPolicy);
            Assert.Equal(2, row.PendingCommitCount);
            Assert.Equal(oldest, row.OldestPendingCommitAt);
            Assert.NotNull(row.WaitingReason);
            Assert.Equal(oldest.AddMinutes(60), row.NextTriggerAt);
            Assert.Equal(RapidNow, row.OccurredAt);
        }

        var restartedStore = new ProjectSyncStateStore();
        var reloaded = await restartedStore.GetOrLoadAsync(
            Database.CreateFactory(),
            project.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(ProjectSyncState.Batching, reloaded!.State);
        Assert.Equal(2, reloaded.PendingCommitCount);
        Assert.Equal(oldest, reloaded.OldestPendingCommitAt);
    }

    [Fact]
    public async Task Rapid_CountThreshold_PublishesAtBatchBoundary_AndSameHeadIsIdempotent()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-5);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 3,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var before = Ready(3, oldest);
        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-rapid-1"],
            active: ["chore/auto-sync-rapid-1"]));
        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-rapid-1"));
        var service = CreateService(checkout, forge, time);

        var first = await service.RunTickAsync();

        var published = Assert.Single(first.Reports);
        Assert.Equal(ProjectSyncState.Published, published.State);
        Assert.Equal(PublishBatchTrigger.Count, published.LastTrigger);
        Assert.Equal("https://example.test/pr/7", published.PullRequestUrl);
        Assert.Equal([false, true], checkout.ReplaceFlags);
        Assert.Equal(1, forge.PublishCalls);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectSyncStates.AsNoTracking()
                .SingleAsync(state => state.ProjectId == project.Id);
            Assert.Equal(PublishBatchTrigger.Count, row.LastTrigger);
            Assert.Equal(3, row.PendingCommitCount);
            Assert.NotNull(row.LastPublishAt);
            Assert.NotNull(row.PullRequestUrl);
        }

        // A quiet tick for the same head reuses the open PR and never re-enters the boundary.
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        var second = await service.RunTickAsync();
        var reused = Assert.Single(second.Reports);
        Assert.Equal(ProjectSyncState.Published, reused.State);
        Assert.Contains("already covers this head", reused.Message);
        Assert.Equal([false, true, false], checkout.ReplaceFlags);
        Assert.Equal(1, forge.PublishCalls);
        Assert.Equal(0, forge.SupersedeCalls);
    }

    [Fact]
    public async Task Rapid_AgeThreshold_PublishesWhenOldestPendingCommitIsTooOld()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-61);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 10,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var before = Ready(1, oldest);
        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-age"],
            active: ["chore/auto-sync-age"]));
        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-age"));
        var service = CreateService(checkout, forge, time);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal(PublishBatchTrigger.Age, report.LastTrigger);
        Assert.Single(forge.Published);
    }

    [Fact]
    public async Task Rapid_IdleFlush_PublishesWhenQueueAndRunsAreQuiet()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-3);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60);
        var before = Ready(2, oldest);
        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-idle"],
            active: ["chore/auto-sync-idle"]));
        var forge = new FakeForge();
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-idle"));
        var service = CreateService(checkout, forge, time);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal(PublishBatchTrigger.IdleFlush, report.LastTrigger);
        Assert.Single(forge.Published);
    }

    [Fact]
    public async Task Rapid_PublishNow_ForcesBatchBelowThreshold_AndIsIdempotentWhenOpen()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-2);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var before = Ready(1, oldest);
        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge, time);

        var waiting = await service.RunTickAsync();
        Assert.Equal(ProjectSyncState.Batching, Assert.Single(waiting.Reports).State);

        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-manual"],
            active: ["chore/auto-sync-manual"]));
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-manual"));

        var published = await service.PublishNowAsync(project.Id, "human-actor");

        Assert.NotNull(published);
        Assert.Equal(ProjectSyncState.Published, published!.State);
        Assert.Equal(PublishBatchTrigger.Manual, published.LastTrigger);
        Assert.Equal(1, forge.PublishCalls);
        Assert.Equal([false, false, true], checkout.ReplaceFlags);
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectSyncStates.AsNoTracking()
                .SingleAsync(state => state.ProjectId == project.Id);
            Assert.Equal(PublishBatchTrigger.Manual, row.LastTrigger);
            Assert.Null(row.ManualPublishRequestedAt);
            Assert.Null(row.ManualPublishRequestedBy);
            Assert.NotNull(row.ManualPublishCompletedAt);
            Assert.Equal("https://example.test/pr/7", row.PullRequestUrl);
        }

        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        var second = await service.PublishNowAsync(project.Id, "human-actor");
        Assert.NotNull(second);
        Assert.Equal(ProjectSyncState.Published, second!.State);
        Assert.Contains("already covers this head", second.Message);
        Assert.Equal(1, forge.PublishCalls);
        Assert.Equal([false, false, true, false], checkout.ReplaceFlags);
    }

    [Fact]
    public async Task Rapid_OpenPullRequest_NewCommitsDoNotSupersedeUntilABatchBoundary()
    {
        var time = new ManualTimeProvider(RapidNow);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var t0 = RapidNow.AddMinutes(-30);
        var t1 = RapidNow.AddMinutes(-10);
        var t2 = RapidNow.AddMinutes(-5);
        var commits = new List<UnpublishedCommitInfo>
        {
            new(Head, t0),
            new(SecondSha, t1),
            new(ThirdSha, t2)
        };
        var before = Ready(3, t0, commits, head: ThirdSha);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSyncStates.Add(new ProjectSyncStateRecord
            {
                ProjectId = project.Id,
                WorkerId = project.DefaultWorkerId,
                State = ProjectSyncState.Published,
                Message = "published old head",
                OccurredAt = RapidNow.AddMinutes(-20),
                Branch = "chore/auto-sync-old",
                CommitSha = Head,
                PullRequestUrl = "https://example.test/pr/old",
                PublishPolicy = PublishPolicy.Rapid,
                PendingCommitCount = 1,
                LastTrigger = PublishBatchTrigger.Count,
                LastPublishAt = RapidNow.AddMinutes(-20),
                UpdatedAt = RapidNow.AddMinutes(-20)
            });
            await db.SaveChangesAsync();
        }

        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge, time);

        var waiting = await service.RunTickAsync();
        var batch = Assert.Single(waiting.Reports);

        Assert.Equal(ProjectSyncState.Batching, batch.State);
        Assert.Equal(2, batch.PendingCommitCount);
        Assert.Equal(t1, batch.OldestPendingCommitAt);
        Assert.Equal("chore/auto-sync-old", batch.Branch);
        Assert.Equal("https://example.test/pr/old", batch.PullRequestUrl);
        Assert.Equal([false], checkout.ReplaceFlags);
        Assert.Equal(0, forge.SupersedeCalls);
        Assert.Equal(0, forge.PublishCalls);

        // Manual Publish now is the batch boundary: only here is the old PR superseded and
        // backed up before the fresh branch is published.
        checkout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncPullRequestOpen,
            before,
            before,
            openPullRequests: ["origin/chore/auto-sync-old"]));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-new"],
            active: ["chore/auto-sync-new"]));
        forge.SupersedeResults.Enqueue(new WorkerAutoSyncSupersedeResult(
            ["atrium-backup/chore-auto-sync-old"],
            ["https://example.test/pr/old"],
            ["chore/auto-sync-old"]));
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-new"));

        var published = await service.PublishNowAsync(project.Id, "human");

        Assert.NotNull(published);
        Assert.Equal(ProjectSyncState.Superseded, published!.State);
        Assert.Equal("chore/auto-sync-new", published.Branch);
        Assert.Contains("chore/auto-sync-old", published.SupersededBranches!);
        Assert.Contains("https://example.test/pr/old", published.SupersededPullRequests!);
        Assert.Contains("atrium-backup/chore-auto-sync-old", published.BackupBranches!);
        Assert.Equal(["supersede", "publish"], forge.Calls);
        Assert.Equal([false, false, true, true], checkout.ReplaceFlags);
    }

    [Fact]
    public async Task Rapid_Restart_ReloadsDurableOpenPullRequestAndDoesNotPublishAgain()
    {
        var time = new ManualTimeProvider(RapidNow);
        var oldest = RapidNow.AddMinutes(-2);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 2,
            maxAgeMinutes: 60);
        await AddQueuedTaskAsync(project);
        var before = Ready(2, oldest);
        var firstCheckout = new FakeCheckout(before);
        firstCheckout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        firstCheckout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-restart"],
            active: ["chore/auto-sync-restart"]));
        var firstForge = new FakeForge();
        firstForge.PublishResults.Enqueue(PublishResult("chore/auto-sync-restart"));
        var firstService = CreateService(firstCheckout, firstForge, time);
        var first = await firstService.RunTickAsync();
        Assert.Equal(ProjectSyncState.Published, Assert.Single(first.Reports).State);

        // New service instance and a fresh in-memory store after a process restart.
        var secondCheckout = new FakeCheckout(before);
        secondCheckout.Results.Enqueue(Result(ProjectSyncOutcome.UpToDate, before, before));
        var secondForge = new FakeForge();
        var secondService = CreateService(
            secondCheckout,
            secondForge,
            time,
            new ProjectSyncStateStore());

        var second = await secondService.RunTickAsync();

        var report = Assert.Single(second.Reports);
        Assert.Equal(ProjectSyncState.Published, report.State);
        Assert.Equal("chore/auto-sync-restart", report.Branch);
        Assert.Equal("https://example.test/pr/7", report.PullRequestUrl);
        Assert.Contains("already covers this head", report.Message);
        Assert.Equal([false], secondCheckout.ReplaceFlags);
        Assert.Equal(0, secondForge.PublishCalls);
        Assert.Equal(0, secondForge.SupersedeCalls);
    }

    [Fact]
    public async Task Rapid_BusyProject_PublishNowRecordsTheRequestWithoutTouchingTheCheckout()
    {
        var time = new ManualTimeProvider(RapidNow);
        var project = await SeedProjectAsync(
            publishPolicy: PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60);
        await AddActiveRunAsync(project);
        var checkout = new FakeCheckout(Ready(1, RapidNow.AddMinutes(-1)));
        var forge = new FakeForge();
        var service = CreateService(checkout, forge, time);

        var report = await service.PublishNowAsync(project.Id, "human-actor");

        Assert.NotNull(report);
        Assert.Equal(ProjectSyncState.Busy, report!.State);
        Assert.Equal(0, checkout.InspectCalls);
        Assert.Equal(0, checkout.SyncCalls);
        Assert.Equal(0, forge.PublishCalls);
        await using var db = Database.CreateDbContext();
        var row = await db.ProjectSyncStates.AsNoTracking()
            .SingleAsync(state => state.ProjectId == project.Id);
        Assert.Equal(RapidNow, row.ManualPublishRequestedAt);
        Assert.Equal("human-actor", row.ManualPublishRequestedBy);
        Assert.Equal(ProjectSyncState.Busy, row.State);
    }

    [Fact]
    public async Task Stable_WithAnOpenRapidPullRequest_StillUsesTheExistingSupersedePath()
    {
        var time = new ManualTimeProvider(RapidNow);
        var project = await SeedProjectAsync(publishPolicy: PublishPolicy.Stable);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSyncStates.Add(new ProjectSyncStateRecord
            {
                ProjectId = project.Id,
                WorkerId = project.DefaultWorkerId,
                State = ProjectSyncState.Published,
                Message = "published from rapid",
                OccurredAt = RapidNow.AddMinutes(-20),
                Branch = "chore/auto-sync-old",
                CommitSha = Head,
                PullRequestUrl = "https://example.test/pr/old",
                PublishPolicy = PublishPolicy.Rapid,
                UpdatedAt = RapidNow.AddMinutes(-20)
            });
            await db.SaveChangesAsync();
        }

        var before = Ready(2, RapidNow.AddMinutes(-2));
        var checkout = new FakeCheckout(before);
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncPullRequestOpen,
            before,
            before,
            openPullRequests: ["origin/chore/auto-sync-old"]));
        checkout.Results.Enqueue(Result(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            before,
            created: ["chore/auto-sync-stable"],
            active: ["chore/auto-sync-stable"]));
        var forge = new FakeForge();
        forge.SupersedeResults.Enqueue(new WorkerAutoSyncSupersedeResult(
            ["atrium-backup/old"],
            ["https://example.test/pr/old"],
            ["chore/auto-sync-old"]));
        forge.PublishResults.Enqueue(PublishResult("chore/auto-sync-stable"));
        var service = CreateService(checkout, forge, time);

        var result = await service.RunTickAsync();

        var report = Assert.Single(result.Reports);
        Assert.Equal(ProjectSyncState.Superseded, report.State);
        Assert.Equal(PublishBatchTrigger.StableAhead, report.LastTrigger);
        Assert.Equal([true, true], checkout.ReplaceFlags);
        Assert.Equal(["supersede", "publish"], forge.Calls);
    }

    private ProjectSyncService CreateService(
        IProjectCheckoutSyncService checkout,
        FakeForge forge,
        TimeProvider? time = null,
        ProjectSyncStateStore? store = null,
        ProjectSyncOptions? syncOptions = null) =>
        new(
            Database.CreateFactory(),
            checkout,
            forge,
            store ?? new ProjectSyncStateStore(),
            time ?? TimeProvider.System,
            Options.Create(syncOptions ?? new ProjectSyncOptions { Enabled = true }),
            NullLogger<ProjectSyncService>.Instance);

    private async Task<TaskGraph> SeedTaskGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<Project> SeedProjectAsync(
        bool withWorker = true,
        string? repoPath = null,
        PublishPolicy publishPolicy = PublishPolicy.Stable,
        int minCommits = 5,
        int maxAgeMinutes = 60)
    {
        var project = new Project
        {
            Name = "sync-project-" + Guid.NewGuid().ToString("N"),
            RepoPath = repoPath ?? "/tmp/agentatrium-sync-tests",
            DefaultBranch = "dev",
            VerifyCommand = "true",
            PublishPolicy = publishPolicy,
            PublishBatchMinCommits = minCommits,
            PublishBatchMaxAgeMinutes = maxAgeMinutes,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var db = Database.CreateDbContext();
        if (withWorker)
        {
            var worker = NewWorker();
            db.Workers.Add(worker);
            project.DefaultWorkerId = worker.Id;
        }

        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    /// <summary>Adds a Ready queued task so a Rapid project is not idle-flushed.</summary>
    private async Task AddQueuedTaskAsync(Project project)
    {
        await using var db = Database.CreateDbContext();
        db.TaskItems.Add(new TaskItem
        {
            ProjectId = project.Id,
            Title = "queued work",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Ready
        });
        await db.SaveChangesAsync();
    }

    private async Task AddActiveRunAsync(Project project)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = "busy-role-" + suffix,
            AgentName = "busy-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = project.Id,
            Role = role,
            DisplayName = "Busy Agent",
            Initials = "BA",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            ProjectId = project.Id,
            Title = "busy task " + suffix,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running
        };
        db.AddRange(role, agent, task);
        await db.SaveChangesAsync();
        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static WorkerNode NewWorker() => new()
    {
        Name = "sync-worker-" + Guid.NewGuid().ToString("N"),
        TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
        LastSeenAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static ProjectCheckoutStatus Ready(
        int ahead = 0,
        DateTimeOffset? oldest = null,
        IReadOnlyList<UnpublishedCommitInfo>? commits = null,
        string? head = null) =>
        new(
            ProjectCheckoutState.Ready,
            "dev",
            "dev",
            head ?? Head,
            "refs/remotes/origin/dev",
            NextHead,
            ahead,
            0,
            null,
            oldest,
            commits);

    private static ProjectCheckoutStatus Diverged() =>
        new(
            ProjectCheckoutState.DivergedFromRemote,
            "dev",
            "dev",
            Head,
            "refs/remotes/origin/dev",
            NextHead,
            1,
            1,
            "diverged");

    private static ProjectSyncResult Result(
        ProjectSyncOutcome outcome,
        ProjectCheckoutStatus before,
        ProjectCheckoutStatus after,
        string? message = null,
        IReadOnlyList<string>? created = null,
        IReadOnlyList<string>? active = null,
        IReadOnlyList<string>? openPullRequests = null) =>
        new(
            outcome,
            outcome == ProjectSyncOutcome.AutoSyncPullRequestOpen
                ? ProjectSyncBlocker.AutoSyncPullRequestOpen
                : ProjectSyncBlocker.None,
            message,
            before,
            after,
            [],
            created ?? [],
            [],
            openPullRequests ?? [],
            [],
            active ?? []);

    private static WorkerAutoSyncPublishResult PublishResult(string branch) =>
        new(branch, "https://example.test/pr/7", 7, CreatedPullRequest: true, Pushed: true);

    /// <summary>
    /// Runs the real checkout sync against the toy repository. The hosted service normally reaches
    /// this through the worker command bridge; this adapter is the same production service without
    /// a live worker process, so the behind/ahead behaviour under test is real git, not a fake.
    /// </summary>
    private sealed class RealCheckout : IProjectCheckoutSyncService
    {
        private readonly GitWorktreeService _service =
            new(NullLogger<GitWorktreeService>.Instance);

        public Task<ProjectCheckoutStatus> InspectAsync(
            Project project,
            Guid? workerId,
            CancellationToken cancellationToken = default) =>
            _service.InspectCheckoutAsync(project, cancellationToken);

        public Task<ProjectSyncResult> SynchronizeAsync(
            Project project,
            bool replaceStaleAutoSyncBranches,
            Guid? workerId,
            CancellationToken cancellationToken = default) =>
            _service.SyncCheckoutAsync(project, replaceStaleAutoSyncBranches, cancellationToken);
    }

    private sealed class FakeCheckout(ProjectCheckoutStatus inspect) : IProjectCheckoutSyncService
    {
        public int InspectCalls { get; private set; }
        public int SyncCalls { get; private set; }
        public List<bool> ReplaceFlags { get; } = [];
        public Queue<ProjectSyncResult> Results { get; } = new();
        public Queue<ProjectCheckoutStatus> InspectResults { get; } = new();

        public Task<ProjectCheckoutStatus> InspectAsync(
            Project project,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            InspectCalls++;
            Assert.NotNull(workerId);
            return Task.FromResult(InspectResults.Count > 0 ? InspectResults.Dequeue() : inspect);
        }

        public Task<ProjectSyncResult> SynchronizeAsync(
            Project project,
            bool replaceStaleAutoSyncBranches,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            SyncCalls++;
            ReplaceFlags.Add(replaceStaleAutoSyncBranches);
            Assert.NotNull(workerId);
            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : throw new InvalidOperationException("No sync result queued."));
        }
    }

    private sealed class FakeForge : IAutoSyncForge
    {
        public List<string> Calls { get; } = [];
        public List<WorkerAutoSyncPublishRequest> Published { get; } = [];
        public List<WorkerAutoSyncSupersedeRequest> Superseded { get; } = [];
        public Queue<WorkerAutoSyncPublishResult> PublishResults { get; } = new();
        public Queue<WorkerAutoSyncSupersedeResult> SupersedeResults { get; } = new();
        public Exception? PublishError { get; set; }
        public int PublishCalls { get; private set; }
        public int SupersedeCalls { get; private set; }

        public Task<WorkerAutoSyncPublishResult> PublishAsync(
            Guid workerId,
            WorkerAutoSyncPublishRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("publish");
            PublishCalls++;
            Published.Add(request);
            if (PublishError is { } error)
            {
                throw error;
            }

            if (PublishResults.Count == 0)
            {
                throw new InvalidOperationException("No publish result queued.");
            }

            return Task.FromResult(PublishResults.Dequeue());
        }

        public Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
            Guid workerId,
            WorkerAutoSyncSupersedeRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("supersede");
            SupersedeCalls++;
            Superseded.Add(request);
            if (SupersedeResults.Count == 0)
            {
                throw new InvalidOperationException("No supersede result queued.");
            }

            return Task.FromResult(SupersedeResults.Dequeue());
        }
    }
}
