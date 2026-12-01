using Microsoft.AspNetCore.HttpOverrides;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Configures forwarded headers for a reverse proxy deployment.
/// </summary>
public static class ForwardedHeadersExtensions
{
    /// <summary>
    /// Trusts <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> from the private Docker/Traefik
    /// network. The app container publishes no host port, so only Traefik can reach it; clearing
    /// the known networks is required because Traefik connects from a bridge address, not loopback.
    /// Do not expose the app container directly to untrusted clients: they could spoof the scheme.
    /// </summary>
    public static IApplicationBuilder UseAtriumForwardedHeaders(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };

        // Traefik's container address is not known ahead of time and is not loopback. The trust
        // boundary is the private compose network plus the absence of a published app port.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();

        return app.UseForwardedHeaders(options);
    }
}
