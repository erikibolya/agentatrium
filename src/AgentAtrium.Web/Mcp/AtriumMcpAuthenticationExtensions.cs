using System.Security.Claims;
using System.Text.Json;
using AgentAtrium.Web.Infrastructure;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// Guards <c>/mcp</c> before the MCP transport sees a request. A configured bearer token is
/// mandatory; without one only loopback callers are accepted. The refusal is plain JSON and never
/// invokes a tool.
/// </summary>
public static class AtriumMcpAuthenticationExtensions
{
    public static IApplicationBuilder UseAtriumMcpAuthentication(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = app.ApplicationServices.GetRequiredService<IOptions<AtriumMcpOptions>>().Value;
        if (!options.Enabled)
        {
            return app;
        }

        var path = options.NormalizedPath;
        return app.UseWhen(
            context => context.Request.Path.StartsWithSegments(path),
            branch => branch.Use(async (context, next) =>
            {
                // Use the peer captured before UseForwardedHeaders so a spoofed
                // "X-Forwarded-For: 127.0.0.1" from a trusted proxy network cannot pass as local.
                // A rewritten address (or a forwarded header) marks the request as proxied.
                var originalAddress = context.GetOriginalClientIpAddress();
                var wasForwarded =
                    context.Request.Headers.ContainsKey("X-Forwarded-For") ||
                    (originalAddress is not null &&
                     context.Connection.RemoteIpAddress is not null &&
                     !originalAddress.Equals(context.Connection.RemoteIpAddress));
                if (!AtriumMcpAuth.IsAuthorized(
                        options,
                        context.Request.Headers.Authorization.ToString(),
                        originalAddress,
                        wasForwarded))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    context.Response.ContentType = "application/json; charset=utf-8";
                    context.Response.Headers.CacheControl = "no-store";
                    await context.Response.WriteAsync(
                        JsonSerializer.Serialize(new
                        {
                            error = "unauthorized",
                            message = string.IsNullOrWhiteSpace(options.Token)
                                ? "The Atrium MCP endpoint accepts loopback callers only. Configure Atrium:Mcp:Token for remote access."
                                : "A valid Authorization: Bearer token is required."
                        }),
                        context.RequestAborted);
                    return;
                }

                // The guard is the authentication boundary for this machine surface. Give an
                // authorised caller a real principal so the cookie gate and the endpoint
                // [Authorize] fallback admit it without a browser cookie. The identity is scoped
                // to requests under the configured MCP path; every other route keeps the cookie
                // requirement because this middleware branch does not run for it.
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, "atrium-mcp"),
                    new Claim(ClaimTypes.Name, "AgentAtrium MCP"),
                    new Claim(ClaimTypes.Role, "Mcp")
                ], authenticationType: "AtriumMcp"));

                context.Response.Headers.CacheControl = "no-store";
                await next();
            }));
    }
}
