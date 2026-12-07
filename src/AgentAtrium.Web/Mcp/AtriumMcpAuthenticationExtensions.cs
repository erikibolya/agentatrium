using System.Text.Json;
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
                if (!AtriumMcpAuth.IsAuthorized(
                        options,
                        context.Request.Headers.Authorization.ToString(),
                        context.Connection.RemoteIpAddress))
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

                context.Response.Headers.CacheControl = "no-store";
                await next();
            }));
    }
}
