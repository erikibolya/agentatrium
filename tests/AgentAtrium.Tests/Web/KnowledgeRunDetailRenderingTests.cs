using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Knowledge;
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

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the real run detail page through <see cref="HtmlRenderer"/> after the knowledge service
/// persisted citations for the run. The assertions target the rendered markup, not the service
/// result: the citation section, scope labels, titles and excerpts are visible evidence.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeRunDetailRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task RunDetail_RendersPersistedKnowledgeCitations()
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

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = graph.RunId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge\"", html);
        Assert.Contains("Knowledge used in this run", rendered);
        Assert.Contains("Citations: 2", rendered);
        Assert.Contains("Rendered role guideline", rendered);
        Assert.Contains("Rendered project knowledge", rendered);
        Assert.Contains("Role", rendered);
        Assert.Contains("Project", rendered);
        Assert.Contains("run-the-suite", rendered);
        Assert.Contains("deploy-through-the-gate", rendered);
        Assert.Contains("data-testid=\"run-knowledge-citation\"", html);
        Assert.DoesNotContain("data-version=", html);
        Assert.DoesNotContain("data-marker=", html);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"run-knowledge-citation\""));

        // The persisted document id is part of the visible evidence, not just the read model.
        Assert.Contains($"data-document-id=\"{roleDocumentId}\"", html);
        Assert.Contains($"data-document-id=\"{projectDocumentId}\"", html);
        Assert.Contains(roleDocumentId.ToString("N")[..8], rendered);
        Assert.Contains(projectDocumentId.ToString("N")[..8], rendered);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"run-knowledge-citation-id\""));
    }

    [Fact]
    public async Task RunDetail_SupersededCitationNamesTheSuccessorAndRendersNoLiteralFormatPlaceholder()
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

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = graph.RunId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge-citation-superseded\"", html);
        Assert.Contains("Superseded since this run by Replacement deploy rule", rendered);
        Assert.DoesNotContain("{0}", rendered);
        Assert.DoesNotContain("data-version=", html);
        Assert.DoesNotContain("data-marker=", html);
    }

    [Fact]
    public async Task RunDetail_WithoutCitations_RendersTheRecordedNoneState()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = graph.RunId });
        var rendered = WebUtility.HtmlDecode(html);

        // The block renders for every run; a run that recorded citations and injected none says so.
        Assert.Contains("data-testid=\"run-knowledge\"", html);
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

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = graph.RunId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"run-knowledge\"", html);
        Assert.Contains("data-testid=\"run-knowledge-empty\"", html);
        Assert.Contains("Citations were not recorded for this run.", rendered);
        Assert.DoesNotContain("No persisted knowledge was injected into this run.", rendered);
    }

    private async Task<string> RenderAsync<TComponent>(
        RecordingNavigationManager navigation,
        Dictionary<string, object?> parameters)
        where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<IReviewService, StubReviewService>();
        services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<ITaskService>(new StubTaskService());
        services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(services => services.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(navigation);

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var view = ParameterView.FromDictionary(parameters);
            var output = await renderer.RenderComponentAsync<TComponent>(view);
            return output.ToHtmlString();
        });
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
