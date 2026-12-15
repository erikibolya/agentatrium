using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Components.Runs;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Clicks the review panel through the same <see cref="ComponentTestRenderer"/> path as the loop
/// panel tests. The panel invokes the real review service against PostgreSQL and real git, then
/// a fresh render of the re-read run asserts the persisted decision and the hidden controls.
/// </summary>
[Collection(DatabaseCollectionB.Name)]
public sealed class ReviewPanelRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Approve_PersistsDoneAndPruneAndRendersTheDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);
        Assert.True(detail!.CanDecide);

        var decided = false;
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(
            detail,
            EventCallback.Factory.Create(this, () => decided = true)));
        var initial = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-can-decide=\"true\"", initial);
        Assert.Contains("data-testid=\"review-approve\"", initial);
        Assert.Contains("data-testid=\"review-reject\"", initial);
        Assert.Contains("reviewer approved", initial, StringComparison.OrdinalIgnoreCase);

        await InvokeAsync(renderer, component, Parameters(detail, EventCallback.Empty), component.Component.ApproveAsync);

        Assert.True(decided, "The panel must notify its parent to re-read after the decision.");
        var afterSameComponent = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"review-message\"", afterSameComponent);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        Assert.True(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
        Assert.False(Directory.Exists(scenario.Handle.Path));

        var fresh = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(fresh);
        Assert.False(fresh!.CanDecide);
        Assert.NotNull(fresh.Decision);

        var freshComponent = await renderer.RenderAsync<ReviewPanel>(Parameters(fresh, EventCallback.Empty));
        var html = renderer.GetHtml(freshComponent.ComponentId);
        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("data-testid=\"review-decision\"", html);
        Assert.Contains("approved by human", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("worktree pruned", html);
        Assert.Contains("branch deleted", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
    }

    [Fact]
    public async Task Reject_PersistsReadyWithFeedbackAndRendersTheDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);

        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail!, EventCallback.Empty));
        component.Component.SetFeedback("Add the missing regression test.");
        await InvokeAsync(renderer, component, Parameters(detail!, EventCallback.Empty), component.Component.RejectAsync);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Contains("Add the missing regression test.", task.StopDetail);
            Assert.Equal(
                1,
                await db.Approvals.CountAsync(row =>
                    row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind));
        }

        Assert.True(Directory.Exists(scenario.Handle.Path));

        var fresh = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(fresh);
        var freshComponent = await renderer.RenderAsync<ReviewPanel>(Parameters(fresh!, EventCallback.Empty));
        var html = renderer.GetHtml(freshComponent.ComponentId);
        Assert.Contains("data-testid=\"review-decision\"", html);
        Assert.Contains("rejected by human", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Add the missing regression test.", html);
        Assert.Contains("kept for the next attempt", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
    }

    [Fact]
    public async Task HumanDecision_UsesTheSignedInAccountAndRendersTheAccountId()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        var accountId = Guid.NewGuid();
        await using var renderer = CreateRenderer(service, accountId);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);

        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail!, EventCallback.Empty));
        component.Component.SetFeedback("Add the missing regression test.");
        await InvokeAsync(
            renderer,
            component,
            Parameters(detail!, EventCallback.Empty),
            component.Component.RejectAsync);

        await using (var db = Database.CreateDbContext())
        {
            var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.DecisionKind);
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
            Assert.Equal(accountId.ToString("N"), payload.Actor);
            Assert.Equal(accountId, payload.AccountId);
        }

        var fresh = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(fresh);
        var freshComponent = await renderer.RenderAsync<ReviewPanel>(Parameters(fresh!, EventCallback.Empty));
        var html = renderer.GetHtml(freshComponent.ComponentId);
        Assert.Contains("data-testid=\"review-decision\"", html);
        Assert.Contains(accountId.ToString("N"), html);
    }

    [Fact]
    public async Task RequestChanges_RequeuesWithFeedbackAndRendersTheDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            reviewerFeedback: "Ship it.");
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);

        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail!, EventCallback.Empty));
        var initial = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"review-request-changes\"", initial);

        component.Component.SetFeedback("Add the missing regression test.");
        await InvokeAsync(renderer, component, Parameters(detail!, EventCallback.Empty), component.Component.RequestChangesAsync);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Contains("Add the missing regression test.", task.StopDetail);
        }

        Assert.True(Directory.Exists(scenario.Handle.Path));

        var fresh = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(fresh);
        var freshComponent = await renderer.RenderAsync<ReviewPanel>(Parameters(fresh!, EventCallback.Empty));
        var html = renderer.GetHtml(freshComponent.ComponentId);
        Assert.Contains("data-testid=\"review-decision\"", html);
        Assert.Contains("data-decision=\"RequestChanges\"", html);
        Assert.Contains("changes requested by human", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Add the missing regression test.", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-request-changes\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
    }

    [Fact]
    public async Task FailedMerge_ShowsTheTypedErrorAndKeepsTheControls()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve,
            deleteFileOnRun: "README.md");
        repo.WriteFile("README.md", "# the main branch version\n");
        var commit = repo.Commit("test: conflicting main change");
        Assert.True(commit.Succeeded, commit.ToString());

        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);

        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail!, EventCallback.Empty));
        await InvokeAsync(renderer, component, Parameters(detail, EventCallback.Empty), component.Component.ApproveAsync);

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"review-action-error\"", html);
        Assert.Contains("merge", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-can-decide=\"true\"", html);
        Assert.Contains("data-testid=\"review-approve\"", html);
        Assert.Contains("data-testid=\"review-reject\"", html);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.True(Directory.Exists(scenario.Handle.Path));
    }

    [Fact]
    public async Task ChangingTheSelectedRun_ClearsTheDraftFeedback()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            ReviewVerdict.Approve,
            "Approved.",
            [],
            "Ship it.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review",
            "abcdef0123456789abcdef0123456789abcdef01",
            "reviewed.txt | 1 +",
            OfficeTestSupport.Now);
        var detailA = BuildDetail(review, decision: null) with { Id = Guid.NewGuid() };
        var detailB = detailA with { Id = Guid.NewGuid() };
        var service = new RecordingReviewService();
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detailA, EventCallback.Empty));

        component.Component.SetFeedback("leftover from another run");
        await renderer.Dispatcher.InvokeAsync(() =>
            component.Component.SetParametersAsync(Parameters(detailB, EventCallback.Empty)));
        await InvokeAsync(renderer, component, Parameters(detailB, EventCallback.Empty), component.Component.RejectAsync);

        Assert.Equal(string.Empty, service.LastFeedback);
    }

    [Fact]
    public async Task Screenshots_RenderAGalleryWithTitlesCaptionsAndTheEvidenceUrl()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);
        var evidence = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions
            {
                RootPath = Path.Combine(repo.Path, "server-evidence")
            }));
        var source = await evidence.PrepareAsync(scenario.Handle.Path, workerId: null);
        await File.WriteAllBytesAsync(Path.Combine(source, "office-1440.png"), [1, 2, 3, 4]);
        await File.WriteAllTextAsync(
            Path.Combine(source, ReviewEvidenceStore.ManifestFileName),
            """
            {"items":[{"file":"office-1440.png","title":"Office at 1440 px","caption":"Larger sidebar and readable names."}]}
            """);
        await evidence.CaptureAsync(scenario.Run);

        var runQuery = new RunQueryService(Database.CreateFactory(), evidence);
        var detail = await runQuery.GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);
        Assert.Single(detail!.Screenshots!);
        var screenshot = detail.Screenshots![0];
        Assert.Equal("Office at 1440 px", screenshot.Title);
        Assert.Equal("Larger sidebar and readable names.", screenshot.Caption);

        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"review-screenshots\"", html);
        Assert.Contains("data-testid=\"review-screenshot\"", html);
        Assert.Contains("data-testid=\"review-screenshot-count\"", html);
        Assert.Contains("Office at 1440 px", html);
        Assert.Contains("Larger sidebar and readable names.", html);
        Assert.Contains($"/api/runs/{scenario.Run.Id}/evidence/", html);
        Assert.Contains(screenshot.FileName, html);
    }

    [Fact]
    public async Task EvidenceNotice_RendersWhenTheWorkerCouldNotProvideScreenshots()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            ReviewVerdict.Approve,
            "Approved on the diff.",
            [],
            "Ship it.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review",
            "abcdef0123456789abcdef0123456789abcdef01",
            "reviewed.txt | 1 +",
            OfficeTestSupport.Now)
        {
            EvidenceNotice = "The worker could not provide visual evidence for this run: worker offline."
        };
        var detail = BuildDetail(review, decision: null);
        var service = new RecordingReviewService();
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"review-evidence-notice\"", html);
        Assert.Contains("worker could not provide visual evidence", html);
        Assert.Contains("data-evidence-notice=\"The worker could not provide visual evidence for this run: worker offline.\"", html);
        Assert.DoesNotContain("data-testid=\"review-screenshots\"", html);
    }

    [Fact]
    public async Task CzechReview_EvidenceNotice_RendersCatalogCopyAndKeepsTheDiagnostic()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            ReviewVerdict.Approve,
            "Approved on the diff.",
            [],
            "Ship it.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review",
            "abcdef0123456789abcdef0123456789abcdef01",
            "reviewed.txt | 1 +",
            OfficeTestSupport.Now)
        {
            EvidenceNotice = "The worker could not provide visual evidence for this run: worker offline."
        };
        var detail = BuildDetail(review, decision: null);
        var service = new RecordingReviewService();
        await using var renderer = CreateRenderer(service);

        string html;
        using (new CultureScope("cs"))
        {
            var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
            html = renderer.GetHtml(component.ComponentId);
        }

        // The capture warning embeds an exception, so it stays diagnostic; the visible line is Czech.
        Assert.Contains("data-testid=\"review-evidence-notice\"", html);
        Assert.Contains("data-evidence-notice=\"The worker could not provide visual evidence for this run: worker offline.\"", html);
        Assert.Contains("Vizuální důkazy tohoto běhu se nepodařilo obnovit.", html);
        Assert.DoesNotContain("worker could not provide visual evidence<", html);
        Assert.DoesNotContain("data-testid=\"review-screenshots\"", html);
    }

    [Fact]
    public async Task CzechReview_ErrorVerdict_RendersCatalogCopyAndKeepsTheDiagnostic()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            ReviewVerdict.Error,
            "The reviewer could not produce a verdict.",
            [],
            string.Empty,
            ReviewErrorCodes.InfrastructureFailed,
            "The reviewer failed without a message.",
            "reviewer",
            "Reviewer",
            null,
            "abcdef0123456789abcdef0123456789abcdef01",
            null,
            OfficeTestSupport.Now);
        var detail = BuildDetail(review, decision: null);
        var service = new RecordingReviewService();
        await using var renderer = CreateRenderer(service);

        string html;
        using (new CultureScope("cs"))
        {
            var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
            html = renderer.GetHtml(component.ComponentId);
        }

        // The service fallbacks are English diagnostics; the Czech panel shows catalog copy.
        Assert.Contains("data-review-summary=\"The reviewer could not produce a verdict.\"", html);
        Assert.Contains("data-review-error=\"The reviewer failed without a message.\"", html);
        Assert.Contains("Recenzent pro tento běh nevydal verdikt.", html);
        Assert.Contains("Podrobnosti chyby recenzenta jsou zaznamenány jako diagnostický důkaz.", html);
        Assert.Contains("ReviewInfrastructureFailed", html);
        Assert.DoesNotContain(">The reviewer could not produce a verdict.<", html);
        Assert.DoesNotContain("The reviewer failed without a message.</span>", html);
    }

    [Fact]
    public async Task ReviewerReject_HidesTheHumanControlsAndExplainsTheAutomaticRetry()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            ReviewVerdict.Reject,
            "The regression test is missing.",
            [new ReviewFinding("src/App.cs", 12, ReviewFindingSeverity.Major, "Add the regression test.")],
            "Add the regression test.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review",
            "abcdef0123456789abcdef0123456789abcdef01",
            "src/App.cs | 1 +",
            OfficeTestSupport.Now);
        var detail = BuildDetail(review, decision: null);
        var service = new RecordingReviewService();
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("data-testid=\"review-auto-retry\"", html);
        Assert.Contains("automatically", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
        Assert.DoesNotContain("data-testid=\"review-feedback\"", html);
    }

    [Fact]
    public async Task PendingReview_HidesTheControlsAndShowsThePendingMessage()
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

        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var detail = await new RunQueryService(Database.CreateFactory()).GetAsync(scenario.Run.Id);
        Assert.NotNull(detail);
        Assert.Null(detail!.Review);

        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"review-pending\"", html);
        Assert.Contains("data-testid=\"review-pending-message\"", html);
        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
    }

    [Fact]
    public async Task PruneFailure_RendersTheRetryPruneAction()
    {
        var detail = BuildDetail(
            decision: new ReviewDecisionEvidence(
                Guid.NewGuid(),
                ReviewDecisionKind.Approve,
                "human",
                null,
                ReviewVerdict.Approve,
                "Approved.",
                "Ship it.",
                [],
                true,
                "abcdef0123456789abcdef0123456789abcdef01",
                "dev",
                WorktreePruned: false,
                BranchDeleted: false,
                PruneError: "DirtyWorktree: the worktree is dirty",
                OfficeTestSupport.Now),
            review: new ReviewEvidence(
                Guid.NewGuid(),
                ReviewVerdict.Approve,
                "Approved.",
                [],
                "Ship it.",
                null,
                null,
                "reviewer",
                "Reviewer",
                "ses_review",
                "abcdef0123456789abcdef0123456789abcdef01",
                "reviewed.txt | 1 +",
                OfficeTestSupport.Now));
        var service = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<ReviewPanel>(Parameters(detail, EventCallback.Empty));
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"review-prune-error\"", html);
        Assert.Contains("data-testid=\"review-retry-prune\"", html);
        Assert.Contains("Retry prune", html);
        Assert.Contains("data-can-decide=\"false\"", html);
    }

    private static async Task InvokeAsync(
        ComponentTestRenderer renderer,
        RenderedComponent<ReviewPanel> component,
        ParameterView parameters,
        Func<Task> action)
    {
        Task nextRender = Task.CompletedTask;

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await action();

            // Re-applying the same parameters makes the component render once more after the
            // action produced its final state; capture that batch, not the intermediate busy one.
            nextRender = renderer.NextRenderAsync();
            await component.Component.SetParametersAsync(parameters);
        });

        await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private ComponentTestRenderer CreateRenderer(IReviewService service, Guid? actorAccountId = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        if (actorAccountId is { } accountId)
        {
            var account = new MutableCurrentAccount(accountId);
            services.AddSingleton<ICurrentAccount>(account);
            services.AddSingleton<IProjectAccess>(
                new ProjectAccessService(Database.CreateFactory(), account));
        }

        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private static ParameterView Parameters(RunDetail detail, EventCallback onDecided) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ReviewPanel.Detail)] = detail,
            [nameof(ReviewPanel.OnDecided)] = onDecided
        });

    private sealed class RecordingReviewService : IReviewService
    {
        public string? LastFeedback { get; private set; }

        public Task<ReviewView?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReviewView?>(null);

        public Task<ReviewDecisionResult> DecideAsync(
            Guid runId,
            ReviewDecisionKind decision,
            string actor,
            string? feedback = null,
            CancellationToken cancellationToken = default)
        {
            LastFeedback = feedback;
            return Task.FromResult(ReviewDecisionResult.Failure(
                ReviewDecisionError.Validation,
                "recorded by the test"));
        }
    }

    private static RunDetail BuildDetail(ReviewEvidence review, ReviewDecisionEvidence? decision) => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        "Review the decision path",
        "description",
        "criteria",
        "AgentAtrium",
        "Reviewer",
        "RV",
        "#67e8f9",
        1,
        RunStatus.Succeeded,
        "ses_decision",
        "prompt",
        "summary",
        "reviewed.txt | 1 +",
        "abcdef0123456789abcdef0123456789abcdef01",
        "/tmp/atrium-worktrees/reviewed",
        "atrium/reviewed",
        "dotnet test AgentAtrium.slnx",
        0,
        "Passed!",
        string.Empty,
        12,
        null,
        null,
        OfficeTestSupport.Now.AddMinutes(-2),
        OfficeTestSupport.Now,
        TimeSpan.FromMinutes(2),
        0.01m,
        100,
        [],
        WorkItemStatus.Review,
        "dev",
        review,
        decision);

    /// <summary>Applies one UI culture for the duration of the call and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previousCulture;
        private readonly System.Globalization.CultureInfo _previousUiCulture;

        public CultureScope(string culture)
        {
            var resolved = System.Globalization.CultureInfo.GetCultureInfo(culture);
            _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            _previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentCulture = resolved;
            System.Globalization.CultureInfo.CurrentUICulture = resolved;
        }

        public void Dispose()
        {
            System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
