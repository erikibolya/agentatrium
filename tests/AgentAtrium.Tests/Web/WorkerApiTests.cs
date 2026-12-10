using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Web;

/// <summary>Worker registry HTTP surface on a real loopback Kestrel host.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateHeartbeatListAndRevoke_RoundTripThroughTheApi()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);

        var createdResponse = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        createdResponse.EnsureSuccessStatusCode();
        var created = await createdResponse.Content.ReadFromJsonAsync<WorkerCreateResponse>();
        Assert.NotNull(created);
        Assert.False(string.IsNullOrWhiteSpace(created!.Token));
        Assert.Equal("erik-pc", created.Worker.Name);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "0.1.0",
                [new WorkerRepositoryInfo("AgentAtrium", "AgentAtrium", @"D:\dev\AgentAtrium")]))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        var beat = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, beat.StatusCode);
        var heartbeat = await beat.Content.ReadFromJsonAsync<WorkerHeartbeatResponse>();
        Assert.NotNull(heartbeat);
        Assert.Equal(created.Worker.Id, heartbeat!.WorkerId);

        var list = await host.Client.GetFromJsonAsync<WorkerView[]>("/api/workers");
        Assert.NotNull(list);
        var worker = Assert.Single(list!);
        Assert.True(worker.Online);
        Assert.Equal("ERIK-PC", worker.MachineName);
        Assert.Equal("AgentAtrium", Assert.Single(worker.Repositories).Key);
        var raw = await host.Client.GetStringAsync("/api/workers");
        Assert.DoesNotContain(created.Token, raw, StringComparison.Ordinal);

        var revoke = await host.Client.PostAsync($"/api/workers/{worker.Id}/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        var afterRevoke = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(null, null, null, []))
        };
        afterRevoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(afterRevoke)).StatusCode);
    }

    [Fact]
    public async Task CommandQueue_NextAndComplete_ReturnTheWorkerResult()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        var commands = host.Services.GetRequiredService<WorkerCommandService>();
        var wait = commands.EnqueueAndWaitAsync(
            worker.Worker.Id,
            "opencode.diff",
            new { sessionId = "ses_test" },
            TimeSpan.FromSeconds(10));

        WorkerCommandView? command = null;
        for (var attempt = 0; attempt < 100 && command is null; attempt++)
        {
            var next = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next");
            next.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
            var response = await host.Client.SendAsync(next);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                command = await response.Content.ReadFromJsonAsync<WorkerCommandView>();
            }
            else
            {
                await Task.Delay(20);
            }
        }

        Assert.NotNull(command);
        var complete = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/worker/commands/{command!.Id}/complete")
        {
            Content = JsonContent.Create(new WorkerCommandResultRequest(
                true,
                """{"files":[]}""",
                null))
        };
        complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(complete)).StatusCode);
        Assert.Equal("""{"files": []}""", await wait);
    }

    [Fact]
    public async Task UpdateEndpoint_QueuesWhenIdleAndRefusesWhileARunIsActive()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var createdResponse = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeatRequest = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "old9999",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate]))
        };
        heartbeatRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeatRequest)).StatusCode);

        AgentAtrium.Tests.Database.TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await AgentAtrium.Tests.Database.TestData.SeedTaskGraphAsync(db);
            graph.Project.DefaultWorkerId = created.Worker.Id;
            graph.Project.RepoPath = @"D:\dev\AgentAtrium";
            await db.SaveChangesAsync();
        }

        var update = await host.Client.PostAsync($"/api/workers/{created.Worker.Id}/update", null);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var decision = await update.Content.ReadFromJsonAsync<WorkerUpdateDecision>();
        Assert.NotNull(decision);
        Assert.True(decision!.Accepted, decision.Message);
        Assert.Equal("new1234", decision.ExpectedCommit);

        var commands = host.Services.GetRequiredService<WorkerCommandService>();
        var claimed = await commands.NextAsync(created.Worker.Id);
        Assert.NotNull(claimed);
        Assert.Equal(WorkerCommandKinds.WorkerUpdate, claimed!.Kind);
        Assert.True(await commands.CompleteAsync(
            created.Worker.Id,
            claimed.Id,
            new WorkerCommandResultRequest(true, """{"status":"scheduled","commit":"new1234"}""", null)));

        var afterRestart = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "new1234",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate]))
        };
        afterRestart.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(afterRestart)).StatusCode);

        var list = await host.Client.GetFromJsonAsync<WorkerView[]>("/api/workers");
        var worker = Assert.Single(list!);
        Assert.Equal(nameof(WorkerBuildState.Current), worker.BuildState);
        Assert.False(worker.IsStaleWorker);

        // A run now makes the worker busy; the endpoint must refuse instead of restarting it.
        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new AgentAtrium.Core.Domain.Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                WorkerId = created.Worker.Id,
                Status = AgentAtrium.Core.Domain.RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var busy = await host.Client.PostAsync($"/api/workers/{created.Worker.Id}/update", null);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        var refused = await busy.Content.ReadFromJsonAsync<WorkerUpdateDecision>();
        Assert.NotNull(refused);
        Assert.False(refused!.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.RunsActive), refused.Refusal);
    }

    [Fact]
    public async Task HeartbeatWithoutAValidToken_IsUnauthorized()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/worker/heartbeat",
            new WorkerHeartbeatRequest(null, null, null, []));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await host.Client.GetAsync("/api/worker/me")).StatusCode);
    }

    private sealed class WorkerApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private WorkerApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public IServiceProvider Services => _app.Services;

        public static async Task<WorkerApiHost> StartAsync(DatabaseHarness database)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(database.CreateFactory());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<WorkerRegistryService>();
            builder.Services.AddSingleton<PlatformMaintenanceAuditStore>();
            builder.Services.AddSingleton<WorkerCommandService>();
            builder.Services.AddSingleton<IPlatformBuildIdentity>(new FixedBuildIdentity("new1234"));
            builder.Services.AddScoped<WorkerUpdateService>();

            var app = builder.Build();
            app.MapWorkerApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();
            return new WorkerApiHost(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
