using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Models;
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
/// Drives the autonomy review HTTP surface on a loopback Kestrel host. The read model and the
/// decision path compare with the durable rows; a stale or conflicting decision is a typed 409.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class AutonomySessionReviewApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Get_ReturnsThePersistedReportFeaturesEvidenceRiskAndRecommendation()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            features: 1,
            includeEvidence: true);
        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);

        var response = await host.Client.GetAsync($"/api/autonomy/sessions/{scenario.Session.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AutonomySessionReviewResponse>();
        Assert.NotNull(body);
        Assert.Equal(scenario.Project.Name, body!.ProjectName);
        Assert.Equal("dev", body.DefaultBranch);
        Assert.Equal("WaitingForDecision", body.Status);
        Assert.Equal(AutonomyReviewScenarioFactory.SessionReportTitle, body.Reports[0].Title);
        Assert.Equal(AutonomyReviewScenarioFactory.SessionReportBody, body.Reports[0].Body);

        var feature = Assert.Single(body.Features);
        Assert.True(feature.CanDecide);
        Assert.True(feature.CanRequestChanges);
        Assert.Equal("Review", feature.TaskStatus);
        Assert.Equal("Succeeded", feature.RunStatus);
        Assert.Equal("Low", feature.Risk);
        Assert.Equal("Approve", feature.RecommendedDecision);
        Assert.Equal("Approve", feature.ReviewerVerdict);
        Assert.Single(feature.ReviewerFindings);
        Assert.Equal("Nit", feature.ReviewerFindings[0].Severity);
        Assert.Equal(0, feature.VerifyExitCode);
        Assert.StartsWith("atrium/", feature.BranchName);
        Assert.False(string.IsNullOrWhiteSpace(feature.CommitSha));
        Assert.Single(feature.Evidence);
        Assert.Equal("Feature 1 at 1440 px", feature.Evidence[0].Title);
        Assert.StartsWith($"/api/runs/{scenario.Features[0].Run.Id}/evidence/", feature.Evidence[0].Url);
    }

    [Fact]
    public async Task ApproveThenReject_ReturnsOkThenATypedConflict()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);

        var approved = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("approve", null, scenario.Features[0].Run.Id));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var body = await approved.Content.ReadFromJsonAsync<AutonomySessionReviewResponse>();
        Assert.NotNull(body);
        var feature = Assert.Single(body!.Features);
        Assert.Equal("Done", feature.TaskStatus);
        Assert.Equal("Approve", feature.Decision!.Decision);
        Assert.Equal("human", feature.Decision.Actor);
        Assert.True(feature.Decision.Merged);
        Assert.Equal("dev", feature.Decision.DefaultBranch);
        Assert.False(feature.CanDecide);

        var conflicting = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("reject", "too late", scenario.Features[0].Run.Id));
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        var error = await conflicting.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("conflict", error!.Error);
        Assert.Contains("already approved", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Done,
            (await db.TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == scenario.Features[0].Task.Id)).Status);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Features[0].Run.Id && row.Kind == ReviewSchema.DecisionKind));
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Features[0].Run.Id && row.Kind == AutonomyReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task RequestChanges_ReturnsReadyWithTheNoteInTheFeedback()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("request-changes", "Add the regression test.", scenario.Features[0].Run.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AutonomySessionReviewResponse>();
        Assert.NotNull(body);
        var feature = Assert.Single(body!.Features);
        Assert.Equal("Ready", feature.TaskStatus);
        Assert.Equal("RequestChanges", feature.Decision!.Decision);
        Assert.True(feature.Decision.Requeued);
        Assert.Equal("Add the regression test.", feature.Decision.Note);
        Assert.False(feature.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking()
            .SingleAsync(row => row.Id == scenario.Features[0].Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Contains("Add the regression test.", task.StopDetail);
        Assert.True(Directory.Exists(scenario.Features[0].Handle.Path));
    }

    [Fact]
    public async Task RequestChanges_WhenTheSessionEnded_ReturnsTypedConflictAndKeepsTheTaskInReview()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.SingleAsync(row => row.Id == scenario.Session.Id);
            session.Status = AutonomySessionStatus.Completed;
            session.StopReason = AutonomyStopReason.EndTimeReached;
            session.EndedAt = new DateTimeOffset(2026, 12, 1, 9, 25, 0, TimeSpan.Zero);
            await db.SaveChangesAsync();
        }

        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);
        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest(
                "request-changes",
                "Return this after the session completed.",
                scenario.Features[0].Run.Id));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("session_ended", error!.Error);
        Assert.Contains("session", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking()
            .SingleAsync(row => row.Id == scenario.Features[0].Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.StopReason);
        Assert.False(await verify.Approvals.AnyAsync(row =>
            row.RunId == scenario.Features[0].Run.Id &&
            (row.Kind == ReviewSchema.DecisionKind ||
             row.Kind == AutonomyReviewSchema.DecisionKind)));
        Assert.Equal(
            AutonomySessionStatus.Completed,
            (await verify.AutonomySessions.AsNoTracking()
                .SingleAsync(row => row.Id == scenario.Session.Id)).Status);
    }

    [Fact]
    public async Task RejectWithoutANote_ReturnsBadRequestAndKeepsTheTaskInReview()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("reject", "   ", scenario.Features[0].Run.Id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("validation", error!.Error);
        Assert.Contains("needs a note", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == scenario.Features[0].Task.Id)).Status);
        Assert.True(Directory.Exists(scenario.Features[0].Handle.Path));
    }

    [Fact]
    public async Task InvalidDecisionAndUnknownSession_AreTypedNotFoundAndBadRequest()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using var host = await AutonomyReviewApiHost.StartAsync(Database, scenario.EvidenceRoot);

        var invalid = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("maybe", null, scenario.Features[0].Run.Id));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var invalidBody = await invalid.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(invalidBody);
        Assert.Equal("validation", invalidBody!.Error);

        var missingRun = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{scenario.Features[0].Task.Id}/decision",
            new AutonomyReviewDecisionRequest("approve", null, null));
        Assert.Equal(HttpStatusCode.BadRequest, missingRun.StatusCode);
        var missingRunBody = await missingRun.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(missingRunBody);
        Assert.Equal("validation", missingRunBody!.Error);
        Assert.Contains("runId", missingRunBody.Message, StringComparison.OrdinalIgnoreCase);

        var missingSession = await host.Client.GetAsync($"/api/autonomy/sessions/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missingSession.StatusCode);

        var missingFeature = await host.Client.PostAsJsonAsync(
            $"/api/autonomy/sessions/{scenario.Session.Id}/features/{Guid.NewGuid()}/decision",
            new AutonomyReviewDecisionRequest("approve", null, scenario.Features[0].Run.Id));
        Assert.Equal(HttpStatusCode.NotFound, missingFeature.StatusCode);
        var missingBody = await missingFeature.Content.ReadFromJsonAsync<AutonomyReviewErrorResponse>();
        Assert.NotNull(missingBody);
        Assert.Equal("feature_not_found", missingBody!.Error);
    }

    private sealed class AutonomyReviewApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private AutonomyReviewApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<AutonomyReviewApiHost> StartAsync(
            DatabaseHarness database,
            string evidenceRoot)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var time = TimeProvider.System;
            var options = Options.Create(new SupervisorOptions
            {
                RetryBackoffSeconds = 0,
                ReviewerRoleName = "Reviewer"
            });
            var coordinator = new ReviewDecisionCoordinator(
                factory,
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
                new ProcessCommandRunner(),
                new RunEventStore(factory, time),
                options,
                new SupervisorSignal(time),
                new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                time,
                NullLogger<ReviewDecisionCoordinator>.Instance);
            var evidence = new ReviewEvidenceStore(
                NullLogger<ReviewEvidenceStore>.Instance,
                Options.Create(new ReviewEvidenceOptions { RootPath = evidenceRoot }));

            builder.Services.AddRouting();
            builder.Services.AddLogging();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton<IAutonomySessionReviewService>(
                new AutonomySessionReviewService(
                    factory,
                    coordinator,
                    evidence,
                    new RunEventStore(factory, time),
                    time,
                    NullLogger<AutonomySessionReviewService>.Instance));

            var app = builder.Build();
            app.MapAutonomySessionReviewApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new AutonomyReviewApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
