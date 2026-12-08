using System.Net.Http.Headers;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// A loopback Kestrel host with the real MCP transport, the real read services and no supervisor
/// worker. It is the endpoint shape the application maps, so tests exercise the same handshake,
/// auth middleware and tool catalog.
/// </summary>
internal sealed class AtriumMcpHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private AtriumMcpHost(WebApplication app, HttpClient client, string baseAddress, DateTimeOffset now)
    {
        _app = app;
        _client = client;
        BaseAddress = baseAddress;
        Now = now;
    }

    public HttpClient Client => _client;

    public string BaseAddress { get; }

    /// <summary>The host's clock, so a test can build the same metrics query the tool builds.</summary>
    public DateTimeOffset Now { get; }

    /// <summary>The host container, used to compare a tool read with the service it reuses.</summary>
    public IServiceProvider Services => _app.Services;

    public static async Task<AtriumMcpHost> StartAsync(
        DatabaseHarness database,
        string? token,
        DateTimeOffset now)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Atrium:Mcp:Enabled"] = "true",
            ["Atrium:Mcp:Path"] = "/mcp",
            ["Atrium:Mcp:Token"] = token ?? string.Empty,
            ["Atrium:Mcp:AllowLoopbackWithoutToken"] = "true",
            ["Atrium:Mcp:ServerName"] = "agentatrium-tests",
            ["Atrium:Mcp:ServerVersion"] = "1.0.0"
        });

        var factory = database.CreateFactory();
        var time = new AgentAtrium.Tests.Supervisor.ManualTimeProvider(now);

        builder.Services.AddRouting();
        builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        builder.Services.AddSingleton(new SupervisorState(time));
        builder.Services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory, time));
        builder.Services.AddSingleton(new ProjectLoopStore(factory, time));
        builder.Services.AddSingleton(new SupervisorSettingsStore(
            factory,
            time,
            Options.Create(new SupervisorOptions { WorkerId = "mcp-test" }),
            NullLogger<SupervisorSettingsStore>.Instance));
        builder.Services.AddSingleton(new SupervisorSignal(time));
        builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        builder.Services.AddScoped<DashboardService>();
        builder.Services.AddScoped<IDashboardService>(services => services.GetRequiredService<DashboardService>());
        builder.Services.AddScoped<RunQueryService>();
        builder.Services.AddScoped<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
        builder.Services.AddScoped<IProjectDirectory, ProjectDirectory>();
        builder.Services.AddScoped<LoopControlService>();
        builder.Services.AddSingleton(new MetricsSettingsStore(factory, time));
        builder.Services.AddScoped<MetricsService>();
        builder.Services.AddScoped<IMetricsService>(services => services.GetRequiredService<MetricsService>());
        builder.Services.AddAtriumMcp(builder.Configuration);

        var app = builder.Build();
        app.UseAtriumClientOrigin();
        app.UseAtriumMcpAuthentication();
        app.MapAtriumMcp();
        await app.StartAsync();

        var address = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        var client = new HttpClient { BaseAddress = new Uri(address) };
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return new AtriumMcpHost(app, client, address.TrimEnd('/'), now);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline in the MCP test host"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeSessionTranscript(sessionId, [], DateTimeOffset.UtcNow));
    }
}
