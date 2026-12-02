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

        public static async Task<WorkerApiHost> StartAsync(DatabaseHarness database)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(database.CreateFactory());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<WorkerRegistryService>();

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
