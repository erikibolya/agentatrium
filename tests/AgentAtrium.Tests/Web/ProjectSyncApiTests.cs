using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Drives the real checkout/sync HTTP surface on a loopback Kestrel host: the reviewer preflight
/// reason is visible before a merge, and a stale remote auto-sync branch is a typed blocker that
/// still repairs local dev instead of leaving it behind.
/// </summary>
[Collection(DatabaseCollectionB.Name)]
public sealed class ProjectSyncApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CheckoutAndSync_ExposeTheTypedStateAndTheStaleRemoteAutoSyncBlocker()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.WriteFile("remote-only.txt", "remote\n");
        Assert.True(repo.Commit("chore: remote change").Succeeded);
        var remoteSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        Assert.True(repo.RunGit("reset", "--hard", baseSha).Succeeded);
        repo.WriteFile("local-only.txt", "local\n");
        Assert.True(repo.Commit("chore: local change").Succeeded);

        repo.AddBareOrigin();
        var basePush = repo.PushToOrigin(baseSha, ToyRepoFixture.BaseBranch);
        Assert.True(basePush.Succeeded, basePush.StandardError);
        var remotePush = repo.PushToOrigin(remoteSha, ToyRepoFixture.BaseBranch);
        Assert.True(remotePush.Succeeded, remotePush.StandardError);
        const string stale = "chore/auto-sync-202601010101";
        var stalePush = repo.PushToOrigin(baseSha, stale);
        Assert.True(stalePush.Succeeded, stalePush.StandardError);
        var fetch = repo.FetchOrigin();
        Assert.True(fetch.Succeeded, fetch.StandardError);

        var project = new Project
        {
            Name = "checkout-sync-api",
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.VerifyCommandLine,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        await using var host = await ProjectSyncApiHost.StartAsync(Database);

        var before = await host.Client.GetFromJsonAsync<ProjectCheckoutResponse>(
            $"/api/projects/{project.Id}/checkout");
        Assert.NotNull(before);
        Assert.Equal("DivergedFromRemote", before.State);
        Assert.False(before.Ready);
        Assert.Equal(1, before.Ahead);
        Assert.Equal(1, before.Behind);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/projects/{project.Id}/sync",
            new ProjectSyncRequest(ReplaceStaleAutoSyncBranches: true));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var sync = await response.Content.ReadFromJsonAsync<ProjectSyncResponse>();
        Assert.NotNull(sync);
        Assert.False(sync.Succeeded);
        Assert.Equal("AutoSyncPullRequestOpen", sync.Outcome);
        Assert.Equal("AutoSyncPullRequestOpen", sync.Blocker);
        Assert.Contains($"origin/{stale}", sync.OpenPullRequestBranches);
        Assert.Contains($"origin/{stale}", sync.Message);
        Assert.Equal("DivergedFromRemote", sync.Before.State);
        Assert.Equal("Ready", sync.After.State);
        Assert.Equal(0, sync.After.Behind);

        // Local dev was repaired even though the forge still names an old auto-sync branch, and no
        // second local auto-sync branch was created while the old PR may still be open.
        var after = await host.Client.GetFromJsonAsync<ProjectCheckoutResponse>(
            $"/api/projects/{project.Id}/checkout");
        Assert.NotNull(after);
        Assert.Equal("Ready", after.State);
        Assert.True(after.Ahead >= 1);
        Assert.Equal(0, after.Behind);
        Assert.True(File.Exists(Path.Combine(repo.Path, "remote-only.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "local-only.txt")));
        Assert.DoesNotContain(
            "chore/auto-sync-",
            repo.RunGit("branch", "--list", "chore/auto-sync-*", "--format=%(refname:short)")
                .StandardOutput);
    }

    [Fact]
    public async Task SyncState_ExposesThePlatformsTypedLastResult()
    {
        var worker = new WorkerNode
        {
            Name = "sync-state-worker",
            TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
            LastSeenAt = DateTimeOffset.UtcNow
        };
        var project = new Project
        {
            Name = "checkout-sync-state",
            RepoPath = "/tmp/agentatrium-sync-state",
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(worker);
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var store = new ProjectSyncStateStore();
        store.Record(new ProjectSyncReport(
            project.Id,
            worker.Id,
            ProjectSyncState.Published,
            "Pushed 'chore/auto-sync-202601010101' and opened its auto-sync pull request.",
            DateTimeOffset.UtcNow,
            new ProjectCheckoutStatus(
                ProjectCheckoutState.Ready,
                "dev",
                "dev",
                "1111111111111111111111111111111111111111",
                "refs/remotes/origin/dev",
                "2222222222222222222222222222222222222222",
                1,
                0,
                null),
            "chore/auto-sync-202601010101",
            "1111111111111111111111111111111111111111",
            "https://example.test/pr/7"));

        await using var host = await ProjectSyncApiHost.StartAsync(Database, store);

        var response = await host.Client.GetFromJsonAsync<ProjectSyncStateResponse>(
            $"/api/projects/{project.Id}/sync-state");

        Assert.NotNull(response);
        Assert.Equal(project.Id, response.ProjectId);
        Assert.Equal(worker.Id, response.WorkerId);
        Assert.Equal("Published", response.State);
        Assert.Equal("chore/auto-sync-202601010101", response.Branch);
        Assert.Equal("https://example.test/pr/7", response.PullRequestUrl);
        Assert.Equal("Ready", response.Checkout?.State);
        Assert.Equal(1, response.Checkout?.Ahead);
    }

    [Fact]
    public async Task SyncState_ReportsNoWorkerAndIdleWithoutInventingAResult()
    {
        var noWorker = new Project
        {
            Name = "checkout-sync-no-worker",
            RepoPath = "/tmp/agentatrium-sync-none",
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var worker = new WorkerNode
        {
            Name = "sync-state-idle-worker",
            TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
            LastSeenAt = DateTimeOffset.UtcNow
        };
        var idle = new Project
        {
            Name = "checkout-sync-idle",
            RepoPath = "/tmp/agentatrium-sync-idle",
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(worker);
            db.Projects.AddRange(noWorker, idle);
            await db.SaveChangesAsync();
        }

        await using var host = await ProjectSyncApiHost.StartAsync(Database);

        var noWorkerState = await host.Client.GetFromJsonAsync<ProjectSyncStateResponse>(
            $"/api/projects/{noWorker.Id}/sync-state");
        Assert.NotNull(noWorkerState);
        Assert.Equal("NoWorker", noWorkerState.State);
        Assert.Null(noWorkerState.OccurredAt);

        var idleState = await host.Client.GetFromJsonAsync<ProjectSyncStateResponse>(
            $"/api/projects/{idle.Id}/sync-state");
        Assert.NotNull(idleState);
        Assert.Equal("Idle", idleState.State);
        Assert.Null(idleState.OccurredAt);
    }

    [Fact]
    public async Task PublishNow_ForcesPendingBatch_IsIdempotentWhenOpen_AndSurvivesRestart()
    {
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var oldest = now.AddMinutes(-3);
        var worker = new WorkerNode
        {
            Name = "publish-now-worker",
            TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
            LastSeenAt = now
        };
        var project = new Project
        {
            Name = "publish-now-api",
            RepoPath = "/tmp/agentatrium-publish-now",
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            PublishPolicy = PublishPolicy.Rapid,
            PublishBatchMinCommits = 5,
            PublishBatchMaxAgeMinutes = 60,
            CreatedAt = now
        };
        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(worker);
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var before = new ProjectCheckoutStatus(
            ProjectCheckoutState.Ready,
            "dev",
            "dev",
            "1111111111111111111111111111111111111111",
            "refs/remotes/origin/dev",
            "2222222222222222222222222222222222222222",
            1,
            0,
            null,
            oldest);
        var checkout = new FakeApiCheckout(before);
        checkout.Results.Enqueue(ApiResult(ProjectSyncOutcome.UpToDate, before));
        checkout.Results.Enqueue(ApiResult(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            created: ["chore/auto-sync-publish-now"],
            active: ["chore/auto-sync-publish-now"]));
        var forge = new FakeApiForge();
        forge.PublishResults.Enqueue(new WorkerAutoSyncPublishResult(
            "chore/auto-sync-publish-now",
            "https://example.test/pr/77",
            77,
            CreatedPullRequest: true,
            Pushed: true));
        var store = new ProjectSyncStateStore();
        var time = new FixedApiTimeProvider(now);

        await using (var host = await ProjectSyncApiHost.StartAsync(
            Database,
            store,
            checkout,
            forge,
            time))
        {
            var response = await host.Client.PostAsync(
                $"/api/projects/{project.Id}/publish-now",
                content: null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<ProjectSyncStateResponse>();
            Assert.NotNull(body);
            Assert.Equal("Published", body!.State);
            Assert.Equal("Rapid", body.PublishPolicy);
            Assert.Equal(PublishBatchTrigger.Manual.ToString(), body.LastTrigger);
            Assert.Equal(1, body.PendingCommitCount);
            Assert.Equal(oldest, body.OldestPendingCommitAt);
            Assert.Equal("https://example.test/pr/77", body.PullRequestUrl);
            Assert.Equal(1, forge.PublishCalls);
            Assert.Equal([false, true], checkout.ReplaceFlags);

            // Second click with the same open head is idempotent: no supersede, no new PR.
            checkout.Results.Enqueue(ApiResult(ProjectSyncOutcome.UpToDate, before));
            var again = await host.Client.PostAsync(
                $"/api/projects/{project.Id}/publish-now",
                content: null);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            var second = await again.Content.ReadFromJsonAsync<ProjectSyncStateResponse>();
            Assert.NotNull(second);
            Assert.Equal("Published", second!.State);
            Assert.Contains("already covers this head", second.Message);
            Assert.Equal(1, forge.PublishCalls);
            Assert.Equal(0, forge.SupersedeCalls);
        }

        // A fresh host and store only have the durable row: batch state survives restart.
        await using (var restarted = await ProjectSyncApiHost.StartAsync(
            Database,
            new ProjectSyncStateStore()))
        {
            var durable = await restarted.Client.GetFromJsonAsync<ProjectSyncStateResponse>(
                $"/api/projects/{project.Id}/sync-state");
            Assert.NotNull(durable);
            Assert.Equal("Published", durable!.State);
            Assert.Equal("Rapid", durable.PublishPolicy);
            Assert.Equal(1, durable.PendingCommitCount);
            Assert.Equal(oldest, durable.OldestPendingCommitAt);
            Assert.Equal("https://example.test/pr/77", durable.PullRequestUrl);
        }
    }

    private static ProjectSyncResult ApiResult(
        ProjectSyncOutcome outcome,
        ProjectCheckoutStatus checkout,
        IReadOnlyList<string>? created = null,
        IReadOnlyList<string>? active = null) =>
        new(
            outcome,
            ProjectSyncBlocker.None,
            null,
            checkout,
            checkout,
            [],
            created ?? [],
            [],
            [],
            [],
            active ?? []);

    private sealed class FakeApiCheckout(ProjectCheckoutStatus inspect) : IProjectCheckoutSyncService
    {
        public Queue<ProjectSyncResult> Results { get; } = new();
        public List<bool> ReplaceFlags { get; } = [];

        public Task<ProjectCheckoutStatus> InspectAsync(
            Project project,
            Guid? workerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(inspect);

        public Task<ProjectSyncResult> SynchronizeAsync(
            Project project,
            bool replaceStaleAutoSyncBranches,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            ReplaceFlags.Add(replaceStaleAutoSyncBranches);
            return Task.FromResult(Results.Dequeue());
        }
    }

    private sealed class FakeApiForge : IAutoSyncForge
    {
        public Queue<WorkerAutoSyncPublishResult> PublishResults { get; } = new();
        public int PublishCalls { get; private set; }
        public int SupersedeCalls { get; private set; }

        public Task<WorkerAutoSyncPublishResult> PublishAsync(
            Guid workerId,
            WorkerAutoSyncPublishRequest request,
            CancellationToken cancellationToken = default)
        {
            PublishCalls++;
            return Task.FromResult(PublishResults.Dequeue());
        }

        public Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
            Guid workerId,
            WorkerAutoSyncSupersedeRequest request,
            CancellationToken cancellationToken = default)
        {
            SupersedeCalls++;
            throw new InvalidOperationException("Supersede was not expected in this test.");
        }
    }

    private sealed class FixedApiTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ProjectSyncApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private ProjectSyncApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<ProjectSyncApiHost> StartAsync(
            DatabaseHarness database,
            ProjectSyncStateStore? syncState = null,
            IProjectCheckoutSyncService? checkout = null,
            IAutoSyncForge? forge = null,
            TimeProvider? time = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var store = syncState ?? new ProjectSyncStateStore();

            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));
            builder.Services.AddSingleton(store);
            if (checkout is not null && forge is not null)
            {
                builder.Services.AddSingleton(new ProjectSyncService(
                    factory,
                    checkout,
                    forge,
                    store,
                    time ?? TimeProvider.System,
                    Options.Create(new ProjectSyncOptions { Enabled = true }),
                    NullLogger<ProjectSyncService>.Instance));
            }

            var app = builder.Build();
            app.MapProjectSyncApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new ProjectSyncApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
