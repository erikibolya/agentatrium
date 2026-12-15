using System.Globalization;
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// End-to-end localization checks over the real pages: the Czech catalog renders the board, the
/// office, the runs history and the header, the switcher persists the choice through the request
/// pipeline, and the document language follows the same code.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class LocalizationRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Board_RendersCzechAndEnglishChrome()
    {
        var graph = await SeedGraphAsync();
        var directory = new SingleProjectDirectory(graph.Project.Id, graph.Project.Name);

        var czech = WebUtility.HtmlDecode(await RenderPageAsync(typeof(Home), directory, [], "cs"));
        Assert.Contains(">Nástěnka</a>", czech);
        Assert.Contains(">Kancelář</a>", czech);
        Assert.Contains(">Designy</a>", czech);
        Assert.Contains(">Audity</a>", czech);
        Assert.Contains(">Metriky</a>", czech);
        Assert.DoesNotContain("data-testid=\"nav-runs\"", czech);
        Assert.DoesNotContain("data-testid=\"nav-knowledge\"", czech);
        Assert.DoesNotContain("data-testid=\"nav-settings\"", czech);
        Assert.DoesNotContain("data-testid=\"nav-workers\"", czech);
        Assert.DoesNotContain("data-testid=\"language-switcher\"", czech);
        Assert.DoesNotContain("data-testid=\"theme-toggle\"", czech);
        Assert.Contains("Hledat", czech);
        Assert.Contains("Hledat úkoly ve frontě, v průběhu a selhané", czech);
        Assert.Contains(">Ve frontě</span>", czech);
        Assert.Contains(">V průběhu</span>", czech);
        Assert.Contains(">Selhané</span>", czech);
        Assert.Contains(">Hotové</span>", czech);
        Assert.DoesNotContain(">Board</a>", czech);

        // Localization changes visible text only: every automation hook keeps its English name.
        Assert.Contains("data-testid=\"app-nav\"", czech);
        Assert.Contains("data-testid=\"nav-board\"", czech);
        Assert.Contains("data-testid=\"nav-metrics\"", czech);
        Assert.Contains("data-testid=\"new-task-button\"", czech);
        Assert.Contains("data-testid=\"task-row\"", czech);
        Assert.DoesNotContain("data-testid=\"nastenka\"", czech);

        var english = WebUtility.HtmlDecode(await RenderPageAsync(typeof(Home), directory, [], "en"));
        Assert.Contains(">Board</a>", english);
        Assert.Contains("Search", english);
        Assert.Contains("Search queued, in-progress and failed tasks", english);
        Assert.Contains(">Queued</span>", english);
        Assert.Contains(">In progress</span>", english);
        Assert.Contains(">Failed</span>", english);
        Assert.Contains(">Done</span>", english);
        Assert.DoesNotContain(">Nástěnka</a>", english);
    }

    [Fact]
    public async Task Preferences_SwitchesToCzechAndEnglish_AndMarksTheActiveLanguage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NavigationManager>(new StubNavigationManager("http://localhost/account"));
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        using (CultureScope.Use("cs"))
        {
            var preferences = await renderer.RenderAsync<AccountPreferences>(ParameterView.Empty);
            var czech = WebUtility.HtmlDecode(renderer.GetHtml(preferences.ComponentId));
            Assert.Contains("data-testid=\"account-preferences\"", czech);
            Assert.Contains("data-testid=\"preferences-language\"", czech);
            Assert.Contains("data-testid=\"preferences-language-cs\"", czech);
            Assert.Contains("aria-current=\"true\"", czech);
            Assert.Contains("?lang=en", czech.Replace("&amp;", "&"));
            Assert.Contains("aria-label=\"Jazyk\"", czech);
            Assert.Contains("Předvolby", czech);
            Assert.Contains("Motiv", czech);
            Assert.Contains("Tmavý", czech);
            Assert.Contains("Světlý", czech);
        }

        using (CultureScope.Use("en"))
        {
            var preferences = await renderer.RenderAsync<AccountPreferences>(ParameterView.Empty);
            var english = WebUtility.HtmlDecode(renderer.GetHtml(preferences.ComponentId));
            Assert.Contains("aria-label=\"Language\"", english);
            Assert.Contains(">English</a>", english);
            Assert.Contains(">Čeština</a>", english);
            Assert.Contains("Preferences", english);
            Assert.Contains("Theme", english);
            Assert.Contains("Dark", english);
            Assert.Contains("Light", english);
        }
    }

    [Fact]
    public async Task ClickingTheLanguageLink_ForcesAFullLoad_PersistsTheChoice_AndRendersCzech()
    {
        var graph = await SeedGraphAsync();
        var directory = new SingleProjectDirectory(graph.Project.Id, graph.Project.Name);

        // 1. The click in /account Preferences. Start with a query so the switch keeps the
        // addressable page instead of dropping the filter.
        var navigation = new StubNavigationManager("http://localhost/account?filter=review");

        var navServices = new ServiceCollection();
        navServices.AddLogging();
        navServices.AddSingleton<NavigationManager>(navigation);
        navServices.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        await using var navProvider = navServices.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(navProvider);

        using (CultureScope.Use("en"))
        {
            var preferences = await renderer.RenderAsync<AccountPreferences>(ParameterView.Empty);
            var html = renderer.GetHtml(preferences.ComponentId);
            Assert.Contains("data-testid=\"account-preferences\"", html);
            Assert.Contains("/account?filter=review&lang=cs", WebUtility.HtmlDecode(html));

            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(preferences.ComponentId, "preferences-language-cs"));
        }

        // The click must leave the circuit with a forced full page load; in-circuit navigation
        // would skip the server middleware that stores the choice.
        var switchedTo = Assert.Single(navigation.Navigations);
        Assert.Equal("/account?filter=review&lang=cs", switchedTo);
        Assert.True(Assert.Single(navigation.ForceLoads));

        // 2. The forced load reaches the real middleware: it sets the cookie, persists the
        // singleton row and redirects to the same page without the query key.
        await using var storeProvider = BuildStoreServices();
        var builder = new ApplicationBuilder(storeProvider);
        builder.UseAtriumLanguageSelection();
        var pipeline = builder.Build();

        var context = new DefaultHttpContext
        {
            RequestServices = storeProvider,
            Request =
            {
                Scheme = "http",
                Host = new HostString("localhost"),
                Path = "/runs",
                QueryString = new QueryString("?filter=review&lang=cs")
            }
        };
        context.Response.Body = new MemoryStream();

        await pipeline(context);

        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal("/runs?filter=review", context.Response.Headers.Location.ToString());
        Assert.Contains("atrium-lang=cs", context.Response.Headers.SetCookie.ToString());

        var store = storeProvider.GetRequiredService<LanguageSettingStore>();
        Assert.Equal("cs", await store.GetLanguageAsync());
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.LanguageSettings.SingleAsync(
                setting => setting.Id == LanguageSetting.SingletonId);
            Assert.Equal("cs", row.Language);
        }

        // 3. The reload. The request provider resolves the cookie; the applied culture drives the
        // html lang and the whole rendered page, not only the switcher.
        var reload = new DefaultHttpContext();
        reload.Request.Headers.Cookie = "atrium-lang=cs";
        var choice = await new AtriumRequestCultureProvider().DetermineProviderCultureResult(reload);
        var language = Assert.Single(choice!.Cultures).Value;
        Assert.NotNull(language);

        using (CultureScope.Use(language))
        {
            Assert.Equal("cs", AtriumCulture.HtmlLanguageCode);
            var czech = WebUtility.HtmlDecode(await RenderPageAsync(typeof(Home), directory, [], language));
            Assert.Contains(">Nástěnka</a>", czech);
            Assert.Contains(">Kancelář</a>", czech);
            Assert.Contains(">Metriky</a>", czech);
            Assert.Contains("aria-current=\"page\"", czech);
            Assert.DoesNotContain("data-testid=\"language-switcher\"", czech);
            Assert.DoesNotContain(">Board</a>", czech);
        }

        // 4. Switching back to English through the same header link and middleware persists the
        // choice just like the forward switch; the round trip is not a one-way door.
        using (CultureScope.Use("en"))
        {
            var back = new DefaultHttpContext
            {
                RequestServices = storeProvider,
                Request =
                {
                    Scheme = "http",
                    Host = new HostString("localhost"),
                    Path = "/runs",
                    QueryString = new QueryString("?filter=review&lang=en")
                }
            };
            back.Response.Body = new MemoryStream();

            await pipeline(back);

            Assert.Equal(StatusCodes.Status302Found, back.Response.StatusCode);
            Assert.Equal("/runs?filter=review", back.Response.Headers.Location.ToString());
            Assert.Contains("atrium-lang=en", back.Response.Headers.SetCookie.ToString());
            Assert.Equal("en", await store.GetLanguageAsync());

            await using var db = Database.CreateDbContext();
            var row = await db.LanguageSettings.SingleAsync(
                setting => setting.Id == LanguageSetting.SingletonId);
            Assert.Equal("en", row.Language);

            // The same cookie now reloads the English document and chrome.
            var englishReload = new DefaultHttpContext();
            englishReload.Request.Headers.Cookie = "atrium-lang=en";
            var englishChoice = await new AtriumRequestCultureProvider()
                .DetermineProviderCultureResult(englishReload);
            var englishLanguage = Assert.Single(englishChoice!.Cultures).Value;
            Assert.NotNull(englishLanguage);
            Assert.Equal("en", AtriumCulture.HtmlLanguageCode);
            var english = WebUtility.HtmlDecode(
                await RenderPageAsync(typeof(Home), directory, [], englishLanguage));
            Assert.Contains(">Board</a>", english);
            Assert.DoesNotContain(">Nástěnka</a>", english);
        }
    }

    [Fact]
    public async Task Office_RendersCzechRoomChromeAndHireAction()
    {
        var graph = await SeedGraphAsync();
        var directory = new SingleProjectDirectory(graph.Project.Id, graph.Project.Name);

        var czech = WebUtility.HtmlDecode(await RenderPageAsync(
            typeof(Home),
            directory,
            new Dictionary<string, object?> { ["InitialView"] = "office" },
            "cs"));

        Assert.Contains("Stavové prstence", czech);
        Assert.Contains("Přijmout agenta", czech);
        Assert.DoesNotContain("Status rings", czech);
    }

    [Fact]
    public async Task RunHistory_RendersCzechTableAndEnglishTable()
    {
        var graph = await SeedGraphAsync();
        await SeedRunAsync(graph);

        var czech = WebUtility.HtmlDecode(await RenderPageAsync(
            typeof(RunHistory),
            new SingleProjectDirectory(graph.Project.Id, graph.Project.Name),
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id },
            "cs"));

        Assert.Contains("Historie běhů", czech);
        Assert.Contains("Jen pro čtení", czech);
        Assert.Contains("Všechny běhy", czech);
        Assert.Contains("Zahájeno", czech);
        Assert.Contains("Náklady", czech);
        Assert.DoesNotContain("Run history", czech);

        var english = WebUtility.HtmlDecode(await RenderPageAsync(
            typeof(RunHistory),
            new SingleProjectDirectory(graph.Project.Id, graph.Project.Name),
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id },
            "en"));

        Assert.Contains("Run history", english);
        Assert.Contains("Read-only", english);
    }

    [Fact]
    public async Task ErrorAndNotFoundPages_RenderCzech()
    {
        using var culture = CultureScope.Use("cs");

        var notFound = WebUtility.HtmlDecode(await RenderAsync<NotFound>());
        Assert.Contains("Nenalezeno", notFound);
        Assert.Contains("hledaný obsah neexistuje", notFound);
    }

    [Fact]
    public void HtmlLanguageCode_FollowsTheChosenCulture()
    {
        using (CultureScope.Use("cs"))
        {
            Assert.Equal("cs", AtriumCulture.HtmlLanguageCode);
            Assert.Equal("Nástěnka", UiText.Nav.Board);
        }


        using (CultureScope.Use("en-GB"))
        {
            Assert.Equal("en", AtriumCulture.HtmlLanguageCode);
            Assert.Equal("Board", UiText.Nav.Board);
        }

        using (CultureScope.Use("de-DE"))
        {
            Assert.Equal("en", AtriumCulture.HtmlLanguageCode);
        }
    }

    [Fact]
    public async Task RequestCultureProvider_PrefersExplicitThenCookieThenBrowserThenEnglish()
    {
        var provider = new AtriumRequestCultureProvider();

        var explicitChoice = await provider.DetermineProviderCultureResult(
            Context(query: "?lang=cs", cookie: "en", acceptLanguage: "en-US,en;q=0.9"));
        Assert.Equal("cs", explicitChoice!.Cultures.Single().ToString());

        var cookieChoice = await provider.DetermineProviderCultureResult(
            Context(cookie: "cs", acceptLanguage: "en-US,en;q=0.9"));
        Assert.Equal("cs", cookieChoice!.Cultures.Single().ToString());

        var browserChoice = await provider.DetermineProviderCultureResult(
            Context(acceptLanguage: "en;q=0.2, cs;q=0.9"));
        Assert.Equal("cs", browserChoice!.Cultures.Single().ToString());

        var fallback = await provider.DetermineProviderCultureResult(
            Context(acceptLanguage: "de-DE,de;q=0.9"));
        Assert.Null(fallback);
    }

    [Fact]
    public async Task LanguageSwitchMiddleware_PersistsTheCookieAndTheSingletonRow()
    {
        await using var provider = BuildStoreServices();
        var builder = new ApplicationBuilder(provider);
        builder.UseAtriumLanguageSelection();
        var pipeline = builder.Build();

        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            Request =
            {
                Scheme = "http",
                Host = new HostString("localhost"),
                Path = "/",
                QueryString = new QueryString("?lang=cs&project=abc")
            }
        };
        context.Response.Body = new MemoryStream();

        using var english = CultureScope.Use("en");
        await pipeline(context);

        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal("/?project=abc", context.Response.Headers.Location.ToString());
        Assert.Contains("atrium-lang=cs", context.Response.Headers.SetCookie.ToString());

        var store = provider.GetRequiredService<LanguageSettingStore>();
        Assert.Equal("cs", await store.GetLanguageAsync());

        await using var db = Database.CreateDbContext();
        var row = await db.LanguageSettings.SingleAsync(setting => setting.Id == LanguageSetting.SingletonId);
        Assert.Equal("cs", row.Language);
    }

    [Fact]
    public async Task LanguageSettingStore_SeedsEnglishAndRejectsUnsupportedCodes()
    {
        await using var provider = BuildStoreServices();
        var store = provider.GetRequiredService<LanguageSettingStore>();

        Assert.Equal("en", await store.GetLanguageAsync());
        Assert.Equal("cs", await store.SetLanguageAsync("cs"));
        Assert.Equal("cs", await store.GetLanguageAsync());
        Assert.Equal("en", await store.SetLanguageAsync("en-GB"));

        await Assert.ThrowsAsync<ArgumentException>(() => store.SetLanguageAsync("de"));
    }

    private ServiceProvider BuildStoreServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<LanguageSettingStore>();
        services.AddSingleton<ILanguageSettingSource>(
            provider => provider.GetRequiredService<LanguageSettingStore>());
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext Context(
        string? query = null,
        string? cookie = null,
        string? acceptLanguage = null)
    {
        var context = new DefaultHttpContext();
        if (query is not null)
        {
            context.Request.QueryString = new QueryString(query);
        }

        if (cookie is not null)
        {
            context.Request.Headers.Cookie = $"atrium-lang={cookie}";
        }

        if (acceptLanguage is not null)
        {
            context.Request.Headers.AcceptLanguage = acceptLanguage;
        }

        return context;
    }

    private async Task<string> RenderPageAsync(
        Type componentType,
        IProjectDirectory directory,
        Dictionary<string, object?> parameters,
        string culture)
    {
        using var scope = CultureScope.Use(culture);
        var services = BuildPageServices(directory);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync(
                componentType,
                ParameterView.FromDictionary(parameters));
            return output.ToHtmlString();
        });
    }

    private async Task<string> RenderAsync<T>()
        where T : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<T>(ParameterView.Empty);
            return output.ToHtmlString();
        });
    }

    private ServiceCollection BuildPageServices(IProjectDirectory directory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(provider => provider.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<IReviewService, StubReviewService>();
        services.AddSingleton(directory);
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<ITaskService>(new StubTaskService());
        services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
        services.AddSingleton<IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(provider => provider.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services;
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task SeedRunAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 12, 6, 9, 4, 0, TimeSpan.Zero)
        });
        await db.SaveChangesAsync();
    }

    private sealed class SingleProjectDirectory(Guid id, string name) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>([new ProjectOption(id, name)]);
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
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previousCulture;
        private readonly CultureInfo _previousUiCulture;

        private CultureScope(CultureInfo culture)
        {
            _previousCulture = CultureInfo.CurrentCulture;
            _previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }

        public static CultureScope Use(string culture) => new(CultureInfo.GetCultureInfo(culture));

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
