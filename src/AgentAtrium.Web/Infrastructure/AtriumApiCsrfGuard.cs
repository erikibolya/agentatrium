using System.Security.Claims;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Defense-in-depth for cookie-authenticated state-changing <c>/api</c> requests.
/// </summary>
/// <remarks>
/// The session cookie is <c>SameSite=Lax</c>, so an ordinary cross-site top-level POST does not
/// carry it. That still leaves a same-site but different-origin page able to send a form POST.
/// This guard refuses an unsafe <c>/api</c> request whose browser provenance headers name another
/// origin: a present <c>Origin</c> must match the request scheme, host and port exactly, and a
/// present <c>Sec-Fetch-Site</c> must be <c>same-origin</c>. Requests with neither header are
/// non-browser first-party callers (the Blazor circuit, a CLI, or the test client); they are left
/// to the cookie gate and endpoint authorization, so they are not forced to carry a browser CSRF
/// token.
///
/// The machine surfaces are exempt because they validate their own credential:
/// <c>/api/maintenance</c> requires the deployment key and <c>/api/worker</c> requires the
/// per-worker bearer token. A browser CSRF token must never be required there.
/// </remarks>
public static class AtriumApiCsrfGuard
{
    /// <summary>Stable error code for a refused cross-origin API request.</summary>
    public const string ErrorCode = "cross_origin";

    /// <summary>Public message for a refused cross-origin API request; it never echoes the input.</summary>
    public const string ErrorMessage = "Cross-origin state-changing API requests are not allowed.";

    private const string ApiPrefix = "/api";
    private const string MaintenancePrefix = "/api/maintenance";
    private const string WorkerPrefix = "/api/worker";

    /// <summary>
    /// Installs the guard after the cookie gate. The guard only acts on requests that are already
    /// authenticated; an anonymous <c>/api</c> request keeps the gate's 401.
    /// </summary>
    public static IApplicationBuilder UseAtriumApiCsrfGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(async (context, next) =>
        {
            if (!RequiresSameOrigin(context.Request, context.User)
                || IsSameOrigin(context.Request))
            {
                await next(context);
                return;
            }

            await Results.Json(
                    new AtriumApiCsrfError(ErrorCode, ErrorMessage),
                    statusCode: StatusCodes.Status403Forbidden)
                .ExecuteAsync(context);
        });
    }

    /// <summary>
    /// True when the request is an unsafe method under <c>/api</c>, is authenticated, and is not
    /// one of the machine surfaces that validates its own credential.
    /// </summary>
    public static bool RequiresSameOrigin(HttpRequest request, ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);

        return user.Identity?.IsAuthenticated == true
            && request.Path.StartsWithSegments(ApiPrefix)
            && !IsSafeMethod(request.Method)
            && !IsMachineSurface(request.Path);
    }

    /// <summary>
    /// True when the browser provenance headers are absent (a non-browser first-party caller) or
    /// both name this exact request origin. A present header that disagrees fails closed.
    /// </summary>
    public static bool IsSameOrigin(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var site = request.Headers["Sec-Fetch-Site"];
        if (site.Count > 0
            && (site.Count != 1
                || !string.Equals(site[0], "same-origin", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var origins = request.Headers["Origin"];
        if (origins.Count == 0)
        {
            return true;
        }

        if (origins.Count != 1 || !TryReadOrigin(origins[0], out var origin))
        {
            return false;
        }

        return Uri.TryCreate(
                $"{request.Scheme}://{request.Host.ToUriComponent()}",
                UriKind.Absolute,
                out var current)
            && Uri.Compare(
                origin,
                current,
                UriComponents.SchemeAndServer,
                UriFormat.UriEscaped,
                StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool TryReadOrigin(string? value, out Uri origin)
    {
        origin = null!;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || parsed.UserInfo.Length > 0
            || parsed.AbsolutePath != "/"
            || parsed.Query.Length > 0
            || parsed.Fragment.Length > 0)
        {
            return false;
        }

        origin = parsed;
        return true;
    }

    private static bool IsMachineSurface(PathString path) =>
        path.StartsWithSegments(MaintenancePrefix)
        || path.StartsWithSegments(WorkerPrefix);

    private static bool IsSafeMethod(string? method) =>
        method is not null
        && (HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method));
}

/// <summary>Stable JSON body for a refused cross-origin state-changing API request.</summary>
public sealed record AtriumApiCsrfError(string Error, string Message);
