using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Regression fence for the clipboard transport. The bridge sends every pasted file as one base64
/// interop message, so the Blazor circuit must accept a payload larger than the 32 KB SignalR
/// default; otherwise a normal screenshot or an over-limit file closes the circuit before the
/// intake can attach it or show the 5 MB / 10 MB prompt.
/// </summary>
public sealed class BlazorCircuitTransportTests
{
    [Fact]
    public void InteractiveServerHub_AcceptsPayloadsLargerThanTheSignalRDefault()
    {
        var options = BuildHubOptions();

        Assert.NotNull(options.MaximumReceiveMessageSize);
        Assert.True(
            options.MaximumReceiveMessageSize > 32 * 1024,
            $"the circuit still receives only {options.MaximumReceiveMessageSize} bytes");
    }

    [Fact]
    public void InteractiveServerHub_AcceptsTheBase64OfTheTotalAttachmentBudgetAndOneOverLimitFile()
    {
        var options = BuildHubOptions();

        // A single file over the 5 MB per-file prompt is still sent in full so the component can
        // reject it with the matching error; base64 inflates it by 4/3.
        var largestFileBytes = 6L * 1024 * 1024;
        var base64Overhead = 4.0 / 3.0;
        var needed = (long)Math.Ceiling(largestFileBytes * base64Overhead) + 4096;

        Assert.NotNull(options.MaximumReceiveMessageSize);
        Assert.True(
            options.MaximumReceiveMessageSize >= needed,
            $"the circuit accepts {options.MaximumReceiveMessageSize} bytes, less than the {needed} " +
            "bytes needed to carry a pasted file above the 5 MB prompt");
        Assert.True(
            options.MaximumReceiveMessageSize >= (long)TaskIntakeService.MaxTotalAttachmentBytes);
    }

    [Fact]
    public void Configuration_IsIdempotent()
    {
        var options = new HubOptions();

        BlazorCircuitTransport.ConfigureHubOptions(options);
        BlazorCircuitTransport.ConfigureHubOptions(options);

        Assert.Equal(BlazorCircuitTransport.MaximumReceiveMessageSize, options.MaximumReceiveMessageSize);
    }

    private static HubOptions BuildHubOptions()
    {
        var services = new ServiceCollection();
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.Configure<HubOptions>(BlazorCircuitTransport.ConfigureHubOptions);

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HubOptions>>().Value;
    }
}
