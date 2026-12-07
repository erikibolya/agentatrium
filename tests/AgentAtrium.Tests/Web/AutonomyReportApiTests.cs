using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Tests.Database;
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
/// Drives the autonomy report HTTP surface on a loopback Kestrel host. The test compares the body
/// with the persisted report row; an unknown session is 404, and a session still inside its window
/// without an on-demand report is 409 rather than a fabricated empty report.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AutonomyReportApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetAndRegenerate_ReturnThePersistedReportWithVersions()
    {
        using var temp = new TemporaryReportRoot();
        var store = CreateStore(temp);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            includeEvidence: true,
            worktreePath: temp.Worktree);
        await using var host = await AutonomyApiHost.StartAsync(Database, store, Now);

        var read = await host.Client.GetFromJsonAsync<AutonomyReportResponse>(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report");
        Assert.NotNull(read);
        Assert.Equal(1, read.Version);
        Assert.Equal("window_end", read.Trigger);
        Assert.Equal("autonomy-report/v1", read.Report.Schema);
        Assert.Equal(scenario.Session.Id, read.Report.SessionId);
        Assert.Single(read.Report.CompletedTasks);
        Assert.Single(read.Report.BlockedTasks);
        Assert.Equal(AutonomyReportScenarioFactory.StoredScreenshotFile, Assert.Single(read.Report.Evidence.Manifest).File);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.AutonomyReports.AsNoTracking().SingleAsync();
            Assert.Equal(read.Id, row.Id);
            Assert.Equal(read.ContentHash, row.ContentHash);
            Assert.Equal(read.Version, row.Version);
        }

        var regenerated = await host.Client.PostAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report/regenerate",
            new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
        var body = await regenerated.Content.ReadFromJsonAsync<AutonomyReportResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body!.Version);
        Assert.Equal(read.ContentHash, body.ContentHash);
        Assert.Equal("on_demand", body.Trigger);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(2, await verify.AutonomyReports.CountAsync());
    }

    [Fact]
    public async Task BeforeWindowEnd_GetIsConflictAndRegenerateCreatesTheOnDemandReport()
    {
        using var temp = new TemporaryReportRoot();
        var store = CreateStore(temp);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            sessionEnded: false,
            scheduledFor: Now.AddHours(-2),
            scheduleStartAt: Now.AddHours(-2),
            worktreePath: temp.Worktree);
        await using var host = await AutonomyApiHost.StartAsync(Database, store, Now);

        var read = await host.Client.GetAsync($"/api/autonomy/sessions/{scenario.Session.Id}/report");
        Assert.Equal(HttpStatusCode.Conflict, read.StatusCode);
        var error = await read.Content.ReadFromJsonAsync<AutonomyReportErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("report_not_ready", error!.Error);

        var create = await host.Client.PostAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report/regenerate",
            new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var body = await create.Content.ReadFromJsonAsync<AutonomyReportResponse>();
        Assert.NotNull(body);
        Assert.Equal(1, body!.Version);
        Assert.Equal("on_demand", body.Trigger);

        var persisted = await host.Client.GetFromJsonAsync<AutonomyReportResponse>(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report");
        Assert.NotNull(persisted);
        Assert.Equal(body.Id, persisted!.Id);
        Assert.Equal(body.Version, persisted.Version);
    }

    [Fact]
    public async Task InvalidStoredPayload_ReturnsConflictAndRegenerateCreatesAValidVersion()
    {
        using var temp = new TemporaryReportRoot();
        var store = CreateStore(temp);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);
        await using (var db = Database.CreateDbContext())
        {
            db.AutonomyReports.Add(new AutonomyReport
            {
                SessionId = scenario.Session.Id,
                Kind = AutonomyReportKind.Outcome,
                Title = "legacy report",
                Body = "legacy",
                SchemaVersion = AutonomyReportSchema.Version,
                Version = 1,
                ContentHash = string.Empty,
                Trigger = "window_end",
                WindowStart = scenario.Session.StartedAt,
                WindowEnd = Now,
                GeneratedAt = Now,
                PayloadJson = "{}",
                CreatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        await using var host = await AutonomyApiHost.StartAsync(Database, store, Now);

        // The legacy payload must not surface as an empty report.
        var read = await host.Client.GetAsync($"/api/autonomy/sessions/{scenario.Session.Id}/report");
        Assert.Equal(HttpStatusCode.Conflict, read.StatusCode);
        var error = await read.Content.ReadFromJsonAsync<AutonomyReportErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("report_invalid", error!.Error);

        var create = await host.Client.PostAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report/regenerate",
            new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var body = await create.Content.ReadFromJsonAsync<AutonomyReportResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body!.Version);
        Assert.Equal(scenario.Session.Id, body.Report.SessionId);

        var healed = await host.Client.GetFromJsonAsync<AutonomyReportResponse>(
            $"/api/autonomy/sessions/{scenario.Session.Id}/report");
        Assert.NotNull(healed);
        Assert.Equal(2, healed!.Version);
        Assert.Equal(scenario.Session.Id, healed.Report.SessionId);
    }

    [Fact]
    public async Task UnknownSession_ReturnsNotFoundForReadAndRegenerate()
    {
        using var temp = new TemporaryReportRoot();
        var store = CreateStore(temp);
        await using var host = await AutonomyApiHost.StartAsync(Database, store, Now);
        var sessionId = Guid.NewGuid();

        var read = await host.Client.GetAsync($"/api/autonomy/sessions/{sessionId}/report");
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        var readError = await read.Content.ReadFromJsonAsync<AutonomyReportErrorResponse>();
        Assert.NotNull(readError);
        Assert.Equal("session_not_found", readError!.Error);

        var regenerate = await host.Client.PostAsync(
            $"/api/autonomy/sessions/{sessionId}/report/regenerate",
            new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.NotFound, regenerate.StatusCode);
        var regenerateError = await regenerate.Content.ReadFromJsonAsync<AutonomyReportErrorResponse>();
        Assert.NotNull(regenerateError);
        Assert.Equal("session_not_found", regenerateError!.Error);
    }

    private static ReviewEvidenceStore CreateStore(TemporaryReportRoot temp) =>
        new(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = temp.Evidence }));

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

        public static async Task<AutonomyApiHost> StartAsync(
            DatabaseHarness database,
            IReviewEvidenceStore store,
            DateTimeOffset now)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddRouting();
            builder.Services.AddLogging();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(database.CreateFactory());
            builder.Services.AddSingleton(store);
            builder.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
            builder.Services.AddScoped<IAutonomyReportService, AutonomyReportService>();

            var app = builder.Build();
            app.MapAutonomyReportApi();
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TemporaryReportRoot : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("atrium-autonomy-api-").FullName;

        public string Evidence => Path.Combine(_root, "evidence");
        public string Worktree => Path.Combine(_root, "worktree");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Temporary test data must never fail a test run.
            }
            catch (UnauthorizedAccessException)
            {
                // Temporary test data must never fail a test run.
            }
        }
    }
}
