using Microsoft.AspNetCore.HttpsPolicy;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Production HTTPS redirection settings. The app listens on HTTP inside the container and
/// Traefik terminates TLS, so the redirect target must be explicit; otherwise
/// <c>UseHttpsRedirection</c> cannot determine a port and silently does nothing.
/// </summary>
public static class HttpsRedirectionExtensions
{
    public const int HttpsPort = 443;

    public static IServiceCollection AddAtriumHttpsRedirection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Configure<HttpsRedirectionOptions>(options => options.HttpsPort = HttpsPort);
        return services;
    }
}
