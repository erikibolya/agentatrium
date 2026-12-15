using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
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

    private ProjectSyncService CreateService(
        IProjectCheckoutSyncService checkout,
        FakeForge forge) =>
        new(
            Database.CreateFactory(),
            checkout,
            forge,
            new ProjectSyncStateStore(),
            TimeProvider.System,
            Options.Create(new ProjectSyncOptions { Enabled = true }),
            NullLogger<ProjectSyncService>.Instance);

    private async Task<TaskGraph> SeedTaskGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<Project> SeedProjectAsync(bool withWorker = true, string? repoPath = null)
    {
        var project = new Project
        {
            Name = "sync-project-" + Guid.NewGuid().ToString("N"),
            RepoPath = repoPath ?? "/tmp/agentatrium-sync-tests",
            DefaultBranch = "dev",
            VerifyCommand = "true",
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

    private static WorkerNode NewWorker() => new()
    {
        Name = "sync-worker-" + Guid.NewGuid().ToString("N"),
        TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
        LastSeenAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static ProjectCheckoutStatus Ready(int ahead = 0) =>
        new(
            ProjectCheckoutState.Ready,
            "dev",
            "dev",
            Head,
            ahead > 0 ? "refs/remotes/origin/dev" : "refs/remotes/origin/dev",
            NextHead,
            ahead,
            0,
            null);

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
        public Queue<ProjectSyncResult> Results { get; } = new();

        public Task<ProjectCheckoutStatus> InspectAsync(
            Project project,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            InspectCalls++;
            Assert.NotNull(workerId);
            return Task.FromResult(inspect);
        }

        public Task<ProjectSyncResult> SynchronizeAsync(
            Project project,
            bool replaceStaleAutoSyncBranches,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            SyncCalls++;
            Assert.True(replaceStaleAutoSyncBranches);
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
