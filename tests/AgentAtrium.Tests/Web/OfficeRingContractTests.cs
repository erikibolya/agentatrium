using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Office;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// docs/OFFICE_LAYOUT.md section 4: every persisted state has one documented ring, one chip label
/// and one non-colour glyph, and the lime selection ring stays on top.
/// </summary>
public sealed class OfficeRingContractTests
{
    public static TheoryData<AgentState> States => new(Enum.GetValues<AgentState>());

    [Theory]
    [MemberData(nameof(States))]
    public void EveryAgentState_HasTheDocumentedRingAndChip(AgentState state)
    {
        var label = OfficeDisplay.StateLabel(state);
        var glyph = OfficeDisplay.StateGlyph(state);
        var color = OfficeDisplay.StateRingColor(state);
        var description = OfficeDisplay.StateRingDescription(state);

        Assert.False(string.IsNullOrWhiteSpace(label));
        Assert.False(string.IsNullOrWhiteSpace(glyph));
        Assert.Matches("^#[0-9a-fA-F]{6}$", color);
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains("ring", description, StringComparison.OrdinalIgnoreCase);

        var legend = Assert.Single(OfficeDisplay.RingLegends, row => row.State == state);
        Assert.Equal(label, legend.Label);
        Assert.Equal(glyph, legend.Glyph);
        Assert.Equal(color, legend.Color);
        Assert.Equal(description, legend.Description);
    }

    [Fact]
    public void RingLegend_HasSevenDistinctStatesLabelsAndGlyphs()
    {
        Assert.Equal(Enum.GetValues<AgentState>().Length, OfficeDisplay.RingLegends.Count);
        Assert.Equal(
            Enum.GetValues<AgentState>().OrderBy(state => state),
            OfficeDisplay.RingLegends.Select(row => row.State).OrderBy(state => state));
        Assert.Equal(
            OfficeDisplay.RingLegends.Count,
            OfficeDisplay.RingLegends.Select(row => row.Label).Distinct().Count());
        Assert.Equal(
            OfficeDisplay.RingLegends.Count,
            OfficeDisplay.RingLegends.Select(row => row.Glyph).Distinct().Count());
    }

    [Fact]
    public void Thinking_IsVioletOnTheFloorAndInTheChrome()
    {
        Assert.Equal("#a78bfa", OfficeDisplay.StateRingColor(AgentState.Thinking));
        Assert.Contains("#a78bfa", OfficeDisplay.StateDot(AgentState.Thinking));
        Assert.Contains("#a78bfa", OfficeDisplay.StateChip(AgentState.Thinking));
    }

    [Fact]
    public void Selection_KeepsTheLimeRingAndItsDocumentedPulse()
    {
        Assert.Equal("#b8f36b", OfficeDisplay.SelectionColor);
        Assert.Contains("lime desk ring 3 px", OfficeDisplay.SelectionRingDescription);
        Assert.Contains("character ring 2 px", OfficeDisplay.SelectionRingDescription);
        Assert.Contains("1.257 s", OfficeDisplay.SelectionRingDescription);
        Assert.Contains("solid under reduced motion", OfficeDisplay.SelectionRingDescription);
    }

    [Fact]
    public async Task RingLegend_RendersEveryStateAndTheLimeSelection()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ProjectPanel>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["ProjectId"] = snapshot.ProjectId,
                    ["SelectedAgentId"] = snapshot.Agents[0].Id,
                    ["LiveState"] = "live",
                    ["LiveText"] = "Live"
                }));
            return output.ToHtmlString();
        });

        Assert.Contains("data-testid=\"project-panel-rings\"", html);
        Assert.Contains(">Status rings<", html);
        Assert.Contains("The chip label is the state; the ring is a glance aid. The lime ring means selected.", html);

        foreach (var ring in OfficeDisplay.RingLegends)
        {
            Assert.Contains($"data-ring-state=\"{ring.State}\"", html);
            Assert.Contains(ring.Label, html);
            Assert.Contains(ring.Color, html);
        }

        Assert.Contains("data-ring-state=\"selection\"", html);
        Assert.Contains(">Selected<", html);
    }
}
