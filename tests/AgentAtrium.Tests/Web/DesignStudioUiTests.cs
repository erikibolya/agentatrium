#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// D3 UI: the Design Studio renders the current round's three variants with sandboxed previews,
/// the viewport switch and the full-screen view; comments and revision requests require real
/// persisted input; a member never sees an approval control; the board links design and
/// implementation tasks back to the same study; and the brief locks after approval.
/// </summary>
public sealed class DesignStudioUiTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TaskId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid StudyId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Actor = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DS13_StudioRendersThreeVariantsNamesRationalesRoundViewportsAndFullScreen()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-variant\""));
        Assert.Contains("data-testid=\"design-variant-name\"", html);
        Assert.Contains("Compact rail", html);
        Assert.Contains("Editorial grid", html);
        Assert.Contains("Soft cards", html);
        Assert.Contains("Keeps the queue visible", html);
        Assert.Contains("A calmer hierarchy", html);
        Assert.Contains("Airy spacing", html);
        Assert.Contains("data-testid=\"design-studio-round\"", html);
        Assert.Contains("Round 1 of 3", html);
        Assert.Contains("data-testid=\"design-studio-variant-count\"", html);

        // Every card embeds the project-native preview through the read-protected endpoint,
        // sandboxed without allow-scripts or allow-same-origin.
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-variant-preview\""));
        Assert.Equal(3, CountOccurrences(html, "<iframe"));
        Assert.Contains($"/api/designs/{StudyId}/variants/", html);
        Assert.Contains("/preview", html);
        Assert.Equal(3, CountOccurrences(html, " sandbox"));
        Assert.DoesNotContain("allow-scripts", html);
        Assert.DoesNotContain("allow-same-origin", html);
        Assert.Contains("title=\"Preview of Compact rail, round 1\"", html);
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-viewport-desktop-"));
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-viewport-tablet-"));
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-viewport-mobile-"));
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-fullscreen-"));

        // Approval is disabled until exactly one variant is selected.
        Assert.Matches("data-testid=\"design-approve\"[^>]*\\sdisabled[\\s>]", html);
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-select-1"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-select-1\" aria-pressed=\"true\"", html);
        Assert.DoesNotMatch("data-testid=\"design-approve\"[^>]*\\sdisabled[\\s>]", html);

        // The viewport switch is a real interaction: the first card becomes a 390 px phone frame.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-viewport-mobile-0"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-viewport=\"mobile\"", html);
        Assert.Contains("width:390px", html);

        // Full screen opens the same sandboxed preview in a labelled dialog.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-fullscreen-0"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-fullscreen-preview\"", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("data-testid=\"design-fullscreen-close\"", html);
        Assert.Contains("autofocus", html);
        Assert.Contains("Full-screen preview of Compact rail", html);

        // Escape is the keyboard exit from the preview dialog.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "design-fullscreen-preview",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));
        Assert.DoesNotContain("data-testid=\"design-fullscreen-preview\"", renderer.GetHtml(page.ComponentId));
    }

    [Fact]
    public async Task DS13_DesignListShowsStatusRoundVariantCountOwnerAndNextAction()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        service.ListItems =
        [
            new DesignListItem(
                StudyId,
                TaskId,
                ProjectId,
                "Compact board study",
                DesignStudyStatus.Review,
                1,
                3,
                3,
                3,
                "Ada Admin",
                null,
                Now)
        ];
        var services = Services(service, canManage: true);
        await using var renderer = new ComponentTestRenderer(services);
        var page = await renderer.RenderAsync<DesignListPage>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(DesignListPage.Project)] = ProjectId
            }));

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-list-page\"", html);
        Assert.Contains("data-testid=\"design-list-item\"", html);
        Assert.Contains($"href=\"/designs/{StudyId}\"", html);
        Assert.Contains("data-design-status=\"Review\"", html);
        Assert.Contains("Round 1 of 3", html);
        Assert.Contains("3/3 variants", html);
        Assert.Contains("Ada Admin", html);
        Assert.Contains("Review the variants", html);

        // The list also shows the persisted design metrics: cycle, rounds, cost and previews.
        Assert.Contains("data-testid=\"design-metrics\"", html);
        Assert.Contains("data-testid=\"design-metric-approved\"", html);
        Assert.Contains("data-testid=\"design-metric-cycle\"", html);
        Assert.Contains("12.5 h", html);
        Assert.Contains("data-testid=\"design-metric-rounds\"", html);
        Assert.Contains("data-testid=\"design-metric-cost\"", html);
        Assert.Contains("1.25", html);
        Assert.Contains("data-testid=\"design-metric-previews\"", html);
    }

    [Fact]
    public async Task DS14_CommentIsSavedAndReappearsAfterAReload()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using (var first = CreateStudioRenderer(service, canManage: true))
        {
            var page = await first.RenderAsync<DesignStudioPage>(StudioParameters());

            await first.Dispatcher.InvokeAsync(() => first.DispatchEventAsync(
                page.ComponentId,
                "data-testid",
                "design-comment-input",
                "onchange",
                new ChangeEventArgs { Value = "Please align the queue rail with the stats." }));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(
                page.ComponentId,
                "design-comment-submit"));

            var html = first.GetHtml(page.ComponentId);
            Assert.Equal(1, service.CommentCalls);
            Assert.Contains("Please align the queue rail with the stats.", html);
            Assert.Contains("Ada Admin · round 1", html);
            Assert.Contains("data-testid=\"design-comment\"", html);
            Assert.Contains("Comment saved.", html);
        }

        // A fresh page over the same persisted service is the reload the human sees.
        await using var second = CreateStudioRenderer(service, canManage: true);
        var reloaded = await second.RenderAsync<DesignStudioPage>(StudioParameters());
        var reloadedHtml = second.GetHtml(reloaded.ComponentId);
        Assert.Contains("Please align the queue rail with the stats.", reloadedHtml);
        Assert.Contains("Ada Admin · round 1", reloadedHtml);
        Assert.Single(service.StudioComments);
    }

    [Fact]
    public async Task DS14_RevisionRequiresANoteAndTheNoteStartsTheNextRound()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        // An empty note never reaches the service and the round does not move.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-revision-submit"));
        Assert.Equal(0, service.RevisionCalls);
        Assert.Contains("data-testid=\"design-studio-error\"", renderer.GetHtml(page.ComponentId));
        Assert.Contains("Write a revision note", renderer.GetHtml(page.ComponentId));
        Assert.Contains("data-round=\"1\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "design-revision-note",
            "onchange",
            new ChangeEventArgs { Value = "Make the rail denser and keep the queue visible." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-revision-submit"));

        Assert.Equal(1, service.RevisionCalls);
        Assert.Equal("Make the rail denser and keep the queue visible.", service.LastRevisionNote);
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-round=\"2\"", html);
        Assert.Contains("data-design-status=\"RevisionRequested\"", html);
        Assert.Contains("Revision requested", html);
    }

    [Fact]
    public async Task DS14_RoundLimitDisablesRevisionAndExplainsWhy()
    {
        var limited = Studio(DesignStudyStatus.Review) with
        {
            Study = Studio(DesignStudyStatus.Review).Study with { Round = 3 }
        };
        var service = new FakeDesignService(limited);
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-round-limit\"", html);
        Assert.Contains("Round limit reached", html);
        Assert.Matches("data-testid=\"design-revision-submit\"[^>]*\\sdisabled[\\s>]", html);

        // Even a synthetic click on the disabled control never starts a fourth round.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "design-revision-submit"));
        Assert.Equal(0, service.RevisionCalls);
        Assert.Contains("data-round=\"3\"", renderer.GetHtml(page.ComponentId));
    }

    [Fact]
    public async Task DS15_MemberSeesTheStudioAndCommentsButNoDecisionControls()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: false);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-studio-page\"", html);
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"design-variant\""));
        Assert.Contains("data-testid=\"design-comment-input\"", html);
        Assert.Contains("data-testid=\"design-comment-submit\"", html);
        Assert.Contains("data-testid=\"design-variant-comment-input-0\"", html);
        Assert.Contains("data-testid=\"design-member-notice\"", html);
        Assert.Contains("Only a project administrator can approve, reject or request a revision", html);

        Assert.DoesNotContain("data-testid=\"design-decision-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-approve\"", html);
        Assert.DoesNotContain("data-testid=\"design-reject\"", html);
        Assert.DoesNotContain("data-testid=\"design-revision-submit\"", html);
        Assert.DoesNotContain("data-testid=\"design-select-", html);
    }

    [Fact]
    public async Task DS16_BoardRowsLinkDesignTasksToTheStudioAndImplementationTasksBack()
    {
        var design = BuildTask(
            "Design the compact board",
            TaskKind.DesignStudy,
            StudyId,
            DesignStudyStatus.Review);
        var implementation = BuildTask(
            "Implement approved design",
            TaskKind.Implementation,
            StudyId,
            DesignStudyStatus.Approved);

        var designHtml = await RenderRowAsync(design);
        Assert.Contains("data-testid=\"design-studio-link\"", designHtml);
        Assert.Contains($"href=\"/designs/{StudyId}\"", designHtml);
        Assert.Contains(">Open studio<", designHtml);
        Assert.Contains("data-testid=\"design-task-badge\"", designHtml);

        var implementationHtml = await RenderRowAsync(implementation);
        Assert.Contains("data-testid=\"design-studio-link\"", implementationHtml);
        Assert.Contains($"href=\"/designs/{StudyId}\"", implementationHtml);
        Assert.Contains(">View design<", implementationHtml);
        Assert.Contains("data-testid=\"from-design-badge\"", implementationHtml);
    }

    [Fact]
    public async Task DS17_BriefIsEditableInDraftAndReadOnlyAfterApproval()
    {
        var draft = new FakeDesignService(Studio(DesignStudyStatus.Draft));
        await using (var draftRenderer = CreateStudioRenderer(draft, canManage: true))
        {
            var page = await draftRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = draftRenderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-brief-input\"", html);
            Assert.Contains("data-testid=\"design-brief-save\"", html);
            Assert.Contains("data-testid=\"design-brief-approve\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-readonly\"", html);
        }

        var approved = new FakeDesignService(Studio(DesignStudyStatus.BriefApproved));
        await using (var approvedRenderer = CreateStudioRenderer(approved, canManage: true))
        {
            var page = await approvedRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = approvedRenderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-brief-readonly\"", html);
            Assert.Contains("A denser board built from the real components.", html);
            Assert.Contains("data-testid=\"design-brief-readonly-notice\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-input\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-save\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-approve\"", html);
        }
    }

    [Fact]
    public async Task DS22_MissingPreviewArtifactHidesTheIframeAndOffersManagerRebuild()
    {
        var studio = Studio(DesignStudyStatus.Review);
        var missing = studio with
        {
            Variants =
            [
                Variant(0, "Compact rail", "Keeps the queue visible while the office gets more room.", previewAvailable: false),
                Variant(1, "Editorial grid", "A calmer hierarchy with the same persisted data."),
                Variant(2, "Soft cards", "Airy spacing around the board columns.")
            ]
        };
        var service = new FakeDesignService(missing);
        var recovery = new FakeDesignVariantRecoveryService();
        await using var renderer = CreateStudioRenderer(service, canManage: true, recovery: recovery);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        // Two previewable variants keep their iframes; the missing artifact is shown as missing
        // instead of a broken preview URL that would answer with JSON.
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"design-variant-preview\""));
        Assert.Equal(2, CountOccurrences(html, "<iframe"));
        Assert.Contains("data-testid=\"design-variant-preview-missing\"", html);
        Assert.DoesNotContain($"/api/designs/{StudyId}/variants/{VariantId(0)}/preview", html);
        Assert.Contains("data-testid=\"design-rebuild-0\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-rebuild-0"));
        Assert.Equal(1, recovery.Calls);
        Assert.Contains("Preview rebuilt from the retained design source.", renderer.GetHtml(page.ComponentId));

        // A plain member never gets the rebuild action.
        await using var memberRenderer = CreateStudioRenderer(
            new FakeDesignService(missing),
            canManage: false,
            recovery: new FakeDesignVariantRecoveryService());
        var memberPage = await memberRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
        var memberHtml = memberRenderer.GetHtml(memberPage.ComponentId);
        Assert.Contains("data-testid=\"design-variant-preview-missing\"", memberHtml);
        Assert.DoesNotContain("data-testid=\"design-rebuild-0\"", memberHtml);
        Assert.DoesNotContain($"/api/designs/{StudyId}/variants/{VariantId(0)}/preview", memberHtml);
    }

    [Fact]
    public async Task DS18_LivePreviewIsHiddenWhenDisabledAndShownOnlyWhenEnabled()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));

        var disabled = new FakeDesignPreviewService { Enabled = false };
        await using (var renderer = CreateStudioRenderer(service, canManage: true, disabled))
        {
            var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = renderer.GetHtml(page.ComponentId);
            Assert.DoesNotContain("data-testid=\"design-live-preview\"", html);
            Assert.DoesNotContain("data-testid=\"design-live-preview-start\"", html);
        }

        var enabled = new FakeDesignPreviewService { Enabled = true };
        await using (var renderer = CreateStudioRenderer(service, canManage: true, enabled))
        {
            var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-live-preview\"", html);
            Assert.Contains("data-testid=\"design-live-preview-fallback\"", html);

            // The start action needs the final variant, so it is disabled before a selection.
            Assert.Matches("data-testid=\"design-live-preview-start\"[^>]*\\sdisabled[\\s>]", html);
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
                page.ComponentId,
                "design-select-1"));
            html = renderer.GetHtml(page.ComponentId);
            Assert.DoesNotMatch("data-testid=\"design-live-preview-start\"[^>]*\\sdisabled[\\s>]", html);

            // Starting publishes the signed URL, the expiry and a stop action.
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
                page.ComponentId,
                "design-live-preview-start"));
            Assert.Equal(1, enabled.StartCalls);
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-preview-status=\"Ready\"", html);
            Assert.Contains("data-testid=\"design-live-preview-open\"", html);
            Assert.Contains("token=signed", html);
            Assert.Contains("data-testid=\"design-live-preview-expiry\"", html);
            Assert.Contains("data-expires-at=", html);
            Assert.Contains("data-testid=\"design-live-preview-stop\"", html);

            // Stopping returns the studio to the static snapshot.
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
                page.ComponentId,
                "design-live-preview-stop"));
            Assert.Equal(1, enabled.StopCalls);
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-preview-status=\"Stopped\"", html);
            Assert.Contains("data-testid=\"design-live-preview-fallback\"", html);
            Assert.DoesNotContain("data-testid=\"design-live-preview-stop\"", html);
        }
    }

    [Fact]
    public async Task DS18_MemberSeesTheLivePreviewButCannotStartOrStopIt()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var previews = new FakeDesignPreviewService { Enabled = true };
        await using var renderer = CreateStudioRenderer(service, canManage: false, previews);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-live-preview\"", html);
        Assert.Contains("data-testid=\"design-live-preview-member-notice\"", html);
        Assert.DoesNotContain("data-testid=\"design-live-preview-start\"", html);
        Assert.DoesNotContain("data-testid=\"design-live-preview-stop\"", html);
    }

    [Fact]
    public async Task DS18_KnowledgeNoticeIsShownOnlyWhenTheProposalExistsAndReflectsItsStatus()
    {
        var approved = Studio(DesignStudyStatus.Approved);

        await using (var missing = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = null }),
            canManage: true))
        {
            var page = await missing.RenderAsync<DesignStudioPage>(StudioParameters());
            Assert.DoesNotContain("data-testid=\"design-knowledge-proposal\"", missing.GetHtml(page.ComponentId));
        }

        await using (var proposed = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = KnowledgeStatus.Proposed }),
            canManage: true))
        {
            var page = await proposed.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = proposed.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-knowledge-proposal\"", html);
            Assert.Contains("data-knowledge-status=\"Proposed\"", html);
            Assert.Contains("A human must approve it", html);
        }

        await using (var active = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = KnowledgeStatus.Active }),
            canManage: true))
        {
            var page = await active.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = active.GetHtml(page.ComponentId);
            Assert.Contains("data-knowledge-status=\"Active\"", html);
            Assert.Contains("active project knowledge", html);
            Assert.DoesNotContain("A human must approve it", html);
        }
    }

    private static DesignStudioView Studio(DesignStudyStatus status) => new(
        new DesignStudyView(
            StudyId,
            ProjectId,
            TaskId,
            "Compact board study",
            "A denser board built from the real components.",
            status,
            1,
            3,
            3,
            null,
            null,
            status == DesignStudyStatus.Draft ? null : Now,
            status == DesignStudyStatus.Draft ? null : Actor,
            null,
            "blazor-static",
            Now,
            Now),
        [
            Variant(0, "Compact rail", "Keeps the queue visible while the office gets more room."),
            Variant(1, "Editorial grid", "A calmer hierarchy with the same persisted data."),
            Variant(2, "Soft cards", "Airy spacing around the board columns.")
        ],
        []);

    private static DesignVariantView Variant(
        int index,
        string name,
        string rationale,
        bool previewAvailable = true) => new(
        VariantId(index),
        1,
        index,
        name,
        rationale,
        DesignVariantStatus.Rendered,
        $"render/{index}",
        $"hash-{index}",
        PreviewAvailable: previewAvailable);

    private static Guid VariantId(int index) =>
        Guid.Parse($"aaaaaaaa-aaaa-4aaa-8aaa-{index:D12}");

    private static ParameterView StudioParameters() =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(DesignStudioPage.StudyId)] = StudyId
        });

    private static ComponentTestRenderer CreateStudioRenderer(
        FakeDesignService service,
        bool canManage,
        FakeDesignPreviewService? previews = null,
        FakeDesignVariantRecoveryService? recovery = null) =>
        new(Services(service, canManage, previews, recovery));

    private static ServiceProvider Services(
        FakeDesignService service,
        bool canManage,
        FakeDesignPreviewService? previews = null,
        FakeDesignVariantRecoveryService? recovery = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDesignService>(service);
        services.AddSingleton<IDesignPreviewService>(previews ?? new FakeDesignPreviewService());
        services.AddSingleton<IDesignVariantRecoveryService>(recovery ?? new FakeDesignVariantRecoveryService());
        services.AddSingleton<IDesignMetricsService>(new FakeDesignMetricsService());
        services.AddSingleton<IProjectAccess>(new FakeProjectAccess(canManage));
        services.AddSingleton<IProjectDirectory>(new FakeProjectDirectory());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services.BuildServiceProvider();
    }

    private static async Task<string> RenderRowAsync(TaskCard task)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(
            new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(
            provider,
            NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(TaskRowView.Task)] = task,
                [nameof(TaskRowView.PriorityEditable)] = false,
                [nameof(TaskRowView.LiveTickInterval)] = TimeSpan.Zero
            });
            var output = await renderer.RenderComponentAsync<TaskRowView>(parameters);
            return output.ToHtmlString();
        });
    }

    private static TaskCard BuildTask(
        string title,
        TaskKind kind,
        Guid studyId,
        DesignStudyStatus status) => new(
        Guid.NewGuid(),
        title,
        kind == TaskKind.DesignStudy ? "Designer" : "Programmer",
        kind == TaskKind.DesignStudy ? WorkItemStatus.Review : WorkItemStatus.Ready,
        2,
        "Milo",
        "MI",
        "#67e8f9",
        Now.AddMinutes(-30),
        "Persisted task description",
        Now.AddHours(-2),
        Kind: kind,
        DesignStudyId: studyId,
        DesignStudyTitle: "Compact board study",
        DesignStudyStatus: status);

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

    private sealed class FakeDesignVariantRecoveryService : IDesignVariantRecoveryService
    {
        public int Calls { get; private set; }

        public Task<DesignVariantRecoveryResult> RebuildVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(DesignVariantRecoveryResult.Ok(
                new DesignVariantView(
                    variantId,
                    1,
                    0,
                    "Compact rail",
                    "Keeps the queue visible.",
                    DesignVariantStatus.Rendered,
                    "render/0",
                    "hash-0",
                    PreviewAvailable: true)));
        }
    }

    private sealed class FakeDesignService : IDesignService
    {
        private DesignStudioView _studio;

        public FakeDesignService(DesignStudioView studio) => _studio = studio;

        public IReadOnlyList<DesignListItem> ListItems { get; set; } = [];

        public int CommentCalls { get; private set; }
        public int RevisionCalls { get; private set; }
        public string? LastRevisionNote { get; private set; }
        public int ApproveCalls { get; private set; }
        public int RejectCalls { get; private set; }
        public List<DesignCommentView> StudioComments => _studio.Comments.ToList();

        public Task<DesignStudioView?> GetStudioAsync(
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudioView?>(_studio);

        public Task<IReadOnlyList<DesignListItem>> ListAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ListItems);

        public Task<DesignOperationResult> AddCommentAsync(
            Guid projectId,
            Guid studyId,
            string body,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            CommentCalls++;
            var comment = new DesignCommentView(
                Guid.NewGuid(),
                variantId,
                _studio.Study.Round,
                "Ada Admin",
                DesignCommentAuthorKind.Human,
                body.Trim(),
                Now);
            _studio = _studio with { Comments = [.. _studio.Comments, comment] };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> RequestRevisionAsync(
            Guid projectId,
            Guid studyId,
            string? note,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(note))
            {
                return Task.FromResult(DesignOperationResult.Failed(
                    DesignError.RevisionNoteRequired,
                    "Write a revision note"));
            }

            RevisionCalls++;
            LastRevisionNote = note;
            _studio = _studio with
            {
                Study = _studio.Study with
                {
                    Status = DesignStudyStatus.RevisionRequested,
                    Round = _studio.Study.Round + 1
                }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> ApproveVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            ApproveCalls++;
            _studio = _studio with
            {
                Study = _studio.Study with
                {
                    Status = DesignStudyStatus.Approved,
                    SelectedVariantId = variantId,
                    SelectedVariantHash = "hash"
                }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> RejectAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            RejectCalls++;
            _studio = _studio with
            {
                Study = _studio.Study with { Status = DesignStudyStatus.Rejected }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignStudyView?> GetAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_studio.Study);

        public Task<DesignStudyView?> GetByTaskAsync(
            Guid projectId,
            Guid taskId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_studio.Study);

        public Task<DesignOperationResult> UpdateBriefAsync(
            Guid projectId,
            Guid studyId,
            string brief,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            _studio = _studio with
            {
                Study = _studio.Study with { Brief = brief }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> ApproveBriefAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            _studio = _studio with
            {
                Study = _studio.Study with { Status = DesignStudyStatus.BriefApproved }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> CreateAsync(
            Guid projectId,
            DesignCreateInput input,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> CancelAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> AddVariantAsync(
            Guid projectId,
            Guid studyId,
            DesignVariantInput input,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDesignPreviewService : IDesignPreviewService
    {
        private DesignPreviewSessionView? _session;

        public bool Enabled { get; set; }

        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }

        public DesignPreviewSessionView? Session => _session;

        public Task<DesignPreviewSessionView?> GetLatestAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_session);

        public Task<DesignPreviewOperationResult> StartAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            StartCalls++;
            _session = new DesignPreviewSessionView(
                Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"),
                studyId,
                variantId,
                DesignPreviewStatus.Ready,
                $"/api/designs/{studyId}/live-preview/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb?token=signed",
                Now,
                DateTimeOffset.UtcNow.AddHours(4),
                null,
                null);
            return Task.FromResult(DesignPreviewOperationResult.Ok(_session));
        }

        public Task<DesignPreviewOperationResult> StopAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            StopCalls++;
            _session = _session is null
                ? null
                : _session with
                {
                    Status = DesignPreviewStatus.Stopped,
                    Url = null,
                    StoppedAt = Now
                };
            return Task.FromResult(
                _session is null
                    ? DesignPreviewOperationResult.Failed(DesignError.DesignNotFound, "missing")
                    : DesignPreviewOperationResult.Ok(_session));
        }

        public Task<int> ExpireAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<DesignPreviewAccessResult> AuthorizeOpenAsync(
            Guid studyId,
            Guid sessionId,
            string? token,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());

        public Task<DesignPreviewAccessResult> AuthorizeSessionAsync(
            Guid studyId,
            Guid sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());
    }

    private sealed class FakeDesignMetricsService : IDesignMetricsService
    {
        public Task<DesignMetrics> GetAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesignMetrics(1, 1, 1, 12.5, 2, 1.25m, 1));
    }

    private sealed class FakeProjectAccess(bool canManage) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(capability == ProjectCapability.ManageProject && !canManage
                ? ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId)
                : ProjectAccessDecision.AllowedAccess(projectId, canManage, canManage));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(canManage);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Actor);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    private sealed class FakeProjectDirectory : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(ProjectId, "Atrium")
            ]);
    }
}
