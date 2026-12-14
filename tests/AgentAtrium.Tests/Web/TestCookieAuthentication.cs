using System.Security.Claims;
using AgentAtrium.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Adds the API origin guard to an isolated endpoint host and marks each request as a
/// cookie-authenticated first party. Those hosts intentionally omit the app's cookie middleware,
/// so this only satisfies the guard's "cookie-authenticated" precondition; the endpoint services
/// still decide authorization themselves.
/// </summary>
internal static class TestCookieAuthentication
{
    public static IApplicationBuilder UseTestCookieAuthenticationAndApiCsrfGuard(
        this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("N"))],
                CookieAuthenticationDefaults.AuthenticationScheme));
            await next();
        });

        return app.UseAtriumApiCsrfGuard();
    }
}
