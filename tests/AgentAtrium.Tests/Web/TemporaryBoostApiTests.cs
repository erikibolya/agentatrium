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

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The temporary-boost HTTP surface: a read-only estimate, a start and an immediate stop. The host
/// maps the real endpoints on loopback and asserts the durable rows, with no supervisor worker.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TemporaryBoostApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task PreviewStartAndStop_RoundTripThroughTheHttpSurface()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedAsync(time);
        await using var host = await BoostApiHost.StartAsync(Database);

        var preview = await host.Client.GetFromJsonAsync<TemporaryBoostPreviewResponse>(
            $"/api/boost/{project.Id}/preview?mode=duration&roleId={role.Id}&count=2&minutes=30");
        Assert.NotNull(preview);
        Assert.Equal(2, preview!.GrantedAgents);
        Assert.Equal(1, preview.ReviewerReservedLanes);
        Assert.False(preview.Capped);
        Assert.Equal(30, preview.EstimatedMinutes);

        var startedResponse = await host.Client.PostAsJsonAsync(
            $"/api/boost/{project.Id}",
            new TemporaryBoostApiRequest(
                "duration",
                [new TemporaryBoostRoleApiRequest(role.Id, 2)],
                Minutes: 30));
        Assert.Equal(HttpStatusCode.OK, startedResponse.StatusCode);
        var started = await startedResponse.Content.ReadFromJsonAsync<TemporaryBoostStartResponse>();
        Assert.NotNull(started);
        Assert.Equal("Active", started!.Boost.Status);
        Assert.Equal("Duration", started.Boost.Mode);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.Agents.CountAsync(agent => agent.ProjectId == project.Id && agent.TemporaryBoostId != null));
        }

        var stoppedResponse = await host.Client.PostAsync(
            $"/api/boost/{project.Id}/stop?boostId={started.Boost.Id}",
            null);
        Assert.Equal(HttpStatusCode.OK, stoppedResponse.StatusCode);
        var stopped = await stoppedResponse.Content.ReadFromJsonAsync<TemporaryBoostStopResponse>();
        Assert.NotNull(stopped);
        Assert.Equal(2, stopped!.StoppedAgents);
        Assert.Equal("Stopped", stopped.Boosts.Single().Status);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Agents.AnyAsync(agent =>
                agent.ProjectId == project.Id && agent.TemporaryBoostId != null));
        }
    }

    [Fact]
    public async Task AutoPreviewAndStart_WithoutRole_StaffsOnlyWaitingWork()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedAsync(time, readyTasks: 3);
        await using var host = await BoostApiHost.StartAsync(Database);

        var preview = await host.Client.GetFromJsonAsync<TemporaryBoostPreviewResponse>(
            $"/api/boost/{project.Id}/preview?mode=auto&minutes=30&ceiling=3");
        Assert.NotNull(preview);
        Assert.Equal("Auto", preview!.Mode);
        Assert.Equal(3, preview.Ceiling);
        Assert.Equal(2, preview.WaitingTasks);
        Assert.Equal(2, preview.GrantedAgents);
        Assert.Equal(role.Name, preview.RoleMix.Single().Role);

        var startedResponse = await host.Client.PostAsJsonAsync(
            $"/api/boost/{project.Id}",
            new TemporaryBoostApiRequest(
                "auto",
                Roles: null,
                Minutes: 30,
                Ceiling: 3));
        Assert.Equal(HttpStatusCode.OK, startedResponse.StatusCode);
        var started = await startedResponse.Content.ReadFromJsonAsync<TemporaryBoostStartResponse>();
        Assert.NotNull(started);
        Assert.Equal("Auto", started!.Boost.Mode);
        Assert.Equal(3, started.Boost.Ceiling);
        Assert.Equal(2, started.Boost.GrantedAgents);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == project.Id && agent.TemporaryBoostId == started.Boost.Id));
    }

    [Fact]
    public async Task AutoPreviewAndStart_WithoutACeiling_AreRejectedAndCreateNothing()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedAsync(time, readyTasks: 1);
        await using var host = await BoostApiHost.StartAsync(Database);

        var preview = await host.Client.GetAsync(
            $"/api/boost/{project.Id}/preview?mode=auto&minutes=30");
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);

        var started = await host.Client.PostAsJsonAsync(
            $"/api/boost/{project.Id}",
            new TemporaryBoostApiRequest("auto", Roles: null, Minutes: 30, Ceiling: null));
        Assert.Equal(HttpStatusCode.BadRequest, started.StatusCode);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.TemporaryBoosts.AnyAsync(row => row.ProjectId == project.Id));
        Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
    }

    [Fact]
    public async Task AutoStart_WithoutTheHireCapability_IsRefusedAndCreatesNothing()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedAsync(time, readyTasks: 1);
        await using var host = await BoostApiHost.StartAsync(Database, denyAccess: true);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/boost/{project.Id}",
            new TemporaryBoostApiRequest("auto", Roles: null, Minutes: 30, Ceiling: 2));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.TemporaryBoosts.AnyAsync(row => row.ProjectId == project.Id));
        Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
    }

    private async Task<(Project Project, Role Role)> SeedAsync(TimeProvider time, int readyTasks = 0)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "api-boost-" + suffix,
            RepoPath = "/tmp/api-boost-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "api-boost-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Add(project);
        db.Add(role);
        await db.SaveChangesAsync();
        db.Agents.Add(new AgentInstance
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            DisplayName = "Permanent API",
            Initials = "PA",
            Color = "#b8f36b",
            Avatar = AgentAvatars.Default.Id,
            DeskIndex = 0,
            State = AgentState.Idle,
            StateChangedAt = time.GetUtcNow()
        });

        for (var index = 0; index < readyTasks; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                Title = $"API auto task {index + 1}",
                Description = "Do it.",
                AcceptanceCriteria = "Done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = time.GetUtcNow().AddSeconds(index),
                AvailableAt = time.GetUtcNow()
            });
        }

        await db.SaveChangesAsync();
        return (project, role);
    }

    /// <summary>A member without the roster capability: the API must answer 403 and write nothing.</summary>
    private sealed class DenyAllProjectAccess : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    }

    private sealed class BoostApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private BoostApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<BoostApiHost> StartAsync(
            DatabaseHarness database,
            bool denyAccess = false)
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
            builder.Services.AddSingleton(new SupervisorSignal(time));
            builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            builder.Services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory, time));
            if (denyAccess)
            {
                builder.Services.AddSingleton<IProjectAccess, DenyAllProjectAccess>();
            }

            builder.Services.AddScoped<TemporaryBoostService>();

            var app = builder.Build();
            app.MapTemporaryBoostApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();
            return new BoostApiHost(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
