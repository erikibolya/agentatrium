namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// The explicit anonymous allowlist for the HTTP boundary. Everything not listed here needs a
/// valid authentication cookie (or a machine credential checked by the endpoint itself).
/// This is the first of two layers: the page endpoints themselves also carry their
/// <c>[Authorize]</c> metadata, so widening this list cannot expose a page on its own.
/// </summary>
public static class AtriumAuthPaths
{
    private static readonly string[] AnonymousPrefixes =
    [
        "/login",
        "/register",
        "/auth/login",
        "/auth/register",
        "/auth/logout",
        "/api/health",
        // Machine surfaces. The maintenance endpoint checks Maintenance:ApiKey and every worker
        // call checks its per-worker bearer token; both return 401 themselves.
        "/api/maintenance",
        "/api/worker",
        "/_blazor",
        "/_framework",
        "/_content"
    ];

    /// <summary>
    /// Static files (office art, scripts, styles, the office asset manifest, fingerprints) are
    /// anonymous by extension, and only for safe read methods. A POST/PUT/DELETE to a path that
    /// merely ends in ".json" must still carry the cookie: an API route may use an extension
    /// later, and a state-changing request must never be admitted by its file name. There is
    /// deliberately no directory-prefix rule: "/office/" also matches the protected "/office" page
    /// route because Blazor ignores a trailing slash, and a directory prefix would silently
    /// expose that page. A path without one of these extensions always needs the cookie.
    /// </summary>
    private static readonly string[] StaticAssetExtensions =
    [
        ".css",
        ".js",
        ".map",
        ".json",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".webp",
        ".svg",
        ".ico",
        ".woff",
        ".woff2",
        ".ttf",
        ".webmanifest"
    ];

    /// <summary>
    /// Decides whether a request may skip the cookie requirement. <paramref name="method"/> is
    /// required on purpose: defaulting it would let a future caller silently admit a POST through
    /// the static-asset extension rule, so the allowlist stays method-aware by construction.
    /// </summary>
    public static bool AllowsAnonymous(PathString path, string method)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var prefix in AnonymousPrefixes)
        {
            if (value.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || value.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!IsReadMethod(method))
        {
            return false;
        }

        return StaticAssetExtensions.Any(
            extension => value.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsReadMethod(string? method) =>
        method is not null
        && (HttpMethods.IsGet(method) || HttpMethods.IsHead(method));
}
