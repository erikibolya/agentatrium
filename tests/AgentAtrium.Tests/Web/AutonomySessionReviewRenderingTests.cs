using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Autonomy;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Components.Runs;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the real autonomy session review page and the feature card through the same component
/// renderer the browser uses. The assertions cover the persisted report fields, evidence and risk,
/// the control visibility rule and the re-read after a decision.
/// </summary>
[Collection(DatabaseCollectionB.Name)]
public sealed class AutonomySessionReviewRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Page_RendersThePersistedReportFeaturesEvidenceRiskAndEligibleControls()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            features: 2,
            includeEvidence: true);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var page = await renderer.RenderAsync<AutonomySessionReviewPage>(PageParameters(scenario.Session.Id));
        var html = renderer.GetHtml(page.ComponentId);

        // The shared app header renders the Runs section and the autonomy-review badge; the
        // page must not fall back to an unresolved <RunsHeader> element (RZ10012).
        Assert.Contains("data-testid=\"app-header\"", html);
        Assert.Contains("data-testid=\"app-header-badge\"", html);
        Assert.Contains("Autonomy review", html);

        // The review page is reachable from the banner; the raw persisted report stays one click away.
        Assert.Contains("data-testid=\"autonomy-session-full-report\"", html);
        Assert.Contains($"href=\"/autonomy/{scenario.Session.Id}\"", html);

        // Session header and persisted report.
        Assert.Contains("data-testid=\"autonomy-session-header\"", html);
        Assert.Contains("Ship the next reviewed feature slice.", html);
        Assert.Contains("data-testid=\"autonomy-session-status\"", html);
        Assert.Contains("waiting for decision", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-testid=\"autonomy-session-merge-target\"", html);
        Assert.Contains("merge into dev", html);
        Assert.Contains("data-testid=\"autonomy-session-report\"", html);
        Assert.Contains(AutonomyReviewScenarioFactory.SessionReportTitle, html);
        Assert.Contains(AutonomyReviewScenarioFactory.SessionReportBody, html);
        Assert.Contains("data-testid=\"autonomy-report\"", html);

        // Two feature cards with the persisted fields.
        Assert.Contains("data-testid=\"autonomy-feature\"", html);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"autonomy-feature\""));
        Assert.Contains("Feature 1: shipped slice", html);
        Assert.Contains("Feature 2: shipped slice", html);
        Assert.Contains("The feature meets its acceptance criteria.", html);
        Assert.Contains("data-testid=\"autonomy-feature-risk\"", html);
        Assert.Contains("data-risk=\"Low\"", html);
        Assert.Contains("low risk", html);
        Assert.Contains("data-testid=\"autonomy-feature-recommendation\"", html);
        Assert.Contains("data-recommendation=\"Approve\"", html);
        Assert.Contains("data-testid=\"autonomy-feature-branch\"", html);
        Assert.Contains("atrium/", html);
        Assert.Contains("data-testid=\"autonomy-feature-commit\"", html);
        Assert.Contains("data-testid=\"autonomy-feature-verify\"", html);
        Assert.Contains("exit 0", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tests passed", html);
        Assert.Contains("data-testid=\"autonomy-feature-finding\"", html);
        Assert.Contains("data-severity=\"Nit\"", html);
        Assert.Contains("data-testid=\"autonomy-feature-evidence-item\"", html);
        Assert.Contains("Feature 1 at 1440 px", html);
        Assert.Contains("Feature 2 at 1440 px", html);
        Assert.Contains($"/api/runs/{scenario.Features[0].Run.Id}/evidence/", html);
        Assert.Contains("data-testid=\"autonomy-feature-evidence-api\"", html);

        // Both features are eligible, so every card offers the three decisions once.
        Assert.Contains("data-can-decide=\"true\"", html);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"autonomy-approve\""));
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"autonomy-reject\""));
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"autonomy-request-changes\""));
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"autonomy-feature-note\""));
    }

    [Fact]
    public async Task Page_WhenTheSessionEnded_KeepsApproveAndRejectButDisablesRequestChanges()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        await using (var db = Database.CreateDbContext())
        {
            var session = await db.AutonomySessions.SingleAsync(row => row.Id == scenario.Session.Id);
            session.Status = AutonomySessionStatus.Completed;
            session.StopReason = AutonomyStopReason.EndTimeReached;
            session.EndedAt = ClockNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var page = await renderer.RenderAsync<AutonomySessionReviewPage>(PageParameters(scenario.Session.Id));
        var html = renderer.GetHtml(page.ComponentId);

        Assert.Contains("data-can-decide=\"true\"", html);
        Assert.Contains("data-can-request-changes=\"false\"", html);
        Assert.Contains("data-testid=\"autonomy-approve\"", html);
        Assert.Contains("data-testid=\"autonomy-reject\"", html);
        Assert.Contains("data-testid=\"autonomy-request-changes\"", html);
        Assert.Contains("data-testid=\"autonomy-feature-session-ended\"", html);
        Assert.Contains("The autonomy session has ended", html);
    }

    [Fact]
    public async Task Page_HidesTheControlsForAReviewerRejectedFeatureAndExplainsTheAutomaticRetry()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            features: 1,
            reviewerVerdict: ReviewVerdict.Reject,
            reviewerFeedback: "The regression test is missing.");
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var page = await renderer.RenderAsync<AutonomySessionReviewPage>(PageParameters(scenario.Session.Id));
        var html = renderer.GetHtml(page.ComponentId);

        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("data-risk=\"High\"", html);
        Assert.Contains("high risk", html);
        Assert.Contains("data-recommendation=\"None\"", html);
        Assert.Contains("reviewer rejected", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("The regression test is missing.", html);
        Assert.Contains("returned to the queue automatically", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-reject\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-request-changes\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-feature-note\"", html);
    }

    [Fact]
    public async Task Card_ApproveMergesAndReReadsThePersistedDecisionWithTheControlsHidden()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var view = await service.GetAsync(scenario.Session.Id);
        Assert.NotNull(view);
        var feature = Assert.Single(view!.Features);
        Assert.True(feature.CanDecide);

        var decided = false;
        var parameters = CardParameters(feature, EventCallback.Factory.Create(this, () => decided = true));
        var card = await renderer.RenderAsync<AutonomyFeatureCard>(parameters);
        var initial = renderer.GetHtml(card.ComponentId);
        Assert.Contains("data-can-decide=\"true\"", initial);
        Assert.Contains("data-testid=\"autonomy-approve\"", initial);

        await InvokeAsync(renderer, card, parameters, card.Component.ApproveAsync);

        Assert.True(decided, "The card must notify the page to re-read after the decision.");
        Assert.Equal(
            WorkItemStatus.Done,
            (await Database.CreateDbContext().TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == feature.TaskId)).Status);
        Assert.True(File.Exists(Path.Combine(repo.Path, scenario.Features[0].FileName)));

        var fresh = await service.GetAsync(scenario.Session.Id);
        Assert.NotNull(fresh);
        var decidedFeature = Assert.Single(fresh!.Features);
        Assert.False(decidedFeature.CanDecide);
        Assert.Equal(AutonomyDecisionKind.Approve, decidedFeature.Decision!.Decision);
        Assert.Equal(ReviewActors.Human, decidedFeature.Decision.Actor);
        Assert.True(decidedFeature.Decision.Merged);

        var freshCard = await renderer.RenderAsync<AutonomyFeatureCard>(
            CardParameters(decidedFeature, EventCallback.Empty));
        var html = renderer.GetHtml(freshCard.ComponentId);
        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("data-testid=\"autonomy-feature-decision\"", html);
        Assert.Contains("data-decision=\"Approve\"", html);
        Assert.Contains("merged dev", html);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-reject\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-request-changes\"", html);
    }

    [Fact]
    public async Task Card_RejectWithANoteBlocksAndRendersThePersistedNote()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var view = await service.GetAsync(scenario.Session.Id);
        var feature = Assert.Single(view!.Features);
        var parameters = CardParameters(feature, EventCallback.Empty);
        var card = await renderer.RenderAsync<AutonomyFeatureCard>(parameters);
        card.Component.SetNote("The evidence does not match the feature.");

        await InvokeAsync(renderer, card, parameters, card.Component.RejectAsync);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.TaskId);
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.HumanBlocked, task.StopReason);
            Assert.Contains("The evidence does not match the feature.", task.StopDetail);
        }

        var fresh = await service.GetAsync(scenario.Session.Id);
        var decided = Assert.Single(fresh!.Features);
        var freshCard = await renderer.RenderAsync<AutonomyFeatureCard>(
            CardParameters(decided, EventCallback.Empty));
        var html = renderer.GetHtml(freshCard.ComponentId);
        Assert.Contains("data-testid=\"autonomy-feature-decision\"", html);
        Assert.Contains("data-decision=\"Reject\"", html);
        Assert.Contains("The evidence does not match the feature.", html);
        Assert.Contains("blocked", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", html);
    }

    [Fact]
    public async Task Page_UnknownSession_RendersNotFoundAndNoDecisionControls()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var page = await renderer.RenderAsync<AutonomySessionReviewPage>(
            PageParameters(Guid.NewGuid()));
        var html = renderer.GetHtml(page.ComponentId);

        Assert.Contains("Session not found", html);
        Assert.Contains("No autonomy session has that id.", html);
        Assert.DoesNotContain("data-testid=\"autonomy-session-header\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-feature\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", html);
        Assert.DoesNotContain("data-testid=\"autonomy-reject\"", html);
    }

    [Fact]
    public async Task Card_RequestChangesRequeuesWithTheNoteAndRendersTheRequeue()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var view = await service.GetAsync(scenario.Session.Id);
        var feature = Assert.Single(view!.Features);
        var parameters = CardParameters(feature, EventCallback.Empty);
        var card = await renderer.RenderAsync<AutonomyFeatureCard>(parameters);
        card.Component.SetNote("Add the regression test for the empty state.");

        await InvokeAsync(renderer, card, parameters, card.Component.RequestChangesAsync);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == feature.TaskId);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Contains("Add the regression test for the empty state.", task.StopDetail);
        }

        var fresh = await service.GetAsync(scenario.Session.Id);
        var decided = Assert.Single(fresh!.Features);
        var freshCard = await renderer.RenderAsync<AutonomyFeatureCard>(
            CardParameters(decided, EventCallback.Empty));
        var html = renderer.GetHtml(freshCard.ComponentId);
        Assert.Contains("data-testid=\"autonomy-feature-decision\"", html);
        Assert.Contains("data-decision=\"RequestChanges\"", html);
        Assert.Contains("Add the regression test for the empty state.", html);
        Assert.Contains("Returned to ready", html);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", html);
    }

    [Fact]
    public async Task Card_StaleDecisionIsATypedConflictAndThePageReReadKeepsThePersistedState()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var service = AutonomyReviewScenarioFactory.CreateService(
            Database,
            new ManualTimeProvider(ClockNow),
            scenario);
        await using var renderer = CreateRenderer(service);

        var view = await service.GetAsync(scenario.Session.Id);
        var stale = Assert.Single(view!.Features);
        Assert.True(stale.CanDecide);

        // Another decision wins between the page read and the click.
        var winner = await service.DecideAsync(
            scenario.Session.Id,
            stale.TaskId,
            stale.RunId!.Value,
            AutonomyDecisionKind.Reject,
            "The feature is out of scope.");
        Assert.True(winner.Succeeded, winner.Message);

        var decided = false;
        var parameters = CardParameters(stale, EventCallback.Factory.Create(this, () => decided = true));
        var card = await renderer.RenderAsync<AutonomyFeatureCard>(parameters);
        await InvokeAsync(renderer, card, parameters, card.Component.ApproveAsync);

        Assert.True(decided, "A failed card action must still ask the page to re-read the persisted state.");
        var html = renderer.GetHtml(card.ComponentId);
        Assert.Contains("data-testid=\"autonomy-feature-error\"", html);
        Assert.Contains("already rejected", html, StringComparison.OrdinalIgnoreCase);

        var fresh = await service.GetAsync(scenario.Session.Id);
        var persisted = Assert.Single(fresh!.Features);
        Assert.False(persisted.CanDecide);
        Assert.Equal(AutonomyDecisionKind.Reject, persisted.Decision!.Decision);

        var freshCard = await renderer.RenderAsync<AutonomyFeatureCard>(
            CardParameters(persisted, EventCallback.Empty));
        var freshHtml = renderer.GetHtml(freshCard.ComponentId);
        Assert.Contains("data-can-decide=\"false\"", freshHtml);
        Assert.Contains("data-decision=\"Reject\"", freshHtml);
        Assert.DoesNotContain("data-testid=\"autonomy-approve\"", freshHtml);
    }

    [Fact]
    public async Task RunReviewPanel_HidesTheControlsAndLinksToTheAutonomySessionPage()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await AutonomyReviewScenarioFactory.SeedAsync(Database, repo, features: 1);
        var runQuery = new RunQueryService(Database.CreateFactory());
        var detail = await runQuery.GetAsync(scenario.Features[0].Run.Id);
        Assert.NotNull(detail);
        Assert.False(detail!.CanDecide);

        var reviewService = ReviewScenarioFactory.CreateService(Database, TimeProvider.System);
        await using var renderer = CreateRenderer(reviewService);
        var component = await renderer.RenderAsync<ReviewPanel>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(ReviewPanel.Detail)] = detail,
                [nameof(ReviewPanel.OnDecided)] = EventCallback.Empty
            }));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("data-testid=\"review-autonomy-link\"", html);
        Assert.Contains($"/autonomy/sessions/{scenario.Session.Id}", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
        Assert.DoesNotContain("data-testid=\"review-feedback\"", html);
    }

    private static async Task InvokeAsync(
        ComponentTestRenderer renderer,
        RenderedComponent<AutonomyFeatureCard> component,
        ParameterView parameters,
        Func<Task> action)
    {
        Task nextRender = Task.CompletedTask;

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await action();
            nextRender = renderer.NextRenderAsync();
            await component.Component.SetParametersAsync(parameters);
        });

        await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static ComponentTestRenderer CreateRenderer(IAutonomySessionReviewService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        AddShellServices(services);
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private static ComponentTestRenderer CreateRenderer(IReviewService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        AddShellServices(services);
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    /// <summary>The shared app header needs the same shell services the application provides.</summary>
    private static void AddShellServices(IServiceCollection services)
    {
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
    }

    private static ParameterView PageParameters(Guid sessionId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(AutonomySessionReviewPage.SessionId)] = sessionId
        });

    private static ParameterView CardParameters(
        AutonomyFeatureView feature,
        EventCallback onDecided) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(AutonomyFeatureCard.Feature)] = feature,
            [nameof(AutonomyFeatureCard.OnDecided)] = onDecided
        });

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
