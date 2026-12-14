using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Infrastructure;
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
/// Drives the real HTTP surface on a loopback Kestrel host. The host contains the same endpoint
/// mapping as the application but no supervisor worker, so the assertions compare the endpoint
/// payload with the durable row instead of racing a background tick.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class LoopApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task StartPauseResumeStop_ReturnsTheSameStateAsTheDatabase()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        await using var host = await LoopApiHost.StartAsync(Database);

        var initial = await host.Client.GetFromJsonAsync<LoopStatusResponse>(
            $"/api/loop/{graph.Project.Id}");
        Assert.NotNull(initial);
        Assert.Equal("Stopped", initial.Status);
        Assert.Equal(1, initial.ReadyCount);

        var started = await PostAsync(host.Client, graph.Project.Id, "start");
        Assert.Equal("Running", started.Status);
        await AssertPersistedAsync(graph.Project.Id, LoopStatus.Running, started);

        var paused = await PostAsync(host.Client, graph.Project.Id, "pause");
        Assert.Equal("Paused", paused.Status);
        Assert.Equal("PausedByHuman", paused.StopReason);
        await AssertPersistedAsync(graph.Project.Id, LoopStatus.Paused, paused);

        var resumed = await PostAsync(host.Client, graph.Project.Id, "resume");
        Assert.Equal("Running", resumed.Status);
        Assert.Null(resumed.StopReason);
        await AssertPersistedAsync(graph.Project.Id, LoopStatus.Running, resumed);

        var stopped = await PostAsync(host.Client, graph.Project.Id, "stop");
        Assert.Equal("Stopped", stopped.Status);
        Assert.Equal("StoppedByHuman", stopped.StopReason);
        Assert.Equal("Stopped by human from the board.", stopped.StopDetail);
        await AssertPersistedAsync(graph.Project.Id, LoopStatus.Stopped, stopped);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStopReason.StoppedByHuman, row.StopReason);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    [Fact]
    public async Task InvalidTransition_ReturnsConflictAndKeepsThePersistedRow()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await using var host = await LoopApiHost.StartAsync(Database);

        var response = await host.Client.PostAsync($"/api/loop/{graph.Project.Id}/start", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<LoopErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("invalid_state", error.Error);
        Assert.Contains("Cannot start", error.Message);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ReviewMode_SwitchesBetweenHumanAndAutonomousAndRejectsUnknownModes()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        await using var host = await LoopApiHost.StartAsync(Database);

        var initial = await host.Client.GetFromJsonAsync<LoopStatusResponse>(
            $"/api/loop/{graph.Project.Id}");
        Assert.NotNull(initial);
        Assert.Equal("Human", initial.ReviewMode);

        var autonomous = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("autonomous"));
        Assert.Equal(HttpStatusCode.OK, autonomous.StatusCode);
        var autonomousBody = await autonomous.Content.ReadFromJsonAsync<LoopStatusResponse>();
        Assert.NotNull(autonomousBody);
        Assert.Equal("Autonomous", autonomousBody.ReviewMode);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                ReviewMode.Autonomous,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }

        var human = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("human"));
        Assert.Equal(HttpStatusCode.OK, human.StatusCode);
        var humanBody = await human.Content.ReadFromJsonAsync<LoopStatusResponse>();
        Assert.NotNull(humanBody);
        Assert.Equal("Human", humanBody.ReviewMode);

        var invalid = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("whatever"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var invalidExpected = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("human", "whatever"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidExpected.StatusCode);
    }

    [Fact]
    public async Task ReviewMode_ConditionalSwitch_AppliesThePromisedModeAndRejectsAStaleExpectedMode()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        await using var host = await LoopApiHost.StartAsync(Database);

        // The panel rendered Human and its button promised autonomy, so the body carries the
        // desired mode and the mode it rendered from.
        var autonomous = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("autonomous", "human"));
        Assert.Equal(HttpStatusCode.OK, autonomous.StatusCode);
        var autonomousBody = await autonomous.Content.ReadFromJsonAsync<LoopStatusResponse>();
        Assert.NotNull(autonomousBody);
        Assert.Equal("Autonomous", autonomousBody.ReviewMode);

        // Another admin switches it back after this panel rendered Autonomous.
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ReviewMode = ReviewMode.Human;
            await db.SaveChangesAsync();
        }

        // The pending click wants human and expects autonomous; the other admin got there first.
        var stale = await host.Client.PostAsJsonAsync(
            $"/api/loop/{graph.Project.Id}/review-mode",
            new ReviewModeRequest("human", "autonomous"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var error = await stale.Content.ReadFromJsonAsync<LoopErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("conflict", error.Error);
        Assert.Contains("review mode changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Human approval", error.Message);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                ReviewMode.Human,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }
    }

    [Fact]
    public async Task CrossSiteStateChange_IsRefusedBeforeTheLoopTransition_WhileSameOriginIsAccepted()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        await using var host = await LoopApiHost.StartAsync(Database);

        var crossSite = new HttpRequestMessage(HttpMethod.Post, $"/api/loop/{graph.Project.Id}/start");
        crossSite.Headers.Add("Origin", "https://evil.example");
        var rejected = await host.Client.SendAsync(crossSite);

        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<AtriumApiCsrfError>();
        Assert.NotNull(error);
        Assert.Equal(AtriumApiCsrfGuard.ErrorCode, error!.Error);

        await using (var db = Database.CreateDbContext())
        {
            // The handler never ran: the loop is still stopped, not merely forbidden afterward.
            Assert.Equal(
                LoopStatus.Stopped,
                (await db.ProjectLoops.AsNoTracking().SingleAsync()).Status);
        }

        var sameOrigin = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/loop/{graph.Project.Id}/start");
        sameOrigin.Headers.Add(
            "Origin",
            host.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        var accepted = await host.Client.SendAsync(sameOrigin);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await using var after = Database.CreateDbContext();
        Assert.Equal(
            LoopStatus.Running,
            (await after.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task UnknownProject_ReturnsNotFoundForReadsAndActions()
    {
        await using var host = await LoopApiHost.StartAsync(Database);
        var projectId = Guid.NewGuid();

        var read = await host.Client.GetAsync($"/api/loop/{projectId}");
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);

        var action = await host.Client.PostAsync($"/api/loop/{projectId}/start", null);
        Assert.Equal(HttpStatusCode.NotFound, action.StatusCode);

        var error = await action.Content.ReadFromJsonAsync<LoopErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("project_not_found", error.Error);
    }

    [Fact]
    public async Task GlobalConcurrencySettingsEndpoint_IsGone_AndCapacityComesFromTheRoster()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        await using var host = await LoopApiHost.StartAsync(Database);

        var read = await host.Client.GetAsync("/api/loop/settings");
        Assert.True(
            read.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Expected no settings endpoint, got {(int)read.StatusCode}.");

        var write = await host.Client.PutAsJsonAsync(
            "/api/loop/settings",
            new { maxConcurrentRuns = 4 });
        Assert.True(
            write.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Expected no settings endpoint, got {(int)write.StatusCode}.");

        var status = await host.Client.GetFromJsonAsync<LoopStatusResponse>(
            $"/api/loop/{graph.Project.Id}");
        Assert.NotNull(status);
        Assert.Equal(1, status.Capacity);
        Assert.Equal(1, status.ProjectCapacity);
        var role = Assert.Single(status.Roles);
        Assert.Equal(graph.Role.Name, role.Role);
        Assert.Equal(1, role.Agents);
        Assert.Equal(0, role.Busy);
        Assert.Equal(1, role.Available);
        Assert.Equal(1, status.Worker.Capacity);
    }

    [Fact]
    public async Task TwoAdmins_StartAndStop_RecordTheirAccountIdsAsTheLoopActor()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        var first = await SeedAccountAsync(AccountRole.Admin, "Ada Admin");
        var second = await SeedAccountAsync(AccountRole.Admin, "Grace Admin");
        var current = new MutableCurrentAccount(first.Id);
        await using var host = await LoopApiHost.StartAsync(Database, current);

        var started = await PostAsync(host.Client, graph.Project.Id, "start");
        Assert.Equal(first.Id.ToString("N"), started.UpdatedBy);

        current.AccountId = second.Id;
        var stopped = await PostAsync(host.Client, graph.Project.Id, "stop");
        Assert.Equal(second.Id.ToString("N"), stopped.UpdatedBy);
        Assert.Equal($"Stopped by {second.Id:N} from the board.", stopped.StopDetail);
        Assert.NotEqual(started.UpdatedBy, stopped.UpdatedBy);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(second.Id.ToString("N"), row.UpdatedBy);
    }

    [Fact]
    public async Task NonAdmin_Start_ReturnsForbiddenAndKeepsTheLoopRow()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        var member = await SeedAccountAsync(AccountRole.User, "Member");
        await AddMembershipAsync(graph.Project.Id, member.Id);
        var current = new MutableCurrentAccount(member.Id);
        await using var host = await LoopApiHost.StartAsync(Database, current);

        var response = await host.Client.PostAsync($"/api/loop/{graph.Project.Id}/start", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    private static async Task<LoopStatusResponse> PostAsync(
        HttpClient client,
        Guid projectId,
        string action)
    {
        var response = await client.PostAsync($"/api/loop/{projectId}/{action}", null);
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<LoopStatusResponse>();
        Assert.NotNull(status);
        return status;
    }

    private async Task AssertPersistedAsync(
        Guid projectId,
        LoopStatus expectedStatus,
        LoopStatusResponse response)
    {
        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync(loop => loop.ProjectId == projectId);

        Assert.Equal(expectedStatus, row.Status);
        Assert.Equal(response.Status, row.Status.ToString());
        Assert.Equal(response.StopReason, row.StopReason?.ToString());
        Assert.Equal(response.StopDetail, row.StopDetail);
        Assert.Equal(response.StartedAt, row.StartedAt);
        Assert.Equal(response.DeadlineAt, row.DeadlineAt);
        Assert.Equal(response.UpdatedAt, row.UpdatedAt);
        Assert.Equal(response.UpdatedBy, row.UpdatedBy);
    }

    private async Task<TaskGraph> SeedGraphAsync(LoopStatus status)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<Account> SeedAccountAsync(AccountRole role, string displayName)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = displayName,
            Email = $"{suffix}@example.test",
            NormalizedEmail = $"{suffix}@example.test",
            PasswordHash = "not-used-by-this-test",
            SecurityStamp = suffix,
            Role = role,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task AddMembershipAsync(Guid projectId, Guid accountId)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = accountId,
            CanReview = false
        });
        await db.SaveChangesAsync();
    }

    private sealed class LoopApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private LoopApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<LoopApiHost> StartAsync(
            DatabaseHarness database,
            ICurrentAccount? currentAccount = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var time = TimeProvider.System;

            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(time);
            builder.Services.AddSingleton(new ProjectLoopStore(factory, time));
            builder.Services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
            builder.Services.AddSingleton(new SupervisorState(time));
            builder.Services.AddSingleton(new SupervisorSignal(time));
            builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            if (currentAccount is not null)
            {
                builder.Services.AddSingleton(currentAccount);
                builder.Services.AddScoped<IProjectAccess>(
                    _ => new ProjectAccessService(factory, currentAccount));
            }

            builder.Services.AddScoped<LoopControlService>();

            var app = builder.Build();
            app.UseTestCookieAuthenticationAndApiCsrfGuard();
            app.MapLoopApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new LoopApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
