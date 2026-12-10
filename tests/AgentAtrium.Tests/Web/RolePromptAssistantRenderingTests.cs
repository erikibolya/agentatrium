using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The role-library draft dialog through the real settings component. The fake assistant returns a
/// draft; Apply only prefills the New role form and Create role is the single persisted write path.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RolePromptAssistantRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly RolePromptDraft Draft = new(
        "Release manager",
        "release-manager",
        "deepseek/deepseek-flash",
        "Own release readiness. Never merge without a verified build.",
        """{"edit":"deny","shell":"ask"}""");

    [Fact]
    public async Task Dialog_English_DraftsPrefillsEveryFieldAndPersistsNothingBeforeConfirm()
    {
        var graph = await SeedAsync();
        var assistant = new FakeRoleAssistantService();
        await using var provider = CreateProvider(assistant);
        await using var renderer = new ComponentTestRenderer(provider);
        var rendered = await renderer.RenderAsync<ProjectSettings>(Parameters(graph.Project.Id));
        var component = rendered.Component;

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-draft",
            "onclick",
            new MouseEventArgs());

        var idle = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("data-testid=\"role-ai-dialog\"", idle);
        Assert.Contains("data-testid=\"role-ai-brief\"", idle);
        Assert.Contains("data-testid=\"role-ai-context\"", idle);
        Assert.Contains("data-testid=\"role-ai-idle\"", idle);
        Assert.Contains("Draft with AI", idle);
        Assert.Contains("Project and team context", idle);
        Assert.Contains("Team: Role library", idle);
        Assert.Contains("Existing roles:", idle);
        Assert.Contains("Draft role", idle);

        const string brief = "A role that owns the release calendar.";
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-brief",
            "oninput",
            new ChangeEventArgs { Value = brief });

        var typed = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains($"{brief.Length} / 1000", typed);

        await renderer.Dispatcher.InvokeAsync(component.GenerateRoleAsync);
        await renderer.Dispatcher.InvokeAsync(component.RefreshUiAsync);

        var preview = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("data-testid=\"role-ai-preview\"", preview);
        Assert.Contains("data-testid=\"role-ai-display-name\"", preview);
        Assert.Contains("data-testid=\"role-ai-agent-name\"", preview);
        Assert.Contains("data-testid=\"role-ai-model\"", preview);
        Assert.Contains("data-testid=\"role-ai-prompt\"", preview);
        Assert.Contains("data-testid=\"role-ai-permissions\"", preview);
        Assert.Contains("value=\"Release manager\"", preview);
        Assert.Contains("value=\"release-manager\"", preview);
        Assert.Contains("value=\"deepseek/deepseek-flash\"", preview);
        Assert.Contains("Own release readiness.", preview);
        Assert.Equal(1, assistant.Calls);

        // The draft dialog itself has written no role row.
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(1, await db.Roles.CountAsync());
            Assert.False(await db.Roles.AnyAsync(role => role.Name == "Release manager"));
        }

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-apply",
            "onclick",
            new MouseEventArgs());

        Assert.Equal("Release manager", component.NewRoleDraft.Name);
        Assert.Equal("release-manager", component.NewRoleDraft.AgentName);
        Assert.Equal("deepseek/deepseek-flash", component.NewRoleDraft.Model);
        Assert.Equal(Draft.SystemPrompt, component.NewRoleDraft.SystemPrompt);
        Assert.Equal(Draft.PermissionsJson, component.NewRoleDraft.PermissionsJson);
        var applied = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.DoesNotContain("data-testid=\"role-ai-dialog\"", applied);
        Assert.Contains("data-testid=\"role-ai-draft\"", applied);
        Assert.Contains("value=\"Release manager\"", applied);

        Assert.Equal(1, await CountRolesAsync());

        // The human confirms through the ordinary create-role form.
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-new-form",
            "onsubmit",
            EventArgs.Empty);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(2, await db.Roles.CountAsync());
            var persisted = await db.Roles.AsNoTracking()
                .SingleAsync(role => role.Name == "Release manager");
            Assert.Equal("release-manager", persisted.AgentName);
            Assert.Equal("deepseek/deepseek-flash", persisted.Model);
            Assert.Equal(Draft.SystemPrompt, persisted.SystemPrompt);
            using var permissions = System.Text.Json.JsonDocument.Parse(persisted.PermissionsJson);
            Assert.Equal("deny", permissions.RootElement.GetProperty("edit").GetString());
            Assert.Equal("ask", permissions.RootElement.GetProperty("shell").GetString());
        }

        Assert.Empty(component.NewRoleDraft.Name);
    }

    [Theory]
    [InlineData(RolePromptAssistantFailureCode.Timeout)]
    [InlineData(RolePromptAssistantFailureCode.InvalidOutput)]
    [InlineData(RolePromptAssistantFailureCode.BriefTooLong)]
    public async Task Dialog_Failure_RendersTypedErrorAndWritesNoRole(
        RolePromptAssistantFailureCode code)
    {
        var graph = await SeedAsync();
        var assistant = new FakeRoleAssistantService { FailureCode = code };
        await using var provider = CreateProvider(assistant);
        await using var renderer = new ComponentTestRenderer(provider);
        var rendered = await renderer.RenderAsync<ProjectSettings>(Parameters(graph.Project.Id));
        var component = rendered.Component;

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-draft",
            "onclick",
            new MouseEventArgs());
        component.RoleAssistantBriefDraft = "A short brief.";
        await renderer.Dispatcher.InvokeAsync(component.GenerateRoleAsync);
        await renderer.Dispatcher.InvokeAsync(component.RefreshUiAsync);

        var html = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("data-testid=\"role-ai-error\"", html);
        Assert.Contains($"data-reason=\"{code}\"", html);
        Assert.DoesNotContain("data-testid=\"role-ai-preview\"", html);
        Assert.Null(component.RoleAssistantDraft);
        Assert.Equal(1, await CountRolesAsync());
    }

    [Fact]
    public async Task Dialog_Czech_RendersCzechCopyAndStableTestIds()
    {
        var graph = await SeedAsync();
        await using var provider = CreateProvider(new FakeRoleAssistantService());
        await using var renderer = new ComponentTestRenderer(provider);

        string html;
        string preview;
        using (new CultureScope("cs"))
        {
            var rendered = await renderer.RenderAsync<ProjectSettings>(Parameters(graph.Project.Id));
            await renderer.DispatchEventAsync(
                rendered.ComponentId,
                "data-testid",
                "role-ai-draft",
                "onclick",
                new MouseEventArgs());
            html = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));

            rendered.Component.RoleAssistantBriefDraft = "Role pro vydání.";
            await renderer.Dispatcher.InvokeAsync(rendered.Component.GenerateRoleAsync);
            await renderer.Dispatcher.InvokeAsync(rendered.Component.RefreshUiAsync);
            preview = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        }

        Assert.Contains("data-testid=\"settings-role-library\"", html);
        Assert.Contains("data-testid=\"role-ai-dialog\"", html);
        Assert.Contains("data-testid=\"role-ai-brief\"", html);
        Assert.Contains("data-testid=\"role-ai-generate\"", html);
        Assert.Contains("Navrhnout pomocí AI", html);
        Assert.Contains("Krátké zadání", html);
        Assert.Contains("Kontext projektu a týmu", html);
        Assert.Contains("Tým: Knihovna rolí", html);
        Assert.Contains("Navrhnout roli", html);
        Assert.DoesNotContain("Draft with AI", html);
        Assert.DoesNotContain("Project and team context", html);

        Assert.Contains("data-testid=\"role-ai-preview\"", preview);
        Assert.Contains("data-testid=\"role-ai-apply\"", preview);
        Assert.Contains("Náhled návrhu", preview);
        Assert.Contains("Zobrazovaný název", preview);
        Assert.Contains("Název agenta v OpenCode", preview);
        Assert.Contains("Systémový prompt", preview);
        Assert.Contains("Použít tento návrh", preview);
        Assert.Contains("value=\"Release manager\"", preview);
    }

    [Fact]
    public async Task Dialog_UsesTheConfiguredBriefCapInsteadOfAHardcodedOne()
    {
        var graph = await SeedAsync();
        await using var provider = CreateProvider(
            new FakeRoleAssistantService(),
            new RolePromptAssistantOptions { MaxBriefChars = 750 });
        await using var renderer = new ComponentTestRenderer(provider);
        var rendered = await renderer.RenderAsync<ProjectSettings>(Parameters(graph.Project.Id));

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-draft",
            "onclick",
            new MouseEventArgs());

        var html = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("maxlength=\"750\"", html);
        Assert.Contains("/ 750", html);
        Assert.Contains("At most 750 characters", html);
    }

    [Fact]
    public async Task Dialog_ReopeningClearsThePreviousBrief()
    {
        var graph = await SeedAsync();
        await using var provider = CreateProvider(new FakeRoleAssistantService());
        await using var renderer = new ComponentTestRenderer(provider);
        var rendered = await renderer.RenderAsync<ProjectSettings>(Parameters(graph.Project.Id));
        var component = rendered.Component;

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-draft",
            "onclick",
            new MouseEventArgs());
        component.RoleAssistantBriefDraft = "An old brief that must not carry over.";

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-cancel",
            "onclick",
            new MouseEventArgs());
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "role-ai-draft",
            "onclick",
            new MouseEventArgs());

        Assert.Equal(string.Empty, component.RoleAssistantBriefDraft);
        var html = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.DoesNotContain("An old brief", html);
        Assert.Contains("data-testid=\"role-ai-dialog\"", html);
    }

    private async Task<TaskGraph> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<int> CountRolesAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.Roles.CountAsync();
    }

    private static ParameterView Parameters(Guid projectId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId
        });

    private ServiceProvider CreateProvider(
        IRolePromptAssistantService assistant,
        RolePromptAssistantOptions? assistantOptions = null)
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton<IOptions<RolePromptAssistantOptions>>(
            Options.Create(assistantOptions ?? new RolePromptAssistantOptions()));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton(assistant);
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services.BuildServiceProvider();
    }

    private sealed class FakeRoleAssistantService : IRolePromptAssistantService
    {
        public int Calls { get; private set; }
        public string? LastBrief { get; private set; }
        public RolePromptAssistantFailureCode? FailureCode { get; init; }

        public Task<RolePromptAssistantResult> DraftAsync(
            Guid projectId,
            string brief,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastBrief = brief;
            return Task.FromResult(FailureCode is { } code
                ? RolePromptAssistantResult.Failed(code, $"typed {code}")
                : RolePromptAssistantResult.Success(Draft));
        }
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previousCulture;
        private readonly System.Globalization.CultureInfo _previousUiCulture;

        public CultureScope(string name)
        {
            _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            _previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            var culture = System.Globalization.CultureInfo.GetCultureInfo(name);
            System.Globalization.CultureInfo.CurrentCulture = culture;
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }

        public void Dispose()
        {
            System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
