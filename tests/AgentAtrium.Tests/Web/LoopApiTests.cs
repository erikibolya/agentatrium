using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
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

        public static async Task<LoopApiHost> StartAsync(DatabaseHarness database)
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
            builder.Services.AddScoped<LoopControlService>();

            var app = builder.Build();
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
