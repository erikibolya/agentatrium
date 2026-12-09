using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Api;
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
/// Drives the real autonomy HTTP surface on a loopback Kestrel host. The host maps the same
/// endpoints as the application but has no background worker, so the assertions compare the API
/// payload with the durable session, proposal and task rows.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AutonomyApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task StartStatusStop_RoundTripsThroughTheApiAndPersistsTheSession()
    {
        var graph = await SeedProjectAsync(ReviewMode.Human);
        await using var host = await AutonomyApiHost.StartAsync(Database, Now);

        var start = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/start",
            new AutonomyStartRequest("Improve the board.", 30, 1, 10m));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var started = await start.Content.ReadFromJsonAsync<AutonomyStatusResponse>();
        Assert.NotNull(started);
        Assert.Equal("Human", started.ReviewMode);
        Assert.NotNull(started.ActiveSession);
        Assert.Equal("WaitingForDecision", started.ActiveSession!.Status);
        Assert.Equal(1, started.ActiveSession.ProposalCount);
        Assert.Equal(1, started.ActiveSession.MaxProposals);

        var sessionId = started.ActiveSession.Id;
        var status = await host.Client.GetFromJsonAsync<AutonomyStatusResponse>(
            $"/api/autonomy/{graph.Project.Id}");
        Assert.NotNull(status);
        Assert.Equal(sessionId, status.ActiveSession!.Id);
        Assert.Equal("Running", status.LoopStatus);

        var statusAlias = await host.Client.GetFromJsonAsync<AutonomyStatusResponse>(
            $"/api/autonomy/{graph.Project.Id}/status");
        Assert.NotNull(statusAlias);
        Assert.Equal(sessionId, statusAlias.ActiveSession!.Id);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
            Assert.Equal(sessionId, session.Id);
            Assert.Equal(AutonomySessionStatus.WaitingForDecision, session.Status);
            Assert.Equal(30, (session.EndsAt!.Value - session.ScheduledFor).TotalMinutes);

            var proposal = await db.AutonomyProposals.AsNoTracking().SingleAsync();
            Assert.Equal(sessionId, proposal.SessionId);
            Assert.Equal(AutonomyProposalStatus.Submitted, proposal.Status);

            var goal = await db.TaskItems.AsNoTracking().SingleAsync();
            Assert.Equal(sessionId, goal.AutonomySessionId);
            Assert.Equal(proposal.Id, goal.AutonomyProposalId);
            Assert.Equal(AutonomyWorkScope.ForSession(sessionId), goal.WorkScope);
            Assert.Equal("Orchestrator", graph.Role.Name);
        }

        var stop = await host.Client.PostAsync($"/api/autonomy/{graph.Project.Id}/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        var stopped = await stop.Content.ReadFromJsonAsync<AutonomyStatusResponse>();
        Assert.NotNull(stopped);
        Assert.Null(stopped.ActiveSession);
        var cancelled = Assert.Single(stopped.RecentSessions);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal("StoppedByHuman", cancelled.StopReason);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
            Assert.Equal(AutonomySessionStatus.Cancelled, session.Status);
            Assert.Equal(AutonomyStopReason.StoppedByHuman, session.StopReason);
        }

        var secondStop = await host.Client.PostAsync($"/api/autonomy/{graph.Project.Id}/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, secondStop.StatusCode);
        var error = await secondStop.Content.ReadFromJsonAsync<AutonomyErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("invalid_state", error.Error);
    }

    [Fact]
    public async Task AutonomousReviewMode_ReturnsConflictAndPersistsTheRefusalWithoutChangingTheMode()
    {
        var graph = await SeedProjectAsync(ReviewMode.Autonomous);
        await using var host = await AutonomyApiHost.StartAsync(Database, Now);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/start",
            new AutonomyStartRequest("Improve the board.", null, null, null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AutonomyErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("autonomy_requires_human_review", error.Error);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, error.Message);
        Assert.NotNull(error.SessionId);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
            Assert.Equal(error.SessionId, session.Id);
            Assert.Equal(AutonomySessionStatus.Skipped, session.Status);
            Assert.Equal(AutonomyStopReason.ReviewModeAutonomous, session.StopReason);
            Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, session.Error);
            Assert.Equal(0, await db.AutonomyProposals.AsNoTracking().CountAsync());

            var project = await db.Projects.AsNoTracking().SingleAsync();
            Assert.Equal(ReviewMode.Autonomous, project.ReviewMode);
        }

        var status = await host.Client.GetFromJsonAsync<AutonomyStatusResponse>(
            $"/api/autonomy/{graph.Project.Id}");
        Assert.NotNull(status);
        Assert.Equal("Autonomous", status.ReviewMode);
        Assert.False(status.CanStart);
        Assert.Equal(AutonomyPrompt.ReviewModeAutonomousMessage, status.BlockingMessage);
        Assert.Null(status.ActiveSession);
    }

    [Theory]
    [InlineData(LoopStatus.Paused, "supervisor_paused", AutonomyStopReason.SupervisorPaused)]
    [InlineData(LoopStatus.Stopped, "supervisor_stopped", AutonomyStopReason.SupervisorStopped)]
    public async Task Start_WhenTheSupervisorIsPausedOrStopped_ReturnsTheTypedConflictAndPersistsTheRefusal(
        LoopStatus loopStatus,
        string errorCode,
        AutonomyStopReason stopReason)
    {
        var graph = await SeedProjectAsync(ReviewMode.Human);
        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.SingleAsync(row => row.ProjectId == graph.Project.Id);
            loop.Status = loopStatus;
            loop.UpdatedAt = Now;
            await db.SaveChangesAsync();
        }

        await using var host = await AutonomyApiHost.StartAsync(Database, Now);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/start",
            new AutonomyStartRequest("Improve the board.", 30, 1, 10m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AutonomyErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal(errorCode, error.Error);
        Assert.NotNull(error.SessionId);

        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
            Assert.Equal(error.SessionId, session.Id);
            Assert.Equal(AutonomySessionStatus.Skipped, session.Status);
            Assert.Equal(stopReason, session.StopReason);
            Assert.False(string.IsNullOrWhiteSpace(session.Error));
            Assert.Equal(0, await db.AutonomyProposals.AsNoTracking().CountAsync());
            Assert.Equal(0, await db.TaskItems.AsNoTracking().CountAsync());
            Assert.Equal(
                loopStatus,
                (await db.ProjectLoops.AsNoTracking().SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task UnknownProject_ReturnsNotFoundForReadsAndActions()
    {
        await using var host = await AutonomyApiHost.StartAsync(Database, Now);
        var projectId = Guid.NewGuid();

        var read = await host.Client.GetAsync($"/api/autonomy/{projectId}");
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);

        var start = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{projectId}/start",
            new AutonomyStartRequest("anything", null, null, null));
        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);

        var stop = await host.Client.PostAsync($"/api/autonomy/{projectId}/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, stop.StatusCode);
    }

    [Fact]
    public async Task Schedule_OneOffAndRecurring_PersistAndStartThroughTheApi()
    {
        var graph = await SeedProjectAsync(ReviewMode.Human);
        await using var host = await AutonomyApiHost.StartAsync(Database, Now);

        var oneOff = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/schedule",
            new AutonomyScheduleRequest(
                "One-off improvement",
                "Improve the board.",
                "OneOff",
                Now.AddMinutes(-1),
                Now.AddMinutes(59),
                "UTC",
                60,
                1,
                10m));
        Assert.Equal(HttpStatusCode.OK, oneOff.StatusCode);
        var started = await oneOff.Content.ReadFromJsonAsync<AutonomyStatusResponse>();
        Assert.NotNull(started);
        Assert.NotNull(started.ActiveSession);
        Assert.Equal(1, started.ActiveSession!.ProposalCount);

        var recurring = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/schedule",
            new AutonomyScheduleRequest(
                "Every thirty minutes",
                "Keep improving.",
                "Interval",
                Now,
                Now.AddHours(2),
                "UTC",
                30,
                2,
                15m,
                IntervalMinutes: 30));
        Assert.Equal(HttpStatusCode.OK, recurring.StatusCode);

        await using var db = Database.CreateDbContext();
        var schedules = await db.AutonomySchedules.AsNoTracking().OrderBy(row => row.Name).ToListAsync();
        Assert.Equal(2, schedules.Count);
        var oneOffSchedule = schedules.Single(row => row.Name == "One-off improvement");
        Assert.Equal(AutonomyRecurrence.OneOff, oneOffSchedule.Recurrence);
        Assert.Equal(1, oneOffSchedule.MaxProposals);
        var intervalSchedule = schedules.Single(row => row.Name == "Every thirty minutes");
        Assert.Equal(AutonomyRecurrence.Interval, intervalSchedule.Recurrence);
        Assert.Equal(30, intervalSchedule.IntervalMinutes);

        Assert.Equal(2, await db.AutonomySessions.AsNoTracking().CountAsync());
        Assert.All(
            await db.AutonomySessions.AsNoTracking().ToListAsync(),
            session => Assert.NotNull(session.ScheduleId));
    }

    [Fact]
    public async Task Schedule_InvalidWindowAndRanges_ReturnTheFieldIssuesWithoutRows()
    {
        var graph = await SeedProjectAsync(ReviewMode.Human);
        await using var host = await AutonomyApiHost.StartAsync(Database, Now);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/{graph.Project.Id}/schedule",
            new AutonomyScheduleRequest(
                "Invalid",
                "Improve.",
                "Daily",
                Now,
                Now.AddMinutes(-1),
                "UTC",
                60,
                11,
                -5m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AutonomyErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("invalid_state", error.Error);
        Assert.NotNull(error.Issues);
        Assert.Contains(error.Issues!, issue => issue.Field == "end");
        Assert.Contains(error.Issues!, issue => issue.Field == "maxProposals");
        Assert.Contains(error.Issues!, issue => issue.Field == "budgetCap");

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.AutonomySchedules.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.AutonomySessions.AsNoTracking().CountAsync());
    }

    private async Task<ProjectGraph> SeedProjectAsync(ReviewMode reviewMode)
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"autonomy-api-{Guid.NewGuid():N}");
        project.ReviewMode = reviewMode;

        var role = new Role
        {
            Name = "Orchestrator",
            AgentName = "orchestrator",
            SystemPrompt = "plans",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Aria",
            Initials = "AR",
            Color = "#ffffff",
            DeskIndex = 0
        };

        db.AddRange(project, role, agent);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = LoopStatus.Running,
            StartedAt = Now.AddHours(-1),
            UpdatedAt = Now,
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return new ProjectGraph(project, role, agent);
    }

    private sealed record ProjectGraph(Project Project, Role Role, AgentInstance Agent);

    private sealed class AutonomyApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private AutonomyApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<AutonomyApiHost> StartAsync(DatabaseHarness database, DateTimeOffset now)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var time = new ManualTimeProvider(now);

            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton<TimeProvider>(time);
            builder.Services.AddSingleton(new ProjectLoopStore(factory, time));
            builder.Services.AddSingleton(new SupervisorSignal(time));
            builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            builder.Services.AddSingleton(Options.Create(new SupervisorOptions
            {
                WorkerId = "autonomy-api-test",
                MaxConsecutiveFailures = 3
            }));
            builder.Services.AddSingleton(Options.Create(new AutonomyOptions
            {
                DefaultDurationMinutes = 60,
                DefaultMaxProposals = 1,
                DefaultBudgetCapUsd = 25m
            }));
            builder.Services.AddSingleton<IAutonomyReportService>(_ => new AutonomyReportService(
                factory,
                new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
                time,
                NullLogger<AutonomyReportService>.Instance));
            builder.Services.AddSingleton<AutonomySessionRunner>();

            var app = builder.Build();
            app.MapAutonomyApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new AutonomyApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
