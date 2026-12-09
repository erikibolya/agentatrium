using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Infrastructure;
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
/// Drives the real maintenance HTTP endpoints on a loopback Kestrel host. The deployer contract is
/// Ready = 200, impossible-to-drain = 409 with the remaining work, and no silent restart.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class MaintenanceApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task DrainReturnsReadyOnlyWhenNoRunOrReviewerSessionRemains()
    {
        var graph = await SeedProjectAsync(WorkItemStatus.Ready);
        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/maintenance/drain",
            new MaintenanceDrainApiRequest("test", 30, true, "test deploy"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var status = await response.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(status);
        Assert.Equal("Ready", status.State);
        Assert.Equal(0, status.ActiveRunCount);
        Assert.Equal(0, status.ReviewerSessionCount);
        Assert.True(status.ClaimsBlocked);
        Assert.Contains(graph.Project.Id, status.PausedProjectIds);
        Assert.Equal([graph.Project.Id], status.InitialPausedProjectIds);
        Assert.NotNull(status.InstanceId);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Paused, loop.Status);
        Assert.Equal(LoopStopReason.PausedForDeploy, loop.StopReason);

        var statusResponse = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");
        Assert.NotNull(statusResponse);
        Assert.Equal("Ready", statusResponse.State);
        Assert.True(statusResponse.ClaimsBlocked);
        Assert.Equal([graph.Project.Id], statusResponse.PausedProjectIds);

        var resumed = await host.Client.PostAsJsonAsync(
            "/api/maintenance/resume",
            new MaintenanceActorApiRequest("test"));
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var resumedBody = await resumed.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(resumedBody);
        Assert.Equal("Resumed", resumedBody.State);
        Assert.False(resumedBody.ClaimsBlocked);
        // The live set is empty after the loop resumed; the drain row's initial snapshot stays.
        Assert.Empty(resumedBody.PausedProjectIds);
        Assert.Equal([graph.Project.Id], resumedBody.InitialPausedProjectIds);
        // The drain row's instanceId is its creator and is not replaced by a resume. The Holly gate
        // must not use it as a restart proof; startup recovery's resumedBy=startup is the marker.
        Assert.Equal(status.InstanceId, resumedBody.InstanceId);
        Assert.Equal("test", resumedBody.ResumedBy);

        await using var after = Database.CreateDbContext();
        Assert.Equal(
            LoopStatus.Running,
            (await after.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task DrainDeniesWithConflictAndRemainingWorkWhenAnActiveRunBlocksIt()
    {
        var graph = await SeedProjectAsync(WorkItemStatus.Running);
        Guid runId;
        await using (var db = Database.CreateDbContext())
        {
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/maintenance/drain",
            new MaintenanceDrainApiRequest("test", 1, true, "test deploy"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var status = await response.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(status);
        Assert.Equal("TimedOut", status.State);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Contains(status.RemainingWork, line => line.Contains(runId.ToString(), StringComparison.Ordinal));
        Assert.True(status.ClaimsBlocked);

        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Paused, loop.Status);
            Assert.Equal(LoopStopReason.PausedForDeploy, loop.StopReason);
        }

        var aborted = await host.Client.PostAsJsonAsync(
            "/api/maintenance/abort",
            new MaintenanceActorApiRequest("test"));
        Assert.Equal(HttpStatusCode.OK, aborted.StatusCode);
        var abortedBody = await aborted.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(abortedBody);
        Assert.Equal("Aborted", abortedBody.State);
        Assert.False(abortedBody.ClaimsBlocked);
        Assert.Empty(abortedBody.PausedProjectIds);

        await using var after = Database.CreateDbContext();
        Assert.Equal(
            LoopStatus.Running,
            (await after.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ARetriedDrainRenewsAStrandedDeadlineBeforeTheDeployerIsDenied()
    {
        // A3: a previous drain whose waiter died leaves a Draining row with an expired deadline.
        // A new deploy request must renew that budget; otherwise its first status poll writes
        // TimedOut and the deploy is denied with 409 even though nothing is draining.
        var graph = await SeedProjectAsync(WorkItemStatus.Running);
        Guid runId;
        Guid strandedId;
        await using (var db = Database.CreateDbContext())
        {
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;

            var now = DateTimeOffset.UtcNow;
            var stranded = new MaintenanceDrain
            {
                State = MaintenanceDrainState.Draining,
                Actor = "ci-previous",
                InstanceId = "previous-process",
                StartedAt = now.AddMinutes(-10),
                DeadlineAt = now.AddMinutes(-5),
                UpdatedAt = now.AddMinutes(-10),
                InitialActiveRunCount = 1,
                InitialReviewerSessionCount = 0,
                Message = "Stranded by a cancelled waiter.",
                PausedProjectIds = [graph.Project.Id]
            };
            db.MaintenanceDrains.Add(stranded);
            await db.SaveChangesAsync();
            strandedId = stranded.Id;
        }

        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/maintenance/drain",
            new MaintenanceDrainApiRequest("ci-retry", 30, false, "retry after a stranded drain"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var retried = await response.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(retried);
        Assert.Equal(nameof(MaintenanceDrainState.Draining), retried.State);
        Assert.Equal(strandedId, retried.DrainId);
        Assert.Equal("ci-retry", retried.Actor);
        Assert.True(retried.DeadlineAt > DateTimeOffset.UtcNow, "The retried drain must own a fresh budget.");
        Assert.Equal(1, retried.ActiveRunCount);
        Assert.True(retried.ClaimsBlocked);

        // The first status read must not turn the old deadline into TimedOut/409.
        var status = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");
        Assert.NotNull(status);
        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(strandedId, status.DrainId);
        Assert.Contains(runId, status.ActiveRuns.Select(run => run.RunId));
        Assert.True(status.DeadlineAt > DateTimeOffset.UtcNow);

        var aborted = await host.Client.PostAsJsonAsync(
            "/api/maintenance/abort",
            new MaintenanceActorApiRequest("ci-retry"));
        Assert.Equal(HttpStatusCode.OK, aborted.StatusCode);
        var abortedBody = await aborted.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(abortedBody);
        Assert.Equal(nameof(MaintenanceDrainState.Aborted), abortedBody.State);
        Assert.False(abortedBody.ClaimsBlocked);

        await using var after = Database.CreateDbContext();
        Assert.Equal(
            LoopStatus.Running,
            (await after.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task DrainWithoutWaitingIsReapedToReadyByTheDocumentedStatusPoll()
    {
        // POST drain {wait:false} returns 202 Draining and the deployer polls /status. Before the
        // status reconcile the row stayed Draining forever because only the waiting request ever
        // transitioned it, so claims and every paused loop were stranded.
        await SeedProjectAsync(WorkItemStatus.Ready);
        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/maintenance/drain",
            new MaintenanceDrainApiRequest("test", 30, false, "test deploy"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var started = await response.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(started);
        Assert.Equal("Draining", started.State);
        Assert.Equal(0, started.ActiveRunCount);
        Assert.True(started.ClaimsBlocked);

        var status = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");
        Assert.NotNull(status);
        Assert.Equal(nameof(MaintenanceDrainState.Ready), status.State);
        Assert.Equal(started.DrainId, status.DrainId);
        Assert.Equal(0, status.ActiveRunCount);
        Assert.Equal(0, status.ReviewerSessionCount);
        Assert.Empty(status.RemainingWork);
        Assert.True(status.ClaimsBlocked);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.MaintenanceDrains.AsNoTracking().SingleAsync();
            Assert.Equal(MaintenanceDrainState.Ready, row.State);
            Assert.NotNull(row.CompletedAt);
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Paused, loop.Status);
            Assert.Equal(LoopStopReason.PausedForDeploy, loop.StopReason);
        }

        // A second poll is idempotent and keeps the ready row.
        var again = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");
        Assert.NotNull(again);
        Assert.Equal(nameof(MaintenanceDrainState.Ready), again.State);
        Assert.Equal(started.DrainId, again.DrainId);

        // The drained deploy proceeds: resume releases the gate this process still holds.
        var resumed = await host.Client.PostAsJsonAsync(
            "/api/maintenance/resume",
            new MaintenanceActorApiRequest("test"));
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var resumedBody = await resumed.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(resumedBody);
        Assert.Equal("Resumed", resumedBody.State);
        Assert.False(resumedBody.ClaimsBlocked);

        await using var after = Database.CreateDbContext();
        Assert.Equal(
            LoopStatus.Running,
            (await after.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task StatusWithoutADrainIsIdleAndReportsLiveWork()
    {
        var graph = await SeedProjectAsync(WorkItemStatus.Review);
        await using (var db = Database.CreateDbContext())
        {
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
        }

        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var status = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");

        Assert.NotNull(status);
        Assert.Equal("Idle", status.State);
        Assert.False(status.ClaimsBlocked);
        // No drain row exists, so there is no creator instance to report.
        Assert.Null(status.InstanceId);
        Assert.Null(status.ResumedBy);
        Assert.Equal(1, status.ReviewerSessionCount);
        Assert.NotEmpty(status.RemainingWork);
    }

    [Fact]
    public async Task StatusReportsBlockedInsteadOfIdleWhileTheClaimGateIsClosedWithoutADrainRow()
    {
        // A9: with no drain row the status used to say Idle even when the in-process gate was
        // closed, so a client branching on the state believed work could be claimed. The typed
        // Blocked state keeps the HTTP projection honest, and resume is the documented release.
        await SeedProjectAsync(WorkItemStatus.Ready);
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        await using var host = await MaintenanceApiHost.StartAsync(Database, gate);

        var status = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");

        Assert.NotNull(status);
        Assert.Equal(nameof(MaintenanceStatusState.Blocked), status.State);
        Assert.True(status.ClaimsBlocked);
        Assert.True(status.IsBlocked);
        Assert.False(status.IsIdle);
        Assert.Null(status.DrainId);
        Assert.Contains("no deployment drain row", status.Message, StringComparison.OrdinalIgnoreCase);

        var resumed = await host.Client.PostAsJsonAsync(
            "/api/maintenance/resume",
            new MaintenanceActorApiRequest("test"));
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var resumedBody = await resumed.Content.ReadFromJsonAsync<MaintenanceStatusView>();
        Assert.NotNull(resumedBody);
        Assert.Equal(nameof(MaintenanceStatusState.Idle), resumedBody.State);
        Assert.True(resumedBody.IsIdle);
        Assert.False(resumedBody.IsBlocked);
        Assert.False(resumedBody.ClaimsBlocked);

        var after = await host.Client.GetFromJsonAsync<MaintenanceStatusView>(
            "/api/maintenance/status");
        Assert.NotNull(after);
        Assert.Equal(nameof(MaintenanceStatusState.Idle), after.State);
        Assert.False(after.ClaimsBlocked);
    }

    [Fact]
    public async Task MachineMaintenancePost_WithACrossSiteOrigin_StillUsesItsKeyBoundary()
    {
        // A8: the cookie API guard must never require a browser CSRF token from the deploy
        // surface. Even with an authenticated cookie and a cross-site provenance header, the
        // request is admitted by its deployment key (and refused without it).
        await SeedProjectAsync(WorkItemStatus.Ready);
        await using var host = await MaintenanceApiHost.StartAsync(Database);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/maintenance/drain")
        {
            Content = JsonContent.Create(
                new MaintenanceDrainApiRequest("ci-deploy", 30, false, "cross-site probe"))
        };
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var accepted = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        using var noKey = new HttpClient { BaseAddress = host.Client.BaseAddress };
        var deniedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/maintenance/abort")
        {
            Content = JsonContent.Create(new MaintenanceActorApiRequest("ci-deploy"))
        };
        deniedRequest.Headers.Add("Origin", "https://evil.example");
        var denied = await noKey.SendAsync(deniedRequest);

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    /// <summary>Seeds a project with one task and a Running loop, then applies the task status.</summary>
    private async Task<TaskGraph> SeedProjectAsync(WorkItemStatus taskStatus)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = taskStatus;
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = LoopStatus.Running,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            DeadlineAt = DateTimeOffset.UtcNow.AddHours(1),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }

    private sealed class MaintenanceApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private MaintenanceApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<MaintenanceApiHost> StartAsync(
            DatabaseHarness database,
            MaintenanceGate? gate = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.Configuration["Maintenance:ApiKey"] = "test-maintenance-key";
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var time = TimeProvider.System;
            gate ??= new MaintenanceGate();

            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(time);
            builder.Services.AddSingleton(new ProjectLoopStore(factory, time));
            builder.Services.AddSingleton(new MaintenanceDrainStore(factory, time));
            builder.Services.AddSingleton(gate);
            builder.Services.AddSingleton(new SupervisorSignal(time));
            builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            builder.Services.AddSingleton(new AtriumInstance(time));
            builder.Services.AddSingleton(Options.Create(new MaintenanceOptions
            {
                DrainTimeoutSeconds = 30,
                MaxDrainTimeoutSeconds = 60,
                PollMilliseconds = 25
            }));
            builder.Services.AddSingleton(sp => new MaintenanceCoordinator(
                factory,
                sp.GetRequiredService<ProjectLoopStore>(),
                sp.GetRequiredService<MaintenanceDrainStore>(),
                sp.GetRequiredService<MaintenanceGate>(),
                sp.GetRequiredService<SupervisorSignal>(),
                sp.GetRequiredService<SupervisorEvents>(),
                sp.GetRequiredService<AtriumInstance>(),
                sp.GetRequiredService<IOptions<MaintenanceOptions>>(),
                time,
                NullLogger<MaintenanceCoordinator>.Instance));

            var app = builder.Build();
            app.UseTestCookieAuthenticationAndApiCsrfGuard();
            app.MapMaintenanceApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add(MaintenanceApi.KeyHeader, "test-maintenance-key");
            return new MaintenanceApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
