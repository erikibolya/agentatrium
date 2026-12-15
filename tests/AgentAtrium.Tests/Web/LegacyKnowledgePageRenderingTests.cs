using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Knowledge;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the human knowledge page against PostgreSQL and exercises the real read model and
/// write methods. The assertions target rendered text/state plus persisted rows, not component
/// internals: tabs filter roles, the citation count comes from the run evidence, and an edit or
/// disable changes both the database and the rendered page.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class LegacyKnowledgePageRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Page_RendersProjectAndRoleGuidelines_WithRoleFilteringAndCitations()
    {
        var graph = await SeedCanonicalGraphAsync("Knowledge page project");
        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        var curator = CreateCurator();

        await curator.CurateAsync(new KnowledgeAutoCurationRequest
        {
            ProjectId = graph.ProjectId,
            TaskId = graph.TaskId,
            RunId = graph.RunId,
            RoleId = graph.BuilderRoleId,
            TaskTitle = "Render the knowledge page",
            AcceptanceCriteria = "Every tab renders its own scope.",
            RunSummary = "The page read model was rendered from persisted guidelines.",
            Trigger = KnowledgeAutoCurationTrigger.TaskCompleted
        });

        var prompt = await knowledge.BuildPromptContextAsync(graph.ProjectId, graph.BuilderRoleId);
        await knowledge.RecordCitationsAsync(graph.RunId, graph.ProjectId, prompt);

        await using var provider = CreateProvider(knowledge);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<KnowledgePage>(Parameters(graph.ProjectId));
        var html = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));

        Assert.Contains("data-testid=\"knowledge-page\"", html);
        Assert.Contains("data-testid=\"app-header\"", html);
        Assert.Contains("data-testid=\"nav-audits\"", html);
        Assert.DoesNotContain("data-testid=\"nav-knowledge\"", html);
        Assert.Contains("Knowledge guidelines", html);
        Assert.Contains("Knowledge page project", html);
        Assert.Contains("data-testid=\"knowledge-tab-project\"", html);
        Assert.Contains("data-testid=\"knowledge-tab-programmer\"", html);
        Assert.Contains("data-testid=\"knowledge-tab-reviewer\"", html);
        Assert.Contains("data-testid=\"knowledge-tab-orchestrator\"", html);
        Assert.Contains("Project guidelines", html);
        Assert.Contains("A reviewed task completed", html);
        Assert.Contains(KnowledgeActors.Orchestrator, html);
        Assert.Contains("Used in 1 run(s)", html);
        Assert.Contains("data-testid=\"knowledge-revisions\"", html);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(page.ComponentId, "knowledge-tab-programmer"));
        var programmerHtml = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));
        Assert.Contains("Programmer guidelines", programmerHtml);
        Assert.Contains("Meet the acceptance criteria", programmerHtml);
        Assert.DoesNotContain("Reviewer guidelines", programmerHtml);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(page.ComponentId, "knowledge-tab-reviewer"));
        var reviewerHtml = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));
        Assert.Contains("Reviewer guidelines", reviewerHtml);
        Assert.DoesNotContain("Programmer guidelines", reviewerHtml);
    }

    [Fact]
    public async Task Page_HumanEditAndDisable_PersistAndChangeTheNextPrompt()
    {
        var graph = await SeedCanonicalGraphAsync("Knowledge edit project");
        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        var curator = CreateCurator();
        await curator.CurateAsync(new KnowledgeAutoCurationRequest
        {
            ProjectId = graph.ProjectId,
            TaskId = graph.TaskId,
            RunId = graph.RunId,
            RoleId = graph.BuilderRoleId,
            TaskTitle = "Edit this guideline",
            AcceptanceCriteria = "A human can edit and disable it.",
            RunSummary = "The guideline exists for the edit test.",
            Trigger = KnowledgeAutoCurationTrigger.TaskCompleted
        });

        await using var provider = CreateProvider(knowledge);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<KnowledgePage>(Parameters(graph.ProjectId));

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(page.ComponentId, "knowledge-tab-programmer"));
        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(page.ComponentId, "knowledge-edit"));

        var editingHtml = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"knowledge-edit-body\"", editingHtml);
        Assert.Contains("data-testid=\"knowledge-save\"", editingHtml);

        var programmerDocumentId = await ActiveDocumentIdAsync(
            graph.ProjectId,
            KnowledgeAutoCuratorKeys.ProgrammerGuidelines);

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            page.Component.EditTitleDraft = "Human-edited programmer guideline";
            page.Component.EditBodyDraft = "- Keep the human edit and rerun the focused tests.";
            await page.Component.SaveEditAsync();
        });

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.KnowledgeDocuments.SingleAsync(document =>
                document.Id == programmerDocumentId);
            Assert.Equal("Human-edited programmer guideline", persisted.Title);
            Assert.Equal("- Keep the human edit and rerun the focused tests.", persisted.Body);
            Assert.Equal(KnowledgeStatus.Active, persisted.Status);
        }

        var editedPrompt = await knowledge.BuildPromptContextAsync(graph.ProjectId, graph.BuilderRoleId);
        Assert.Contains("Keep the human edit and rerun the focused tests.", editedPrompt.Text, StringComparison.Ordinal);

        var editedHtml = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));
        Assert.Contains("Human-edited programmer guideline", editedHtml);
        Assert.Contains("Keep the human edit and rerun the focused tests.", editedHtml);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(page.ComponentId, "knowledge-disable"));

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.KnowledgeDocuments.SingleAsync(document =>
                document.Id == programmerDocumentId);
            Assert.Equal(KnowledgeStatus.Archived, persisted.Status);
        }

        var disabledPrompt = await knowledge.BuildPromptContextAsync(graph.ProjectId, graph.BuilderRoleId);
        Assert.DoesNotContain("Human-edited programmer guideline", disabledPrompt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep the human edit and rerun the focused tests.", disabledPrompt.Text, StringComparison.Ordinal);

        var disabledHtml = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));
        Assert.Contains("data-testid=\"knowledge-empty\"", disabledHtml);
        Assert.Contains("Guideline disabled", disabledHtml);
    }

    [Fact]
    public async Task Page_IsProjectIsolated_AndDoesNotRenderTheForeignGuideline()
    {
        var first = await SeedCanonicalGraphAsync("Knowledge first project");
        var second = await SeedCanonicalGraphAsync("Knowledge second project", canonicalizeRoles: false);

        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.KnowledgeDocuments.Add(new KnowledgeDocument
            {
                ProjectId = second.ProjectId,
                Scope = KnowledgeScope.Project,
                Key = "project-guidelines",
                Title = "Foreign project guideline",
                Body = "- Never leak this foreign body.",
                Status = KnowledgeStatus.Active,
                CreatedBy = KnowledgeActors.Orchestrator,
                ApprovedBy = KnowledgeActors.Orchestrator,
                CreatedAt = now,
                UpdatedAt = now,
                ActivatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        var curator = CreateCurator();
        await curator.CurateAsync(new KnowledgeAutoCurationRequest
        {
            ProjectId = first.ProjectId,
            TaskId = first.TaskId,
            RunId = first.RunId,
            RoleId = first.BuilderRoleId,
            TaskTitle = "First project task",
            AcceptanceCriteria = "The first project stays isolated.",
            RunSummary = "The first project published its own guideline.",
            Trigger = KnowledgeAutoCurationTrigger.TaskCompleted
        });

        await using var provider = CreateProvider(knowledge);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<KnowledgePage>(Parameters(first.ProjectId));
        var html = WebUtility.HtmlDecode(renderer.GetHtml(page.ComponentId));

        Assert.Contains("A reviewed task completed", html);
        Assert.DoesNotContain("Foreign project guideline", html);
        Assert.DoesNotContain("Never leak this foreign body.", html);
    }

    private ServiceProvider CreateProvider(KnowledgeService knowledge)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(knowledge);
        services.AddSingleton<IKnowledgeService>(knowledge);
        services.AddSingleton<IProjectDirectory>(new ProjectDirectory(Database.CreateFactory()));
        services.AddSingleton<KnowledgePageService>();
        services.AddSingleton<IKnowledgePageService>(provider =>
            provider.GetRequiredService<KnowledgePageService>());
        services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
        return services.BuildServiceProvider();
    }

    private KnowledgeAutoCurator CreateCurator() =>
        new(
            Database.CreateFactory(),
            TimeProvider.System,
            Options.Create(new KnowledgeAutoCurationOptions
            {
                Enabled = true,
                MaxBodyBytes = 4 * 1024,
                MaxBullets = 12,
                MaxBulletLength = 320,
                MaxFindings = 6,
                MaxDocumentsPerPass = 4
            }),
            Options.Create(new KnowledgeOptions
            {
                ReviewIntervalDays = 30,
                MaxBodyBytes = 64 * 1024,
                CitationExcerptChars = 280
            }),
            NullLogger<KnowledgeAutoCurator>.Instance);

    private static ParameterView Parameters(Guid projectId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId
        });

    private async Task<Guid> ActiveDocumentIdAsync(Guid projectId, string key)
    {
        await using var db = Database.CreateDbContext();
        return await db.KnowledgeDocuments
            .Where(document => document.ProjectId == projectId &&
                               document.Key == key &&
                               document.Status == KnowledgeStatus.Active)
            .Select(document => document.Id)
            .SingleAsync();
    }

    private async Task<KnowledgeGraph> SeedCanonicalGraphAsync(
        string projectName,
        bool canonicalizeRoles = true)
    {
        KnowledgeGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(db);
        }

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.ProjectId);
            project.Name = projectName;

            if (canonicalizeRoles)
            {
                var programmer = await db.Roles.SingleAsync(row => row.Id == graph.BuilderRoleId);
                programmer.Name = "Programmer";
                var reviewer = await db.Roles.SingleAsync(row => row.Id == graph.ReviewerRoleId);
                reviewer.Name = "Reviewer";
                var orchestrator = await db.Roles.SingleAsync(row => row.Id == graph.OrchestratorRoleId);
                orchestrator.Name = "Orchestrator";
            }

            await db.SaveChangesAsync();
        }

        return graph;
    }

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager() => Initialize("http://localhost/knowledge", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }
}
