using System.Reflection;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The temporary preview page is rendered from a real persisted graph through
/// <see cref="HtmlRenderer"/>. This is the page-level contract: the route, the snapshot path and
/// the honest demo fallback. The JS lifecycle is covered separately by
/// <see cref="PixelOfficeViewRenderingTests"/>.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class OfficePreviewPageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public void Page_DeclaresThePreviewRoute()
    {
        var route = typeof(OfficePreview).GetCustomAttributes<RouteAttribute>().Single();
        Assert.Equal("/office-preview", route.Template);
    }

    [Fact]
    public async Task Page_RendersThePixelOfficeWithThePersistedSnapshot()
    {
        var graph = await SeedProjectAsync();

        var html = await RenderPageAsync();
        var rendered = System.Net.WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"pixel-office\"", html);
        Assert.Contains("data-testid=\"pixel-office-canvas\"", html);
        Assert.Contains("Pixel office · preview", html);
        Assert.Contains("data-office-action=\"back-to-board\"", html);
        Assert.Contains("data-office-action=\"runs\"", html);
        Assert.Contains("data-office-action=\"fit\"", html);
        Assert.Contains("data-testid=\"office-live\"", html);
        Assert.Contains("Back to board", rendered);

        // The sidebar is a child component of PixelOfficeView and is fully rendered here.
        Assert.Contains("AGENT ATRIUM", rendered);
        Assert.Contains("OPERATIONS FLOOR", rendered);
        Assert.Contains(graph.Project.Name, rendered);
        Assert.Contains("dev", rendered);
        Assert.Contains("/srv/dev/agentatrium", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("MI", rendered);
        Assert.Contains("Working", rendered);
        Assert.Contains("Draw the pixel office preview", rendered);
        Assert.Contains("2 active session(s)", rendered);
        Assert.Contains("OpenCode API reachable", rendered);
        Assert.Contains("data-testid=\"office-loop-panel\"", rendered);
        Assert.Contains("data-loop-action=\"start\"", html);

        Assert.DoesNotContain("Demo snapshot", rendered);
        Assert.DoesNotContain("Leaderboard", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chat", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Page_WithoutAPersistedProject_ShowsTheDemoBadgeHonestly()
    {
        var html = await RenderPageAsync();
        var rendered = System.Net.WebUtility.HtmlDecode(html);

        Assert.Contains("Demo snapshot", rendered);
        Assert.Contains("Demo project", rendered);
        Assert.Contains("data-testid=\"pixel-office-canvas\"", html);
    }

    private async Task<TaskGraph> SeedProjectAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var project = await db.Projects.SingleAsync(candidate => candidate.Id == graph.Project.Id);
        project.Name = "Atrium Pixel Project";
        project.RepoPath = "/srv/dev/agentatrium";
        project.DefaultBranch = "dev";

        var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
        agent.DisplayName = "Milo";
        agent.Initials = "MI";
        agent.Color = "#67e8f9";
        agent.State = AgentState.Working;
        agent.CurrentTask = "Draw the pixel office preview";
        agent.DeskIndex = 2;
        agent.StateChangedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        task.Title = "Draw the pixel office preview";
        task.Status = WorkItemStatus.Running;
        task.Priority = 1;
        task.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        db.TaskItems.Add(new TaskItem
        {
            ProjectId = project.Id,
            RoleId = graph.Role.Id,
            Title = "Review the floor plan",
            Description = "Review the office layout.",
            AcceptanceCriteria = "The floor is legible.",
            Status = WorkItemStatus.Done,
            Priority = 2,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-40),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        });

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<string> RenderPageAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<IOpenCodeClient>(new OnlineOpenCodeClient());
        var time = TimeProvider.System;
        var supervisor = new SupervisorState(time);
        supervisor.MarkAlive("worker-1");
        supervisor.Tick();
        supervisor.SetStatus("running");
        services.AddSingleton(time);
        services.AddSingleton(supervisor);
        services.AddSingleton(new SupervisorSignal(time));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), time));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<DashboardService>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new RecordingJSRuntime());
        services.AddSingleton<NavigationManager>(new TestNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<OfficePreview>(ParameterView.Empty);
            return output.ToHtmlString();
        });
    }

    private sealed class OnlineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>(
            [
                new("ses_one", "one", "/srv/dev/agentatrium", "running"),
                new("ses_two", "two", "/srv/dev/agentatrium", "running")
            ]);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");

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
}
