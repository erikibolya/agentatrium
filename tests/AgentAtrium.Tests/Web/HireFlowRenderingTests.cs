#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The Hire flow is the primary recruiting surface. These tests drive the real rendered control
/// bindings, not only the component methods, and assert the preview and the emitted hire input.
/// </summary>
public sealed class HireFlowRenderingTests
{
    private static readonly Guid DesignerRoleId = Guid.NewGuid();
    private static readonly Guid ProgrammerRoleId = Guid.NewGuid();

    [Fact]
    public async Task HireModal_RendersRoleLookNameModelAndLiveCapacityPreview()
    {
        await using var host = await HireHost.StartAsync();

        Assert.Contains("data-testid=\"hire-modal\"", host.Html);
        Assert.Contains("Hire an agent", host.Html);
        Assert.Equal(2, CountOccurrences(host.Html, "data-testid=\"hire-role\""));
        Assert.Contains("data-role=\"Designer\"", host.Html);
        Assert.Contains("data-role=\"Programmer\"", host.Html);
        Assert.Equal(3, CountOccurrences(host.Html, "data-testid=\"hire-look\""));
        Assert.Contains("data-look=\"sprout\"", host.Html);
        Assert.Contains("data-look=\"ember\"", host.Html);
        Assert.Contains("data-look=\"tide\"", host.Html);
        Assert.Contains("data-testid=\"hire-name\"", host.Html);
        Assert.Contains("data-testid=\"hire-model\"", host.Html);
        Assert.Contains("data-testid=\"hire-preview\"", host.Html);
        Assert.Contains("data-testid=\"hire-preview-name\"", host.Html);
        Assert.Contains("New hire", host.Html);
        Assert.Contains("data-testid=\"hire-preview-capacity\"", host.Html);
        Assert.Contains("data-before=\"1\"", host.Html);
        Assert.Contains("data-after=\"2\"", host.Html);
        Assert.Contains("1 to 2", host.Html);
        Assert.Contains("Desk", host.Html);
        Assert.Contains("data-testid=\"hire-confirm\"", host.Html);
    }

    [Fact]
    public async Task HireModal_SelectsRoleLookAndName_ThenEmitsTheHireInput()
    {
        await using var host = await HireHost.StartAsync();

        await host.ClickAsync("data-testid=\"hire-role\"", "data-role", "Programmer");
        await host.ClickAsync("data-testid=\"hire-look\"", "data-look", "ember");
        await host.InputAsync("hire-name", "Nova Reed");
        await host.InputAsync("hire-model", "deepseek/deepseek-flash");

        Assert.Contains("Nova Reed", host.Html);
        Assert.Contains("Programmer", host.Html);
        Assert.Contains("data-look=\"ember\"", host.Html);
        Assert.Contains("data-before=\"0\"", host.Html);
        Assert.Contains("data-after=\"1\"", host.Html);
        Assert.Contains("0 to 1", host.Html);

        await host.ClickAsync("hire-confirm");

        var hired = Assert.IsType<HireAgentInput>(host.Hired);
        Assert.Equal(ProgrammerRoleId, hired.RoleId);
        Assert.Equal("Nova Reed", hired.DisplayName);
        Assert.Equal("ember", hired.Avatar);
        Assert.Equal("deepseek/deepseek-flash", hired.Model);
    }

    [Fact]
    public async Task HireModal_IgnoresTemporaryExternalistsInCapacityAndNames_ButKeepsTheirDesksOccupied()
    {
        // A running boost pads the office, but a permanent hire must see the long-lived roster.
        var externalist = Agents[0] with
        {
            Id = Guid.NewGuid(),
            DisplayName = "Externist 2",
            DeskIndex = 1,
            IsTemporary = true,
            TemporaryBoostId = Guid.NewGuid()
        };
        await using var host = await HireHost.StartAsync(temporaryAgents: [externalist]);

        // Designer still projects one permanent agent into two, not two into three.
        Assert.Contains("data-before=\"1\"", host.Html);
        Assert.Contains("data-after=\"2\"", host.Html);
        Assert.Contains("1 to 2", host.Html);

        // The active externalist really sits at desk 1 until the boost ends, so the preview and
        // the persisted hire agree on desk 3 (index 2). Promising #1 would be a lie.
        Assert.Contains("data-testid=\"hire-preview-desk\"", host.Html);
        Assert.Contains("#3", host.Html);

        // The name check still ignores the temporary externalist.
        await host.InputAsync("hire-name", "Externist 2");
        Assert.Contains("Available.", host.Html);
        Assert.DoesNotContain("already on the roster", host.Html);
    }

    [Fact]
    public async Task HireModal_RejectsADuplicateNameBeforeConfirming()
    {
        await using var host = await HireHost.StartAsync();

        await host.InputAsync("hire-name", "Aria");

        Assert.Contains("already on the roster", host.Html);
        Assert.Contains("disabled", host.Html);
        await host.ClickAsync("hire-confirm");
        Assert.Null(host.Hired);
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

    private static IReadOnlyList<RoleSettingsView> Roles =>
    [
        new(DesignerRoleId, "Designer", "designer", "openai/gpt-5.4", "Design.", "{}", 1),
        new(ProgrammerRoleId, "Programmer", "programmer", "anthropic/claude-sonnet-5-5", "Build.", "{}", 0)
    ];

    private static IReadOnlyList<AgentSettingsView> Agents =>
    [
        new(
            Guid.NewGuid(),
            "Aria",
            "AR",
            "#b8f36b",
            "sprout",
            0,
            DesignerRoleId,
            "Designer",
            null,
            "openai/gpt-5.4",
            0)
    ];

    private sealed class HireHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;
        private readonly RenderedComponent<HireAgentDialog> _dialog;
        private readonly HireSink _sink;

        private HireHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<HireAgentDialog> dialog,
            HireSink sink)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            _dialog = dialog;
            _sink = sink;
        }

        public string Html => _renderer.GetHtml(_dialog.ComponentId);

        public HireAgentInput? Hired => _sink.Input;

        public static async Task<HireHost> StartAsync(
            IReadOnlyList<AgentSettingsView>? agents = null,
            IReadOnlyList<AgentSettingsView>? temporaryAgents = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var sink = new HireSink();
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectName"] = "Atrium",
                ["Roles"] = Roles,
                ["Agents"] = agents ?? Agents,
                ["TemporaryAgents"] = temporaryAgents ?? [],
                ["OnHire"] = EventCallback.Factory.Create<HireAgentInput>(
                    sink,
                    input => sink.Input = input)
            });

            var dialog = await renderer.RenderAsync<HireAgentDialog>(parameters);
            return new HireHost(provider, renderer, parameters, dialog, sink);
        }

        public Task ClickAsync(string testId) =>
            _renderer.Dispatcher.InvokeAsync(() => _renderer.ClickAsync(_dialog.ComponentId, testId));

        public Task ClickAsync(string testId, string attribute, string value) =>
            _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.DispatchEventAsync(
                    _dialog.ComponentId,
                    attribute,
                    value,
                    "onclick",
                    new MouseEventArgs());
                await _dialog.Component.SetParametersAsync(_parameters);
            });

        public Task InputAsync(string testId, string value) =>
            _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.DispatchEventAsync(
                    _dialog.ComponentId,
                    "data-testid",
                    testId,
                    "oninput",
                    new ChangeEventArgs { Value = value });
                await _dialog.Component.SetParametersAsync(_parameters);
            });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class HireSink
    {
        public HireAgentInput? Input { get; set; }
    }

}
