using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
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
/// Drives the review HTTP surface on a loopback Kestrel host. Assertions compare the response with
/// the durable rows and the real git checkout; an invalid or stale transition returns 409 and
/// changes nothing.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class ReviewApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetAndReject_ReturnThePersistedReviewAndASecondDifferentDecisionIsAConflict()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        await using var host = await ReviewApiHost.StartAsync(Database);

        var read = await host.Client.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{scenario.Run.Id}/review");
        Assert.NotNull(read);
        Assert.Equal("Review", read.TaskStatus);
        Assert.Equal("Succeeded", read.RunStatus);
        Assert.True(read.CanDecide);
        Assert.NotNull(read.Reviewer);
        Assert.Equal("Approve", read.Reviewer!.Verdict);
        Assert.Equal("Ship it.", read.Reviewer.Feedback);
        Assert.Single(read.Reviewer.Findings);
        Assert.Equal("Nit", read.Reviewer.Findings[0].Severity);
        Assert.Equal(ReviewScenarioFactory.ChangeFile, read.Reviewer.Findings[0].File);
        Assert.Equal(scenario.DiffStat, read.Reviewer.DiffStat);
        Assert.NotNull(read.Reviewer.Verify);
        Assert.Equal(0, read.Reviewer.Verify!.ExitCode);
        Assert.Null(read.Decision);

        var rejected = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("reject", "Add the missing regression test."));
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var rejectedBody = await rejected.Content.ReadFromJsonAsync<ReviewResponse>();
        Assert.NotNull(rejectedBody);
        Assert.Equal("Ready", rejectedBody.TaskStatus);
        Assert.Equal("Reject", rejectedBody.Decision!.Decision);
        Assert.Equal("human", rejectedBody.Decision.Actor);
        Assert.False(rejectedBody.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));

        var conflicting = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        var error = await conflicting.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("conflict", error.Error);
        Assert.Contains("reject", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RequestChanges_ReturnsReadyAndPersistsFeedbackThroughTheHttpSurface()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using var host = await ReviewApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("request-changes", "Add the missing regression test."));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ReviewResponse>();
        Assert.NotNull(body);
        Assert.Equal("Ready", body.TaskStatus);
        Assert.Equal("RequestChanges", body.Decision!.Decision);
        Assert.Equal("human", body.Decision.Actor);
        Assert.Equal("Add the missing regression test.", body.Decision.Feedback);
        Assert.False(body.CanDecide);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Contains("Add the missing regression test.", task.StopDetail);
    }

    [Fact]
    public async Task Evidence_ListsAndStreamsTheCapturedScreenshot()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var store = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = Path.Combine(repo.Path, "server-evidence") }));
        var source = await store.PrepareAsync(scenario.Handle.Path, workerId: null);
        await File.WriteAllBytesAsync(Path.Combine(source, "office.png"), [137, 80, 78, 71]);
        await File.WriteAllTextAsync(
            Path.Combine(source, ReviewEvidenceStore.ManifestFileName),
            """
            {"items":[{"file":"office.png","title":"Office","caption":"New palette."}]}
            """);
        await store.CaptureAsync(scenario.Run);

        await using var host = await ReviewApiHost.StartAsync(
            Database,
            Path.Combine(repo.Path, "server-evidence"));

        var list = await host.Client.GetFromJsonAsync<ReviewEvidenceListResponse>(
            $"/api/runs/{scenario.Run.Id}/evidence");
        Assert.NotNull(list);
        var screenshot = Assert.Single(list.Screenshots);
        Assert.Equal("Office", screenshot.Title);
        Assert.Equal("New palette.", screenshot.Caption);
        Assert.Equal("image/png", screenshot.ContentType);
        Assert.StartsWith($"/api/runs/{scenario.Run.Id}/evidence/", screenshot.Url);

        var file = await host.Client.GetAsync(screenshot.Url);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("image/png", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal([137, 80, 78, 71], await file.Content.ReadAsByteArrayAsync());

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.Client.GetAsync($"/api/runs/{scenario.Run.Id}/evidence/missing.png")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.Client.GetAsync($"/api/runs/{Guid.NewGuid()}/evidence")).StatusCode);
    }

    [Fact]
    public async Task Approve_MergesPrunesAndASecondApproveIsIdempotent()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using var host = await ReviewApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ReviewResponse>();
        Assert.NotNull(body);
        Assert.Equal("Done", body.TaskStatus);
        Assert.Equal("Approve", body.Decision!.Decision);
        Assert.True(body.Decision.Merged);
        Assert.True(body.Decision.WorktreePruned);
        Assert.True(body.Decision.BranchDeleted);
        Assert.Equal(ToyRepoFixture.BaseBranch, body.Decision.DefaultBranch);
        Assert.False(body.CanDecide);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Done,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.False(Directory.Exists(scenario.Handle.Path));

        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var second = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(head, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            1,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task InvalidDecision_ReturnsBadRequestAndKeepsTheTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using var host = await ReviewApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("maybe", null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("validation", error.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task CrossSiteDecision_IsRefusedWithTyped403AndCreatesNoDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using var host = await ReviewApiHost.StartAsync(Database);

        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/runs/{scenario.Run.Id}/review/decision")
        {
            Content = JsonContent.Create(new ReviewDecisionRequest("reject", "cross-site probe"))
        };
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AtriumApiCsrfError>();
        Assert.NotNull(error);
        Assert.Equal(AtriumApiCsrfGuard.ErrorCode, error.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task UnknownRun_ReturnsNotFoundForBothReadAndDecision()
    {
        await using var host = await ReviewApiHost.StartAsync(Database);
        var runId = Guid.NewGuid();

        var read = await host.Client.GetAsync($"/api/runs/{runId}/review");
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);

        var decision = await host.Client.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.NotFound, decision.StatusCode);
        var error = await decision.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("run_not_found", error.Error);
    }

    [Fact]
    public async Task PendingReviewerVerdict_ReturnsConflictAndNeverMerges()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await using (var db = Database.CreateDbContext())
        {
            var approval = await db.Approvals.SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind);
            db.Approvals.Remove(approval);
            await db.SaveChangesAsync();
        }

        await using var host = await ReviewApiHost.StartAsync(Database);
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var pending = await host.Client.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{scenario.Run.Id}/review");
        Assert.NotNull(pending);
        Assert.False(pending!.CanDecide);
        Assert.True(pending.ReviewPending);
        Assert.Null(pending.Reviewer);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("review_pending", error.Error);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task RejectAfterReviewerApproveWithoutHumanFeedback_ReturnsBadRequestAndKeepsReview()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        await using var host = await ReviewApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("reject", null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("validation", error.Error);
        Assert.Contains("explicit human feedback", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    [Fact]
    public async Task StaleTask_ReturnsConflictAndNeverMerges()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            taskStatus: WorkItemStatus.Running,
            reviewerVerdict: ReviewVerdict.Approve);
        await using var host = await ReviewApiHost.StartAsync(Database);

        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("invalid_state", error.Error);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task UnresolvableMergeConflict_ReturnsConflictAndLeavesTheTaskInReview()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");
        repo.WriteFile("README.md", "# the main branch version\n");
        var conflictingCommit = repo.Commit("test: conflicting main change");
        Assert.True(conflictingCommit.Succeeded, conflictingCommit.ToString());
        var mainHead = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        await using var host = await ReviewApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/runs/{scenario.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ReviewErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("merge_failed", error.Error);
        Assert.Contains("conflict", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.Equal(mainHead, repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim());
        Assert.True(string.IsNullOrWhiteSpace(repo.RunGit("status", "--porcelain").StandardOutput));
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task TwoReviewers_PersistTheirAccountsAndANonReviewerStaysForbidden()
    {
        using var repo = new ToyRepoFixture();
        var approved = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await RenameReviewerRoleAsync(approved.Reviewer.Id);
        var rejected = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        await RenameReviewerRoleAsync(rejected.Reviewer.Id);
        var refused = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var first = await SeedAccountAsync(AccountRole.Admin, "Ada Reviewer");
        var second = await SeedAccountAsync(AccountRole.Admin, "Grace Reviewer");
        var reader = await SeedAccountAsync(AccountRole.User, "Read-only member");
        await AddMembershipAsync(refused.Project.Id, reader.Id, canReview: false);

        var current = new MutableCurrentAccount(first.Id);
        await using var host = await ReviewApiHost.StartAsync(Database, currentAccount: current);

        var approveResponse = await host.Client.PostAsJsonAsync(
            $"/api/runs/{approved.Run.Id}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        var approveBody = await approveResponse.Content.ReadFromJsonAsync<ReviewResponse>();
        Assert.NotNull(approveBody);
        Assert.Equal(first.Id.ToString("N"), approveBody.Decision!.Actor);
        Assert.Equal(first.Id, approveBody.Decision.AccountId);

        current.AccountId = second.Id;
        var rejectResponse = await host.Client.PostAsJsonAsync(
            $"/api/runs/{rejected.Run.Id}/review/decision",
            new ReviewDecisionRequest("reject", "Add the missing regression test."));
        Assert.Equal(HttpStatusCode.OK, rejectResponse.StatusCode);
        var rejectBody = await rejectResponse.Content.ReadFromJsonAsync<ReviewResponse>();
        Assert.NotNull(rejectBody);
        Assert.Equal(second.Id.ToString("N"), rejectBody.Decision!.Actor);
        Assert.Equal(second.Id, rejectBody.Decision.AccountId);

        current.AccountId = reader.Id;
        var forbidden = await host.Client.PostAsJsonAsync(
            $"/api/runs/{refused.Run.Id}/review/decision",
            new ReviewDecisionRequest("request-changes", "I am not a reviewer."));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await using var db = Database.CreateDbContext();
        var approvedDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == approved.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var approvedPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(approvedDecision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.Approve, approvedPayload.Decision);
        Assert.Equal(first.Id.ToString("N"), approvedPayload.Actor);
        Assert.Equal(first.Id, approvedPayload.AccountId);

        var rejectedDecision = await db.Approvals.AsNoTracking().SingleAsync(row =>
            row.RunId == rejected.Run.Id && row.Kind == ReviewSchema.DecisionKind);
        var rejectedPayload = ReviewJson.Deserialize<ReviewDecisionPayload>(rejectedDecision.PayloadJson)!;
        Assert.Equal(ReviewDecisionKind.Reject, rejectedPayload.Decision);
        Assert.Equal(second.Id.ToString("N"), rejectedPayload.Actor);
        Assert.Equal(second.Id, rejectedPayload.AccountId);

        Assert.Equal(
            0,
            await db.Approvals.CountAsync(row =>
                row.RunId == refused.Run.Id && row.Kind == ReviewSchema.DecisionKind));
    }

    private async Task RenameReviewerRoleAsync(Guid roleId)
    {
        // ReviewScenarioFactory reuses the default role name. Free it so a second scenario can be
        // seeded into the same database; the decision path reads the reviewer from the approval
        // payload, not from the role name.
        await using var db = Database.CreateDbContext();
        var role = await db.Roles.SingleAsync(row => row.Id == roleId);
        role.Name = $"Reviewer {Guid.NewGuid():N}";
        await db.SaveChangesAsync();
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

    private async Task AddMembershipAsync(Guid projectId, Guid accountId, bool canReview)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = accountId,
            CanReview = canReview
        });
        await db.SaveChangesAsync();
    }

    private sealed class ReviewApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private ReviewApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<ReviewApiHost> StartAsync(
            DatabaseHarness database,
            string? evidenceRoot = null,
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
            builder.Services.AddLogging();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(time);
            builder.Services.AddSingleton<IRunEventSink>(new RunEventStore(factory, time));
            var signal = new SupervisorSignal(time);
            var supervisorEvents = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
            builder.Services.AddSingleton(signal);
            builder.Services.AddSingleton(supervisorEvents);
            var options = Options.Create(new SupervisorOptions
            {
                RetryBackoffSeconds = 0,
                ReviewerRoleName = "Reviewer"
            });
            builder.Services.AddSingleton<IOptions<SupervisorOptions>>(options);
            builder.Services.AddSingleton<IWorktreeService>(
                new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));
            builder.Services.AddSingleton<IReviewEvidenceStore>(
                new ReviewEvidenceStore(
                    NullLogger<ReviewEvidenceStore>.Instance,
                    Options.Create(new ReviewEvidenceOptions { RootPath = evidenceRoot })));
            builder.Services.AddSingleton<IReviewDecisionCoordinator>(
                new ReviewDecisionCoordinator(
                    factory,
                    new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
                    new ProcessCommandRunner(),
                    new RunEventStore(factory, time),
                    options,
                    signal,
                    supervisorEvents,
                    time,
                    NullLogger<ReviewDecisionCoordinator>.Instance));
            builder.Services.AddScoped<ReviewService>();
            builder.Services.AddScoped<IReviewService>(services => services.GetRequiredService<ReviewService>());
            if (currentAccount is not null)
            {
                builder.Services.AddSingleton(currentAccount);
                builder.Services.AddScoped<IProjectAccess>(
                    _ => new ProjectAccessService(factory, currentAccount));
            }

            var app = builder.Build();
            app.UseTestCookieAuthenticationAndApiCsrfGuard();
            app.MapReviewApi();
            app.MapReviewEvidenceApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();

            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new ReviewApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
