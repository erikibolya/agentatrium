namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Records the address the TCP connection actually came from before forwarded headers rewrite
/// <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/>.
/// </summary>
/// <remarks>
/// A security check must not trust <c>RemoteIpAddress</c> after <c>UseForwardedHeaders</c>: a
/// container on a trusted proxy network can send <c>X-Forwarded-For: 127.0.0.1</c> and be treated
/// as loopback. The MCP auth middleware therefore compares the captured peer address, and refuses
/// the loopback fallback for any request that arrived through a forwarding proxy.
/// </remarks>
public static class AtriumClientOrigin
{
    /// <summary>The <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> key of the raw peer.</summary>
    public const string ItemKey = "Atrium:ClientIpAddress";

    /// <summary>Must be registered before <c>UseAtriumForwardedHeaders</c>.</summary>
    public static IApplicationBuilder UseAtriumClientOrigin(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use((context, next) =>
        {
            context.Items[ItemKey] = context.Connection.RemoteIpAddress;
            return next();
        });
    }

    /// <summary>
    /// The peer address before forwarded headers were applied. Falls back to the live connection
    /// address when the capture middleware is not in the pipeline (tests, alternate hosts).
    /// </summary>
    public static System.Net.IPAddress? GetOriginalClientIpAddress(this Microsoft.AspNetCore.Http.HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Items.TryGetValue(ItemKey, out var value) && value is System.Net.IPAddress address
            ? address
            : context.Connection.RemoteIpAddress;
    }
}
