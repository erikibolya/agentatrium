using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using IPNetwork = System.Net.IPNetwork;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Configures forwarded headers for the reverse-proxy deployment.
/// </summary>
public static class AtriumForwardedHeaders
{
    /// <summary>
    /// Default Traefik network on Holly. Override with
    /// <c>ForwardedHeaders:KnownNetworks</c> (comma-separated CIDRs) when the proxy network differs.
    /// </summary>
    public const string DefaultTraefikNetwork = "172.28.0.0/16";

    /// <summary>
    /// Trusts <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> only from loopback and the
    /// configured Traefik network. The app publishes no host port, which limits exposure, but
    /// other containers on the stack network can still open an HTTP connection. They are not in
    /// the trusted ranges, so they cannot spoof the scheme; do not add those ranges to the
    /// allowlist. Do not expose the app container directly to untrusted clients.
    /// </summary>
    public static IApplicationBuilder UseAtriumForwardedHeaders(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var configuration = app.ApplicationServices.GetService(typeof(IConfiguration)) as IConfiguration;
        var networks = configuration?["ForwardedHeaders:KnownNetworks"];
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };

        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();

        foreach (var network in ParseNetworks(networks))
        {
            options.KnownIPNetworks.Add(network);
        }

        // The Docker healthcheck calls the app over loopback with X-Forwarded-Proto, and Blazor
        // Server local requests may also originate there. Trust loopback explicitly.
        options.KnownProxies.Add(IPAddress.Loopback);
        options.KnownProxies.Add(IPAddress.IPv6Loopback);

        // Keep the real peer so a security check can tell a direct local call from a request the
        // proxy rewrote to a loopback address.
        app.UseAtriumClientOrigin();
        return app.UseForwardedHeaders(options);
    }

    private static IEnumerable<IPNetwork> ParseNetworks(string? value)
    {
        var source = string.IsNullOrWhiteSpace(value) ? DefaultTraefikNetwork : value;
        foreach (var part in source.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPNetwork.TryParse(part, out var network))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownNetworks contains '{part}', which is not a valid CIDR network. " +
                    $"Use comma-separated values such as '{DefaultTraefikNetwork}'.");
            }

            yield return network;
        }
    }
}
