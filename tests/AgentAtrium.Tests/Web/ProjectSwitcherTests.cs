using System.Globalization;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>The global project switcher lists persisted projects and preserves the current page.</summary>
public sealed class ProjectSwitcherTests
{
    [Fact]
    public async Task ProjectSwitcher_RendersPersistedProjectsAndNavigatesWithTheQuery()
    {
        var first = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var second = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProjectDirectory>(new TwoProjectDirectory(first, second));
        var navigation = new StubNavigationManager();
        services.AddSingleton<NavigationManager>(navigation);

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSwitcher>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = first
            }));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"project-switcher\"", html);
        Assert.Contains(">First</option>", html);
        Assert.Contains(">Second</option>", html);

        await renderer.Dispatcher.InvokeAsync(() =>
        {
            component.Component.SelectAsync(new ChangeEventArgs { Value = second.ToString() });
            return Task.CompletedTask;
        });

        Assert.Contains($"/?project={second}", navigation.Navigations);
    }

    [Fact]
    public async Task ProjectSwitcher_CzechCulture_RendersCzechLabelAndKeepsTheTestId()
    {
        var first = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var second = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProjectDirectory>(new TwoProjectDirectory(first, second));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());

        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        string html;
        try
        {
            var czech = CultureInfo.GetCultureInfo("cs");
            CultureInfo.CurrentCulture = czech;
            CultureInfo.CurrentUICulture = czech;

            await using var provider = services.BuildServiceProvider();
            await using var renderer = new ComponentTestRenderer(provider);
            var component = await renderer.RenderAsync<ProjectSwitcher>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ProjectId"] = first
                }));
            html = renderer.GetHtml(component.ComponentId);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }

        Assert.Contains("data-testid=\"project-switcher\"", html);
        Assert.Contains("aria-label=\"Projekt\"", html);
        Assert.Contains(">Projekt</span>", html);
        Assert.Contains(">First</option>", html);
        Assert.Contains(">Second</option>", html);
        Assert.DoesNotContain(">Project</span>", html);
    }

    private sealed class TwoProjectDirectory(Guid first, Guid second) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(first, "First"),
                new ProjectOption(second, "Second")
            ]);
    }
}
