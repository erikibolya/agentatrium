using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Drives the real checkout/sync HTTP surface on a loopback Kestrel host: the reviewer preflight
/// reason is visible before a merge, and a stale remote auto-sync branch is a typed blocker that
/// still repairs local dev instead of leaving it behind.
/// </summary>
[Collection(DatabaseCollection.Name)]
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

        var remote = repo.RunGit("remote", "add", "origin", repo.Path);
        Assert.True(remote.Succeeded, remote.StandardError);
        Assert.True(repo.RunGit("update-ref", "refs/remotes/origin/dev", remoteSha).Succeeded);
        const string stale = "chore/auto-sync-202601010101";
        Assert.True(repo.RunGit("update-ref", $"refs/remotes/origin/{stale}", baseSha).Succeeded);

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

        public static async Task<ProjectSyncApiHost> StartAsync(DatabaseHarness database)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();

            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));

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
