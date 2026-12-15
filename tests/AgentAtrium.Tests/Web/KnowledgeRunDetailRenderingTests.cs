using System.Net;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Knowledge;
using AgentAtrium.Web.Components.Knowledge;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the real run detail page and the citation section through <see cref="HtmlRenderer"/>.
/// The assertions target rendered text, classes and data-testids from docs/KNOWLEDGE_UI.md §13.3:
/// the section renders for every run, legacy document citations stay readable without a dead link,
/// curated entry citations link to the real entry page, and every state has its own marker.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeRunDetailRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string SectionClass =
        "mt-4 rounded-2xl border border-[#334155] bg-[#111827] p-5";

    private const string RowClass =
        "rounded-2xl border border-[#334155] bg-black/20 p-4";

    [Fact]
    public async Task RunDetail_RendersPersistedLegacyCitationsWithoutDeadEntryLinks()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var service = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        var roleDocumentId = await KnowledgeTestSupport.ProposeAndApproveAsync(
            service,
            graph.ProjectId,
            KnowledgeScope.Role,
            graph.BuilderRoleId,
            "Rendered role guideline",
            "The rendered role excerpt says run-the-suite.");
        var projectDocumentId = await KnowledgeTestSupport.ProposeAndApproveAsync(
            service,
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Rendered project knowledge",
            "The rendered project excerpt says deploy-through-the-gate.");

        var context = await service.BuildPromptContextAsync(graph.ProjectId, graph.BuilderRoleId);
        await service.RecordCitationsAsync(graph.RunId, graph.ProjectId, context);

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge\"", html);
        Assert.Contains($"data-run-id=\"{graph.RunId}\"", html);
        Assert.True(CountOccurrences(html, $"class=\"{SectionClass}\"") >= 1);
        Assert.Contains("Knowledge used in this run", rendered);
        Assert.Contains("Citations are snapshots. A later edit or archive does not rewrite this run.", rendered);
        Assert.Contains("Citations: 2", rendered);
        Assert.Contains("Rendered role guideline", rendered);
        Assert.Contains("Rendered project knowledge", rendered);
        Assert.Contains("run-the-suite", rendered);
        Assert.Contains("deploy-through-the-gate", rendered);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"run-knowledge-citation\""));
        Assert.Contains($"class=\"{RowClass}\"", html);

        // Marker order and the restored snapshot attributes are part of the persisted evidence.
        Assert.Contains("data-marker=\"K1\"", html);
        Assert.Contains("data-marker=\"K2\"", html);
        Assert.Contains("data-version=\"1\"", html);
        Assert.Contains("data-scope=\"role\"", html);
        Assert.Contains("data-scope=\"project\"", html);
        Assert.Contains($"data-entry-id=\"{roleDocumentId}\"", html);
        Assert.Contains($"data-entry-id=\"{projectDocumentId}\"", html);
        Assert.Contains("[K1]", rendered);
        Assert.Contains("[K2]", rendered);
        Assert.Contains("aria-label=\"Citation K1\"", rendered);
        Assert.Contains("aria-label=\"Citation K2\"", rendered);
        Assert.Contains("v1", rendered);
        Assert.Contains("Role", rendered);
        Assert.Contains("Project", rendered);
        Assert.Contains(
            "rounded-full border border-[#38bdf8]/30 bg-[#38bdf8]/10 px-2 py-0.5 font-mono text-[10px] font-semibold uppercase tracking-[0.12em] text-[#7dd3fc]",
            html);

        // Legacy document citations resolve no curated KnowledgeEntry, so the title is a
        // non-interactive snapshot and the row never points at /entries/{documentId}.
        Assert.Contains("data-testid=\"run-knowledge-citation-open\"", html);
        Assert.DoesNotContain("<a data-testid=\"run-knowledge-citation-open\"", html);
        Assert.DoesNotContain($"/knowledge/{graph.ProjectId}/entries/{roleDocumentId}", html);
        Assert.DoesNotContain($"/knowledge/{graph.ProjectId}/entries/{projectDocumentId}", html);
        Assert.Contains("No source recorded.", rendered);
        Assert.DoesNotContain("data-testid=\"run-knowledge-citation-source\"", html);
    }

    [Fact]
    public async Task RunDetail_ResolvedEntryCitationLinksToEntryAndFollowingHrefRendersThatEntry()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        Guid entryId;
        Guid documentId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            var entry = new KnowledgeEntry
            {
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Curated deploy rule",
                NormalizedTitle = "curated deploy rule",
                Body = "The curated body says deploy-through-the-curated-gate.",
                Tags = ["deploy"],
                Status = KnowledgeStatus.Active,
                SourceKind = KnowledgeSourceKind.Task,
                SourceTaskId = graph.TaskId,
                Author = "Curator",
                ApprovedBy = "Curator",
                ApprovedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ContentHash = "curated-hash",
                Version = 3
            };
            db.KnowledgeEntries.Add(entry);
            for (var entryVersion = 1; entryVersion <= 3; entryVersion++)
            {
                db.KnowledgeEntryVersions.Add(new KnowledgeEntryVersion
                {
                    KnowledgeEntryId = entry.Id,
                    Version = entryVersion,
                    Kind = entryVersion == 3 ? KnowledgeVersionKind.Approved : KnowledgeVersionKind.Edited,
                    Title = entry.Title,
                    NormalizedTitle = entry.NormalizedTitle,
                    Body = entry.Body,
                    Tags = entry.Tags,
                    ContentHash = entry.ContentHash,
                    Author = "Curator",
                    CreatedAt = now
                });
            }
            entryId = entry.Id;

            // The citation table keeps its legacy document FK; an entry-resolved citation also
            // names the curated entry so the run detail can follow the real entry page.
            var document = new KnowledgeDocument
            {
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Key = "legacy-doc-" + Guid.NewGuid().ToString("N"),
                Title = "Legacy carrier document",
                Body = "Legacy carrier body.",
                Status = KnowledgeStatus.Active,
                CreatedBy = KnowledgeActors.Human,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.KnowledgeDocuments.Add(document);
            documentId = document.Id;

            db.KnowledgeCitations.Add(new KnowledgeCitation
            {
                RunId = graph.RunId,
                DocumentId = documentId,
                EntryId = entryId,
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Deploy gate must be green before merge",
                Excerpt = "The cited excerpt snapshot.",
                Marker = "K1",
                EntryVersion = 2,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge-citation\"", html);
        Assert.Contains($"data-entry-id=\"{entryId}\"", html);
        Assert.Contains("data-version=\"2\"", html);
        Assert.Contains("data-marker=\"K1\"", html);
        Assert.Contains("data-testid=\"run-knowledge-citation-changed\"", html);
        Assert.Contains("Entry changed since this run", rendered);
        Assert.Contains("data-testid=\"run-knowledge-citation-open\"", html);

        var openMatch = Regex.Match(
            rendered,
            "<a[^>]*data-testid=\"run-knowledge-citation-open\"[^>]*href=\"(?<href>[^\"]+)\"");
        Assert.True(openMatch.Success, "The resolved citation title must be a link.");
        var href = openMatch.Groups["href"].Value;
        Assert.Equal($"/knowledge/{graph.ProjectId}/entries/{entryId}?version=2", href);

        // The source link is derived from the resolved curated entry.
        var sourceMatch = Regex.Match(
            rendered,
            "<a[^>]*data-testid=\"run-knowledge-citation-source\"[^>]*href=\"(?<href>[^\"]+)\"");
        Assert.True(sourceMatch.Success, "The resolved citation must render a source link.");
        Assert.Equal($"/?project={graph.ProjectId}&task={graph.TaskId}", sourceMatch.Groups["href"].Value);
        Assert.Contains($"Task: {graph.TaskId.ToString("N")[..8]}", rendered);

        // Follow the rendered href to the real entry detail page.
        var uri = new Uri("http://localhost" + href);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("knowledge", segments[0]);
        Assert.Equal(graph.ProjectId.ToString(), segments[1]);
        Assert.Equal("entries", segments[2]);
        Assert.Equal(entryId.ToString(), segments[3]);
        var version = int.Parse(uri.Query.Split("version=")[1], System.Globalization.CultureInfo.InvariantCulture);

        var entryHtml = await RenderEntryAsync(graph.ProjectId, entryId, version);
        var entryRendered = WebUtility.HtmlDecode(entryHtml);
        Assert.Contains("data-testid=\"knowledge-entry\"", entryHtml);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-not-found\"", entryHtml);
        Assert.Contains("Curated deploy rule", entryRendered);
        Assert.Contains("deploy-through-the-curated-gate", entryRendered);
        Assert.Contains("data-testid=\"knowledge-entry-historical-banner\"", entryHtml);
    }

    [Fact]
    public async Task RunDetail_SupersededResolvedCitationNamesSuccessorAndLinksToReadableEntry()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        Guid retiredId;
        Guid successorId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            var successor = new KnowledgeEntry
            {
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Replacement deploy rule",
                NormalizedTitle = "replacement deploy rule",
                Body = "The replacement body.",
                Status = KnowledgeStatus.Active,
                SourceKind = KnowledgeSourceKind.Run,
                SourceRunId = graph.RunId,
                Author = "Curator",
                CreatedAt = now,
                UpdatedAt = now,
                ContentHash = "successor-hash"
            };
            db.KnowledgeEntries.Add(successor);
            db.KnowledgeEntryVersions.Add(new KnowledgeEntryVersion
            {
                KnowledgeEntryId = successor.Id,
                Version = 1,
                Kind = KnowledgeVersionKind.Approved,
                Title = successor.Title,
                NormalizedTitle = successor.NormalizedTitle,
                Body = successor.Body,
                Tags = successor.Tags,
                ContentHash = successor.ContentHash,
                Author = "Curator",
                CreatedAt = now
            });
            successorId = successor.Id;

            var retired = new KnowledgeEntry
            {
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Retired deploy rule",
                NormalizedTitle = "retired deploy rule",
                Body = "The retired body.",
                Status = KnowledgeStatus.Superseded,
                SupersededById = successor.Id,
                Author = "Curator",
                CreatedAt = now,
                UpdatedAt = now,
                ContentHash = "retired-hash"
            };
            db.KnowledgeEntries.Add(retired);
            retiredId = retired.Id;

            var document = new KnowledgeDocument
            {
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Key = "legacy-doc-" + Guid.NewGuid().ToString("N"),
                Title = "Legacy carrier document",
                Body = "Legacy carrier body.",
                Status = KnowledgeStatus.Active,
                CreatedBy = KnowledgeActors.Human,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.KnowledgeDocuments.Add(document);

            db.KnowledgeCitations.Add(new KnowledgeCitation
            {
                RunId = graph.RunId,
                DocumentId = document.Id,
                EntryId = retiredId,
                ProjectId = graph.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Retired deploy rule",
                Excerpt = "The retired excerpt.",
                Marker = "K1",
                EntryVersion = 2,
                SourceRunId = graph.RunId,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge-citation-superseded\"", html);
        Assert.Contains("Superseded since this run by Replacement deploy rule", rendered);
        Assert.DoesNotContain("{0}", rendered);
        Assert.Contains($"href=\"/knowledge/{graph.ProjectId}/entries/{successorId}\"", rendered);
        Assert.Contains(">Open entry</a>", rendered);

        // The persisted source run snapshot is rendered as a run link.
        var sourceMatch = Regex.Match(
            rendered,
            "<a[^>]*data-testid=\"run-knowledge-citation-source\"[^>]*href=\"(?<href>[^\"]+)\"");
        Assert.True(sourceMatch.Success, "The citation source run snapshot must render a link.");
        Assert.Equal($"/runs/{graph.RunId}?project={graph.ProjectId}", sourceMatch.Groups["href"].Value);
        Assert.Contains($"Run: {graph.RunId.ToString("N")[..8]}", rendered);

        var successorHtml = await RenderEntryAsync(graph.ProjectId, successorId, version: null);
        Assert.Contains("data-testid=\"knowledge-entry\"", successorHtml);
        Assert.DoesNotContain("data-testid=\"knowledge-entry-not-found\"", successorHtml);
        Assert.Contains("Replacement deploy rule", WebUtility.HtmlDecode(successorHtml));
    }

    [Fact]
    public async Task RunDetail_SupersededLegacyCitationNamesTheSuccessorWithoutDeadEntryLink()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var service = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            service,
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Retired deploy rule",
            "The retired deploy excerpt.");
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            service,
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Replacement deploy rule",
            "The replacement deploy excerpt.");

        var context = await service.BuildPromptContextAsync(graph.ProjectId, null);
        await service.RecordCitationsAsync(graph.RunId, graph.ProjectId, context);

        await using (var db = Database.CreateDbContext())
        {
            var docs = await db.KnowledgeDocuments
                .Where(doc => doc.ProjectId == graph.ProjectId)
                .OrderBy(doc => doc.Title)
                .ToListAsync();
            var retired = docs.Single(doc => doc.Title == "Retired deploy rule");
            var replacement = docs.Single(doc => doc.Title == "Replacement deploy rule");
            retired.Status = KnowledgeStatus.Superseded;
            retired.SupersededByDocumentId = replacement.Id;
            await db.SaveChangesAsync();
        }

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge-citation-superseded\"", html);
        Assert.Contains("Superseded since this run by Replacement deploy rule", rendered);
        Assert.DoesNotContain("{0}", rendered);
        Assert.DoesNotContain(">Open entry</a>", rendered);
        Assert.DoesNotContain("<a data-testid=\"run-knowledge-citation-open\"", html);
        Assert.Contains("data-marker=\"K1\"", html);
        Assert.Contains("data-version=\"1\"", html);
    }

    [Fact]
    public async Task RunDetail_WithoutCitations_RendersTheRecordedNoneState()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        // The block renders for every run; a run that recorded citations and injected none says so.
        Assert.Contains("data-testid=\"run-knowledge\"", html);
        Assert.Contains($"class=\"{SectionClass}\"", html);
        Assert.Contains("Knowledge used in this run", rendered);
        Assert.Contains("data-testid=\"run-knowledge-empty\"", html);
        Assert.Contains("No persisted knowledge was injected into this run.", rendered);
        Assert.DoesNotContain("data-testid=\"run-knowledge-citation\"", html);
    }

    [Fact]
    public async Task RunDetail_LegacyRunWithoutCitationRecording_RendersTheNotRecordedState()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
            var run = await seed.Runs.SingleAsync(row => row.Id == graph.RunId);
            run.KnowledgeCitationsRecorded = false;
            await seed.SaveChangesAsync();
        }

        var html = await RenderRunDetailAsync(graph.RunId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge\"", html);
        Assert.Contains("data-testid=\"run-knowledge-empty\"", html);
        Assert.Contains("Citations were not recorded for this run.", rendered);
        Assert.DoesNotContain("No persisted knowledge was injected into this run.", rendered);
    }

    [Fact]
    public async Task CitationsSection_RendersLoadingAndErrorStatesWithClasses()
    {
        await using var provider = CreateProvider();
        var loading = await RenderComponentAsync<KnowledgeCitations>(
            provider,
            new Dictionary<string, object?>
            {
                ["RunId"] = Guid.NewGuid(),
                ["ProjectId"] = Guid.NewGuid(),
                ["Loading"] = true
            });
        var loadingText = WebUtility.HtmlDecode(loading);
        Assert.Contains("data-testid=\"run-knowledge-loading\"", loading);
        Assert.Contains("aria-busy=\"true\"", loading);
        Assert.Contains("Loading injected knowledge…", loadingText);
        Assert.Contains("h-14 animate-pulse rounded-2xl bg-[#1e293b]", loading);
        Assert.Equal(2, CountOccurrences(loading, "animate-pulse"));
        Assert.Contains($"class=\"{SectionClass}\"", loading);

        var failed = await RenderComponentAsync<KnowledgeCitations>(
            provider,
            new Dictionary<string, object?>
            {
                ["RunId"] = Guid.NewGuid(),
                ["ProjectId"] = Guid.NewGuid(),
                ["Failed"] = true
            });
        var failedText = WebUtility.HtmlDecode(failed);
        Assert.Contains("data-testid=\"run-knowledge-error\"", failed);
        Assert.Contains("role=\"alert\"", failed);
        Assert.Contains(
            "rounded-xl border border-[#f87171]/30 bg-[#f87171]/[0.08] px-3 py-2 text-[12px] text-[#fecaca]",
            failed);
        Assert.Contains("Injected knowledge could not be read.", failedText);
        Assert.Contains("Reload this run to retry.", failedText);
        Assert.DoesNotContain("data-testid=\"run-knowledge-citation\"", failed);
    }

    [Fact]
    public async Task CitationsSection_RendersEmptyAndNotRecordedStatesWithClasses()
    {
        await using var provider = CreateProvider();
        var empty = await RenderComponentAsync<KnowledgeCitations>(
            provider,
            new Dictionary<string, object?>
            {
                ["RunId"] = Guid.NewGuid(),
                ["ProjectId"] = Guid.NewGuid(),
                ["Recorded"] = true,
                ["Citations"] = Array.Empty<KnowledgeCitationView>()
            });
        Assert.Contains("data-testid=\"run-knowledge-empty\"", empty);
        Assert.Contains(
            "rounded-xl border border-[#334155] bg-black/20 px-3 py-2 text-[12px] text-[#94a3b8]",
            empty);
        Assert.Contains("No persisted knowledge was injected into this run.", WebUtility.HtmlDecode(empty));

        var notRecorded = await RenderComponentAsync<KnowledgeCitations>(
            provider,
            new Dictionary<string, object?>
            {
                ["RunId"] = Guid.NewGuid(),
                ["ProjectId"] = Guid.NewGuid(),
                ["Recorded"] = false,
                ["Citations"] = Array.Empty<KnowledgeCitationView>()
            });
        Assert.Contains("data-testid=\"run-knowledge-empty\"", notRecorded);
        Assert.Contains("Citations were not recorded for this run.", WebUtility.HtmlDecode(notRecorded));
    }

    [Fact]
    public async Task CitationsSection_RendersEveryStateMarkerAndSourceLinkWithClasses()
    {
        var projectId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sourceRunId = Guid.NewGuid();
        var successorId = Guid.NewGuid();
        var citations = new[]
        {
            new KnowledgeCitationView(
                Guid.NewGuid(),
                KnowledgeScope.Project,
                "Stale cited rule",
                "Stale excerpt.",
                DateTimeOffset.UtcNow.AddHours(-1),
                KnowledgeStatus.Active,
                DateTimeOffset.UtcNow.AddDays(-1),
                SourceTaskId: taskId,
                Changed: true,
                Marker: "K1",
                EntryVersion: 2,
                EntryAvailable: true),
            new KnowledgeCitationView(
                Guid.NewGuid(),
                KnowledgeScope.Role,
                "Archived cited rule",
                "Archived excerpt.",
                DateTimeOffset.UtcNow.AddHours(-1),
                KnowledgeStatus.Archived,
                SourceRunId: sourceRunId,
                Marker: "K2",
                EntryVersion: 1,
                EntryAvailable: true),
            new KnowledgeCitationView(
                Guid.NewGuid(),
                KnowledgeScope.Project,
                "Superseded cited rule",
                "Superseded excerpt.",
                DateTimeOffset.UtcNow.AddHours(-1),
                KnowledgeStatus.Superseded,
                SupersededByDocumentId: successorId,
                Marker: "K3",
                EntryVersion: 1,
                EntryAvailable: true,
                SupersededByTitle: "Current replacement",
                SupersededByEntryId: successorId)
        };

        await using var provider = CreateProvider();
        var html = await RenderComponentAsync<KnowledgeCitations>(
            provider,
            new Dictionary<string, object?>
            {
                ["RunId"] = runId,
                ["ProjectId"] = projectId,
                ["Recorded"] = true,
                ["Citations"] = citations
            });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge-citation-stale\"", html);
        Assert.Contains("data-testid=\"run-knowledge-citation-archived\"", html);
        Assert.Contains("data-testid=\"run-knowledge-citation-changed\"", html);
        Assert.Contains("data-testid=\"run-knowledge-citation-superseded\"", html);
        Assert.Contains("Review was due", rendered);
        Assert.Contains("Archived since this run", rendered);
        Assert.Contains("Entry changed since this run", rendered);
        Assert.Contains("Superseded since this run by Current replacement", rendered);
        Assert.Contains("data-testid=\"run-knowledge-citation-stale\"", html);
        Assert.Contains("rounded-full border border-[#fbbf24]/30 bg-[#fbbf24]/10", html);
        Assert.Contains("rounded-full border border-[#64748b]/40 bg-[#1e293b]", html);
        Assert.Contains("rounded-full border border-[#334155] bg-[#0f172a]", html);
        Assert.Contains("rounded-full border border-[#f472b6]/30 bg-[#f472b6]/10", html);

        Assert.Contains($"href=\"/?project={projectId}&task={taskId}\"", rendered);
        Assert.Contains($"Task: {taskId.ToString("N")[..8]}", rendered);
        Assert.Contains($"href=\"/runs/{sourceRunId}?project={projectId}\"", rendered);
        Assert.Contains($"Run: {sourceRunId.ToString("N")[..8]}", rendered);
        Assert.Contains($"href=\"/knowledge/{projectId}/entries/{successorId}\"", rendered);
        Assert.Contains(">Open entry</a>", rendered);
        Assert.Contains("data-version=\"2\"", html);
        Assert.Contains("data-marker=\"K1\"", html);
        Assert.Contains("data-marker=\"K2\"", html);
        Assert.Contains("data-marker=\"K3\"", html);
        Assert.Contains("data-scope=\"role\"", html);
        Assert.Contains("data-scope=\"project\"", html);
        Assert.Contains("[K1]", rendered);
        Assert.Contains("[K2]", rendered);
        Assert.Contains("[K3]", rendered);
        Assert.Contains("v2", rendered);
        Assert.Contains($"class=\"{RowClass}\"", html);
    }

    private async Task<string> RenderRunDetailAsync(Guid runId)
    {
        await using var provider = CreateProvider();
        return await RenderComponentAsync<RunDetailPage>(
            provider,
            new Dictionary<string, object?> { ["Id"] = runId });
    }

    private async Task<string> RenderEntryAsync(Guid projectId, Guid entryId, int? version)
    {
        await using var provider = CreateProvider();
        var parameters = new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId,
            ["EntryId"] = entryId
        };
        if (version is not null)
        {
            parameters["Version"] = version;
        }

        return await RenderComponentAsync<KnowledgeEntryPage>(provider, parameters);
    }

    private static async Task<string> RenderComponentAsync<TComponent>(
        IServiceProvider provider,
        Dictionary<string, object?> parameters)
        where TComponent : IComponent
    {
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var view = ParameterView.FromDictionary(parameters);
            var output = await renderer.RenderComponentAsync<TComponent>(view);
            return output.ToHtmlString();
        });
    }

    private ServiceProvider CreateProvider()
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(sp => sp.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(factory, TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<IReviewService, StubReviewService>();
        services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<ITaskService>(new StubTaskService());
        services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(sp => sp.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
        services.AddSingleton<IKnowledgeCurationService>(
            new KnowledgeCurationService(factory, TimeProvider.System));
        services.AddSingleton<IProjectAccess>(
            new StubKnowledgeAccess { IsAdmin = true, CanReview = true });
        services.AddSingleton<ICurrentAccount>(new StubCurrentAccount(null));
        services.AddSingleton<KnowledgeAccessService>();
        services.AddSingleton<KnowledgeQueryService>();
        services.AddSingleton<KnowledgeCurationUiService>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<IMetricsService>(sp => new MetricsService(
            factory,
            sp.GetRequiredService<MetricsSettingsStore>(),
            TimeProvider.System));
        services.AddSingleton<IProjectLifecycleService>(new UnavailableLifecycleService());
        return services.BuildServiceProvider();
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

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager(string uri = "http://localhost/") => Initialize(uri, uri);

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentAtrium.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(
                new OpenCodeSessionNotFoundException(sessionId));
    }
}
