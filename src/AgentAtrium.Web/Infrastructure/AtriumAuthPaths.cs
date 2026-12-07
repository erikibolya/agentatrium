namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// The explicit anonymous allowlist for the HTTP boundary. Everything not listed here needs a
/// valid authentication cookie (or a machine credential checked by the endpoint itself).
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

    private static readonly string[] AnonymousDirectories =
    [
        "/js/",
        "/css/",
        "/office/"
    ];

    private static readonly string[] StaticAssetExtensions =
    [
        ".css",
        ".js",
        ".map",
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

    public static bool AllowsAnonymous(PathString path)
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

        foreach (var directory in AnonymousDirectories)
        {
            if (value.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return StaticAssetExtensions.Any(
            extension => value.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }
}
