using System.Net;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Knowledge;
using AgentAtrium.Web.Components.Pages;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the real knowledge pages through <see cref="Microsoft.AspNetCore.Components.Web.HtmlRenderer"/>
/// over persisted rows. The assertions target the rendered text, classes and data-testids from
/// docs/KNOWLEDGE_UI.md, including the controls a normal member must not see.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgePageRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly KnowledgeActor Extractor = KnowledgeActor.System("agent:extractor");

    [Fact]
    public async Task ProjectKnowledge_RendersHeaderStatsFiltersCardsAndDefaultApprovedFilter()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-page\"", html);
        Assert.Contains("data-testid=\"knowledge-nav\"", html);
        Assert.Contains("data-testid=\"knowledge-nav-proposals\"", html);
        Assert.Contains("data-testid=\"knowledge-title\"", html);
        Assert.Contains("Project knowledge", text);
        Assert.Contains(seed.ProjectName, text);
        Assert.Contains("data-testid=\"knowledge-project-context\"", html);
        Assert.Contains("data-testid=\"knowledge-stat-approved\"", html);
        Assert.Contains("data-testid=\"knowledge-stat-review-due\"", html);
        Assert.Contains("data-testid=\"knowledge-stat-pinned\"", html);
        Assert.Contains("data-testid=\"knowledge-stat-proposals\"", html);
        Assert.Contains("data-testid=\"knowledge-search\"", html);
        Assert.Contains("data-testid=\"knowledge-filter-status\"", html);
        Assert.Contains("data-testid=\"knowledge-filter-scope\"", html);
        Assert.Contains("data-testid=\"knowledge-filter-role\"", html);
        Assert.Contains("data-testid=\"knowledge-filter-sort\"", html);
        Assert.Contains("data-testid=\"knowledge-result-count\"", html);
        Assert.Contains("data-testid=\"knowledge-list\"", html);
        Assert.Contains("data-testid=\"knowledge-card\"", html);
        Assert.Contains("data-testid=\"knowledge-card-status\"", html);
        Assert.Contains("data-testid=\"knowledge-card-scope\"", html);
        Assert.Contains("data-testid=\"knowledge-card-updated\"", html);
        Assert.Contains("data-entry-id=\"" + seed.ApprovedEntryId + "\"", html);
        Assert.Contains("data-scope=\"project\"", html);
        Assert.Contains("data-status=\"approved\"", html);
        Assert.Contains("data-review-due=\"false\"", html);
        Assert.Contains("Deploy gate must be green before merge", text);
        Assert.Contains("The deploy gate must be green before merge.", text);
        Assert.Contains("Approved", text);
        Assert.Contains("Version 3", text);
        Assert.Contains("/knowledge/" + seed.Graph.ProjectId + "/entries/" + seed.ApprovedEntryId, html);
        Assert.Contains("data-testid=\"knowledge-new-entry\"", html);
        Assert.Contains("data-testid=\"knowledge-open-inbox\"", html);

        // The default filter is approved: a pending proposal belongs to the inbox, not this list.
        Assert.DoesNotContain("Pending lesson that is not approved", text);
        Assert.Contains("data-testid=\"knowledge-card\"", html);
    }

    [Fact]
    public async Task ProjectKnowledge_ReviewerAuthorIsOfferedSaveAndApprove_AndMemberIsNot()
    {
        var seed = await SeedAsync();
        var factory = Database.CreateFactory();

        await using (var reviewerProvider = KnowledgeUiTestSupport.CreateProvider(
                         factory,
                         new StubKnowledgeAccess
                         {
                             IsAdmin = false,
                             CanReview = true,
                             AccountId = seed.Member.Id
                         },
                         new StubCurrentAccount(seed.Member.Id)))
        {
            var reviewerHtml = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
                reviewerProvider,
                new Dictionary<string, object?>
                {
                    ["ProjectId"] = seed.Graph.ProjectId,
                    ["OpenEditorOnLoad"] = true
                });

            Assert.Contains("data-testid=\"knowledge-editor\"", reviewerHtml);
            Assert.Contains("data-testid=\"knowledge-editor-save-approve\"", reviewerHtml);
            Assert.Contains("Save and approve", WebUtility.HtmlDecode(reviewerHtml));
        }

        await using (var memberProvider = KnowledgeUiTestSupport.CreateProvider(
                         factory,
                         new StubKnowledgeAccess
                         {
                             IsAdmin = false,
                             CanReview = false,
                             AccountId = seed.Member.Id
                         },
                         new StubCurrentAccount(seed.Member.Id)))
        {
            var memberHtml = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
                memberProvider,
                new Dictionary<string, object?>
                {
                    ["ProjectId"] = seed.Graph.ProjectId,
                    ["OpenEditorOnLoad"] = true
                });

            Assert.Contains("data-testid=\"knowledge-editor\"", memberHtml);
            Assert.Contains("data-testid=\"knowledge-editor-submit\"", memberHtml);
            Assert.DoesNotContain("data-testid=\"knowledge-editor-save-approve\"", memberHtml);
        }
    }

    [Fact]
    public async Task KnowledgePages_RenderTheDesignClassesAndKeepCardsSingleAnchors()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });

        // The page frame, stat cards, list and chips use the slate recipes from docs/KNOWLEDGE_UI.md.
        Assert.Contains(
            "data-testid=\"knowledge-page\" class=\"min-h-screen bg-[#0b1120] text-[#e2e8f0] antialiased\"",
            html);
        Assert.Contains("block rounded-2xl border border-[#334155] bg-[#172033] p-4", html);
        Assert.Contains("data-testid=\"knowledge-list\" class=\"mt-4 space-y-2\"", html);
        Assert.Contains(
            "inline-flex items-center gap-1 rounded-full border px-2 py-0.5 font-mono text-[10px] font-semibold uppercase tracking-[0.12em] border-[#34d399]/30",
            html);
        Assert.Contains(
            "inline-flex items-center gap-2 rounded-xl border border-[#38bdf8]/40 bg-[#38bdf8]/10 px-3.5 py-2 text-[12px] font-semibold text-[#7dd3fc]",
            html);

        // A card is one anchor: no interactive control may be nested inside it.
        var cards = Regex.Matches(html, "<a data-testid=\"knowledge-card\".*?</a>", RegexOptions.Singleline);
        Assert.NotEmpty(cards);
        foreach (Match card in cards)
        {
            Assert.DoesNotContain("<button", card.Value, StringComparison.OrdinalIgnoreCase);
            // Exactly one anchor: the card itself.
            Assert.Equal(1, card.Value.Split("<a ", StringSplitOptions.None).Length - 1);
        }

        var entryHtml = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId
            });
        Assert.Contains(
            "data-testid=\"knowledge-entry-body\" class=\"rounded-2xl border border-[#334155] bg-[#111827] p-5 lg:p-6\"",
            entryHtml);
        Assert.Contains(
            "data-testid=\"knowledge-entry-history\" class=\"mt-4 rounded-2xl border border-[#334155] bg-[#111827] p-5\"",
            entryHtml);
        Assert.Contains("class=\"atrium-prose mt-3\"", entryHtml);
        Assert.Contains("lg:grid-cols-[minmax(0,1fr)_340px]", entryHtml);
    }

    [Fact]
    public async Task KnowledgePages_RenderEnglishCopyForEveryNewPage()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = true, AccountId = seed.Member.Id });

        var project = WebUtility.HtmlDecode(await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId }));
        Assert.Contains("Project knowledge", project);
        Assert.Contains("Curated guidance injected into every run in this project", project);
        Assert.Contains("New entry", project);
        Assert.Contains("Waiting for review", project);

        var role = WebUtility.HtmlDecode(await KnowledgeUiTestSupport.RenderAsync<RoleKnowledge>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["RoleId"] = seed.Graph.BuilderRoleId
            }));
        Assert.Contains("Role knowledge", role);
        Assert.Contains("Guidance injected only for agents with the selected role", role);
        Assert.Contains("New role entry", role);

        var inbox = WebUtility.HtmlDecode(await KnowledgeUiTestSupport.RenderAsync<KnowledgeInbox>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId }));
        Assert.Contains("Proposal inbox", inbox);
        Assert.Contains("New entries and edits waiting for a decision", inbox);
        Assert.Contains("Waiting for review", inbox);

        var entry = WebUtility.HtmlDecode(await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId
            }));
        Assert.Contains("Knowledge entry", entry);
        Assert.Contains("Version history", entry);
        Assert.Contains("Review after", entry);
        Assert.Contains("Tags", entry);

        var proposal = WebUtility.HtmlDecode(await KnowledgeUiTestSupport.RenderAsync<KnowledgeProposalPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["ProposalId"] = seed.EditProposalId
            }));
        Assert.Contains("Edit proposal for", proposal);
        Assert.Contains("Current", proposal);
        Assert.Contains("Proposed", proposal);
        Assert.Contains("Metadata changes", proposal);
    }

    [Fact]
    public async Task ProjectKnowledge_RendersStaleAndRoleScopeMarkers()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = true, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-review-due=\"true\"", html);
        Assert.Contains("Review due", text);
        Assert.Contains("data-testid=\"knowledge-card-role\"", html);
        Assert.Contains("Role guideline on release", text);
        Assert.Contains("data-scope=\"role\"", html);
        Assert.Contains("deploy", text);
        Assert.Contains("+1", text);
    }

    [Fact]
    public async Task ProjectKnowledge_QueryProjectSelectsTheSameProjectAsTheNavigationLink()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = false });
        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectQuery"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains(seed.ProjectName, text);
        Assert.Contains("data-testid=\"knowledge-open-inbox\"", html);
        Assert.Contains($"/knowledge/{seed.Graph.ProjectId}/proposals", html);
    }

    [Fact]
    public async Task ProjectKnowledge_EmptyProjectRendersTheEmptyState()
    {
        KnowledgeGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(db);
        }

        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true });
        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-empty\"", html);
        Assert.Contains("No project knowledge yet", text);
    }

    [Fact]
    public async Task ProjectKnowledge_ArchivedProjectHidesWritesAndShowsTheBanner()
    {
        var seed = await SeedAsync();
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == seed.Graph.ProjectId);
            project.ArchivedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true });
        var html = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-project-archived-banner\"", html);
        Assert.Contains("Knowledge is read-only until the project is restored", text);
        Assert.DoesNotContain("data-testid=\"knowledge-new-entry\"", html);
    }

    [Fact]
    public async Task RoleKnowledge_RendersTheSelectorAndOnlyThatRolesEntries()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true });

        var html = await KnowledgeUiTestSupport.RenderAsync<RoleKnowledge>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["RoleId"] = seed.Graph.BuilderRoleId
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-role-select\"", html);
        Assert.Contains("data-testid=\"knowledge-role-summary\"", html);
        Assert.Contains("Role knowledge", text);
        Assert.Contains("Role guideline on release", text);
        Assert.DoesNotContain("Deploy gate must be green before merge", text);
        Assert.Contains("data-testid=\"knowledge-new-role-entry\"", html);
        Assert.Contains("data-testid=\"knowledge-list\"", html);
    }

    [Fact]
    public async Task RoleKnowledge_UnknownRoleRendersTheNotFoundPanel()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true });

        var html = await KnowledgeUiTestSupport.RenderAsync<RoleKnowledge>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["RoleId"] = Guid.NewGuid()
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-role-not-found\"", html);
        Assert.Contains("This role does not exist in the project", text);
    }

    [Fact]
    public async Task Inbox_RendersProposalCardAndReviewerActions()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = true, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeInbox>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-inbox\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-stat-pending\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-stat-new\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-stat-edits\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-stat-stale\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-search\"", html);
        Assert.Contains("data-testid=\"knowledge-inbox-list\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-card\"", html);
        Assert.Contains("data-kind=\"new\"", html);
        Assert.Contains("data-status=\"pending\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-kind\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-status\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-submitter\"", html);
        Assert.Contains("Pending lesson that is not approved", text);
        Assert.Contains("data-testid=\"knowledge-proposal-approve\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-reject\"", html);
    }

    [Fact]
    public async Task Inbox_MemberWithoutReviewSeesOpenOnly()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = false, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeInbox>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-proposal-card\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-open\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-proposal-approve\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-proposal-reject\"", html);
        Assert.Contains("Only a reviewer or administrator can decide proposals", text);
    }

    [Fact]
    public async Task EntryDetail_RendersSanitizedMarkdownSourceVersionsAndReviewState()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = true, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-entry\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-title\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-status\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-body\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-details\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-source\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-tags\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-review\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-proposals\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-history\"", html);
        Assert.Contains("data-testid=\"knowledge-version-list\"", html);
        Assert.Contains("data-testid=\"knowledge-version-row\"", html);
        Assert.Contains("data-testid=\"knowledge-version-current\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-source-task\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-proposal-open\"", html);
        Assert.Contains("The deploy gate must be <strong>green</strong> before merge.", html);
        Assert.Contains("<strong>green</strong>", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;b&gt;raw html&lt;/b&gt;", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("https://example.test/runbook", html);
        Assert.Contains("rel=\"noopener noreferrer\"", html);
        Assert.Contains("v2", text);
        Assert.Contains("Version history", text);
        Assert.Contains("data-testid=\"knowledge-entry-edit\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-pin\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-confirm-review\"", html);
        // A reviewer may not archive, restore or supersede.
        Assert.DoesNotContain("data-testid=\"knowledge-entry-archive\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-supersede\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-curation\"", html);
    }

    [Fact]
    public async Task EntryDetail_AdminSeesDestructiveCurationControls()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId
            });

        Assert.Contains("data-testid=\"knowledge-entry-curation\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-archive\"", html);
        Assert.Contains("data-testid=\"knowledge-entry-supersede\"", html);
        Assert.Contains("Curation", WebUtility.HtmlDecode(html));
        Assert.Contains("Only an administrator can do that", WebUtility.HtmlDecode(html));
        // The card has its own heading; the denial copy is the explanation, never the title.
        Assert.DoesNotContain(
            ">Only an administrator can do that.</h2>",
            html);
    }

    [Fact]
    public async Task EntryDetail_StaleEntryRendersEachMutationControlOnce()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.RoleEntryId
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-entry-stale-banner\"", html);
        Assert.Contains("Review due on", text);
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"knowledge-entry-edit\""));
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"knowledge-entry-confirm-review\""));
    }

    [Fact]
    public async Task EntryDetail_MemberWithoutReviewSeesNoDestructiveOrCuratorControls()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = false, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId
            });

        Assert.Contains("data-testid=\"knowledge-entry-edit\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-pin\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-confirm-review\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-curation\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-archive\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-supersede\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-restore\"", html);
    }

    [Fact]
    public async Task EntryDetail_HistoricalVersionIsReadOnly()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ApprovedEntryId,
                ["Version"] = 1
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-entry-historical-banner\"", html);
        Assert.Contains("Viewing version 1 of 3", text);
        Assert.Contains("data-testid=\"knowledge-entry-back-current\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-edit\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-pin\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-archive\"", html);
        Assert.Contains("data-testid=\"knowledge-version-view\"", html);
    }

    [Fact]
    public async Task EntryDetail_ArchivedAndSupersededBannersRender()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var archived = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.ArchivedEntryId
            });
        Assert.Contains("data-testid=\"knowledge-entry-archived-banner\"", archived);
        Assert.Contains("data-testid=\"knowledge-entry-restore\"", archived);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-edit\"", archived);

        var superseded = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["EntryId"] = seed.SupersededEntryId
            });
        Assert.Contains("data-testid=\"knowledge-entry-superseded-banner\"", superseded);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-restore\"", superseded);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-archive\"", superseded);
    }

    [Fact]
    public async Task ProposalPage_RendersEditPanesAndDecisionRail()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = true, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeProposalPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["ProposalId"] = seed.EditProposalId
            });
        var text = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"knowledge-proposal\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-title\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-current\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-proposed\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-metadata\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-approve\"", html);
        Assert.Contains("data-testid=\"knowledge-proposal-reject\"", html);
        Assert.Contains("Edit proposal for", text);
        Assert.Contains("Current", text);
        Assert.Contains("Proposed", text);
    }

    [Fact]
    public async Task ProposalPage_MemberWithoutReviewCannotDecide()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = false, CanReview = false, AccountId = seed.Member.Id });

        var html = await KnowledgeUiTestSupport.RenderAsync<KnowledgeProposalPage>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["ProposalId"] = seed.EditProposalId
            });
        var text = WebUtility.HtmlDecode(html);

        // The full proposal stays readable; the decision rail is a note, never a button.
        Assert.Contains("data-testid=\"knowledge-proposal-proposed\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-proposal-approve\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-proposal-reject\"", html);
        Assert.DoesNotContain("data-testid=\"knowledge-approve-confirm\"", html);
        Assert.Contains("Only a reviewer or administrator can decide proposals", text);
    }

    [Fact]
    public async Task ProjectSettings_RoleRowLinksToRoleKnowledge()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var settingsHtml = await KnowledgeUiTestSupport.RenderAsync<ProjectSettings>(
            provider,
            new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
        var decoded = WebUtility.HtmlDecode(settingsHtml);

        Assert.Contains("data-testid=\"settings-role-knowledge\"", settingsHtml);
        Assert.Contains("data-testid=\"settings-role-knowledge-count\"", settingsHtml);
        Assert.Contains("data-role-id=\"" + seed.Graph.BuilderRoleId + "\"", settingsHtml);
        Assert.Contains(
            "/knowledge/" + seed.Graph.ProjectId + "/roles/" + seed.Graph.BuilderRoleId,
            settingsHtml);

        // Following the rendered href lands on the role page for that role.
        var roleHtml = await KnowledgeUiTestSupport.RenderAsync<RoleKnowledge>(
            provider,
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.ProjectId,
                ["RoleId"] = seed.Graph.BuilderRoleId
            });
        Assert.Contains("data-testid=\"knowledge-role-select\"", roleHtml);
        Assert.Contains("Role guideline on release", WebUtility.HtmlDecode(roleHtml));
    }

    [Fact]
    public async Task KnowledgePages_RenderCzechCopyAndKeepTheTestIds()
    {
        var seed = await SeedAsync();
        await using var provider = KnowledgeUiTestSupport.CreateProvider(
            Database.CreateFactory(),
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true, AccountId = seed.Admin.Id });

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        string projectHtml;
        string roleHtml;
        string inboxHtml;
        string entryHtml;
        string proposalHtml;
        try
        {
            var czech = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentCulture = czech;
            System.Globalization.CultureInfo.CurrentUICulture = czech;
            projectHtml = await KnowledgeUiTestSupport.RenderAsync<ProjectKnowledge>(
                provider,
                new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
            roleHtml = await KnowledgeUiTestSupport.RenderAsync<RoleKnowledge>(
                provider,
                new Dictionary<string, object?>
                {
                    ["ProjectId"] = seed.Graph.ProjectId,
                    ["RoleId"] = seed.Graph.BuilderRoleId
                });
            inboxHtml = await KnowledgeUiTestSupport.RenderAsync<KnowledgeInbox>(
                provider,
                new Dictionary<string, object?> { ["ProjectId"] = seed.Graph.ProjectId });
            entryHtml = await KnowledgeUiTestSupport.RenderAsync<KnowledgeEntryPage>(
                provider,
                new Dictionary<string, object?>
                {
                    ["ProjectId"] = seed.Graph.ProjectId,
                    ["EntryId"] = seed.ApprovedEntryId
                });
            proposalHtml = await KnowledgeUiTestSupport.RenderAsync<KnowledgeProposalPage>(
                provider,
                new Dictionary<string, object?>
                {
                    ["ProjectId"] = seed.Graph.ProjectId,
                    ["ProposalId"] = seed.EditProposalId
                });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }

        var projectText = WebUtility.HtmlDecode(projectHtml);
        var inboxText = WebUtility.HtmlDecode(inboxHtml);

        Assert.Contains("Znalosti projektu", projectText);
        Assert.Contains("Schránka návrhů", projectText);
        Assert.Contains("Nový záznam", projectText);
        Assert.Contains("K revizi", projectText);
        Assert.Contains("Hledat v názvu, textu, štítcích nebo zdroji", projectText);
        Assert.DoesNotContain(">Project knowledge<", projectText);
        Assert.Contains("data-testid=\"knowledge-page\"", projectHtml);
        Assert.Contains("data-testid=\"knowledge-stat-approved\"", projectHtml);
        Assert.Contains("data-testid=\"knowledge-card\"", projectHtml);

        var roleText = WebUtility.HtmlDecode(roleHtml);
        Assert.Contains("Znalosti role", roleText);
        Assert.Contains("Doporučení vkládaná jen agentům s vybranou rolí", roleText);
        Assert.Contains("Nový záznam role", roleText);
        Assert.Contains("Agentů:", roleText);
        Assert.DoesNotContain(">Role knowledge<", roleText);
        Assert.Contains("data-testid=\"knowledge-role-select\"", roleHtml);
        Assert.Contains("data-testid=\"knowledge-new-role-entry\"", roleHtml);
        Assert.Contains("data-testid=\"knowledge-list\"", roleHtml);

        Assert.Contains("Schránka návrhů", inboxText);
        Assert.Contains("Čeká na revizi", inboxText);
        Assert.Contains("data-testid=\"knowledge-inbox\"", inboxHtml);
        Assert.Contains("data-testid=\"knowledge-proposal-card\"", inboxHtml);

        var entryText = WebUtility.HtmlDecode(entryHtml);
        Assert.Contains("Historie verzí", entryText);
        Assert.Contains("Rozsah", entryText);
        Assert.Contains("Zdroj", entryText);
        Assert.Contains("Upraveno", entryText);
        Assert.DoesNotContain(">Version history<", entryText);
        Assert.Contains("data-testid=\"knowledge-entry\"", entryHtml);
        Assert.Contains("data-testid=\"knowledge-entry-body\"", entryHtml);
        Assert.Contains("data-testid=\"knowledge-version-list\"", entryHtml);

        var proposalText = WebUtility.HtmlDecode(proposalHtml);
        Assert.Contains("Návrh úpravy záznamu", proposalText);
        Assert.Contains("Aktuální", proposalText);
        Assert.Contains("Navržené", proposalText);
        Assert.Contains("Změny metadat", proposalText);
        Assert.DoesNotContain(">Edit proposal for<", proposalText);
        Assert.Contains("data-testid=\"knowledge-proposal\"", proposalHtml);
        Assert.Contains("data-testid=\"knowledge-proposal-current\"", proposalHtml);
        Assert.Contains("data-testid=\"knowledge-proposal-proposed\"", proposalHtml);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private async Task<KnowledgeSeed> SeedAsync()
    {
        KnowledgeGraph graph;
        string projectName;
        await using (var db = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(db);
            projectName = await db.Projects
                .Where(row => row.Id == graph.ProjectId)
                .Select(row => row.Name)
                .SingleAsync();
        }

        var factory = Database.CreateFactory();
        var admin = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.Admin, "Knowledge Admin");
        var member = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.User, "Knowledge Member");
        var service = new KnowledgeCurationService(factory, TimeProvider.System);
        var adminActor = new KnowledgeActor(admin.DisplayName, admin.Id);

        var approved = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "Deploy gate must be green before merge",
            Body = """
                The deploy gate must be **green** before merge.

                <b>raw html</b>
                ![runbook](https://example.test/runbook)
                """,
            Tags = ["deploy", "release"],
            SourceKind = KnowledgeSourceKind.Task,
            SourceTaskId = graph.TaskId,
            ReviewAfter = DateTimeOffset.UtcNow.AddDays(60),
            Actor = Extractor
        });
        var approvedEntry = await service.ApproveAsync(graph.ProjectId, approved.Entry.Id, adminActor);
        approvedEntry = await service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = graph.ProjectId,
            EntryId = approvedEntry.Id,
            Title = "Deploy gate must be green before merge",
            Body = "The deploy gate must be **green** before merge.\n\n<b>raw html</b>\n![runbook](https://example.test/runbook)",
            Tags = ["deploy", "release"],
            ReviewAfter = DateTimeOffset.UtcNow.AddDays(60),
            Actor = adminActor
        });

        var roleEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Role,
            RoleId = graph.BuilderRoleId,
            Title = "Role guideline on release",
            Body = "Run the suite before requesting review.",
            Tags = ["deploy", "review", "build", "ops"],
            ReviewAfter = DateTimeOffset.UtcNow.AddDays(-1),
            Actor = Extractor
        });
        var approvedRoleEntry = await service.ApproveAsync(graph.ProjectId, roleEntry.Entry.Id, adminActor);

        var pending = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "Pending lesson that is not approved",
            Body = "This proposal waits for a human reviewer.",
            Tags = ["pending"],
            Actor = Extractor
        });

        var editProposal = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "Deploy gate must be green before merge",
            Body = "The deploy gate must be green before merge and the smoke suite must pass.",
            Tags = ["deploy", "release", "smoke"],
            RevisionOfEntryId = approvedEntry.Id,
            ReviewAfter = DateTimeOffset.UtcNow.AddDays(30),
            Actor = Extractor
        });

        var archived = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "Archived rollout note",
            Body = "This note is no longer injected.",
            Actor = Extractor
        });
        await service.ApproveAsync(graph.ProjectId, archived.Entry.Id, adminActor);
        await service.ArchiveAsync(graph.ProjectId, archived.Entry.Id, adminActor);

        var superseded = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "Old release process",
            Body = "The previous release process.",
            Actor = Extractor
        });
        await service.ApproveAsync(graph.ProjectId, superseded.Entry.Id, adminActor);
        var successor = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = graph.ProjectId,
            Scope = KnowledgeScope.Project,
            Title = "New release process",
            Body = "The new release process.",
            Actor = Extractor
        });
        await service.ApproveAsync(graph.ProjectId, successor.Entry.Id, adminActor);
        await service.SupersedeAsync(graph.ProjectId, superseded.Entry.Id, successor.Entry.Id, adminActor);

        return new KnowledgeSeed(
            graph,
            projectName,
            admin,
            member,
            approvedEntry.Id,
            archived.Entry.Id,
            superseded.Entry.Id,
            pending.Entry.Id,
            editProposal.Entry.Id,
            approvedRoleEntry.Id);
    }

    private sealed record KnowledgeSeed(
        KnowledgeGraph Graph,
        string ProjectName,
        Account Admin,
        Account Member,
        Guid ApprovedEntryId,
        Guid ArchivedEntryId,
        Guid SupersededEntryId,
        Guid PendingProposalId,
        Guid EditProposalId,
        Guid RoleEntryId);
}
