using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// Configuration for the read-only MCP endpoint, bound from <c>Atrium:Mcp</c>.
/// </summary>
/// <remarks>
/// A configured token is the only credential accepted: requests must send
/// <c>Authorization: Bearer &lt;token&gt;</c>. When no token is configured the endpoint is limited
/// to loopback callers, which is the local development/preview boundary. Behind the LAN/VPN
/// reverse proxy the remote address is the proxy, so a deployment must configure a token.
/// </remarks>
public sealed class AtriumMcpOptions
{
    public const string SectionName = "Atrium:Mcp";
    public const int MinimumTokenLength = 24;

    /// <summary>The path of the Streamable HTTP endpoint. Default <c>/mcp</c>.</summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>When false, the endpoint is not mapped and every request reads 404.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Bearer token from configuration or <c>Atrium__Mcp__Token</c>. Null or empty uses the
    /// loopback-only preview boundary.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>Allow loopback callers when no token is configured. Default true.</summary>
    public bool AllowLoopbackWithoutToken { get; set; } = true;

    public string ServerName { get; set; } = "agentatrium-read-only";

    public string ServerVersion { get; set; } = "1.0.0";

    public string NormalizedPath =>
        string.IsNullOrWhiteSpace(Path)
            ? "/mcp"
            : Path.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/mcp";

    public static void Validate(AtriumMcpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(options.Token) &&
            options.Token.Trim().Length < MinimumTokenLength)
        {
            throw new InvalidOperationException(
                $"Atrium:Mcp:Token must be at least {MinimumTokenLength} characters when configured.");
        }

        if (!string.IsNullOrWhiteSpace(options.Path) &&
            !options.Path.TrimStart().StartsWith('/'))
        {
            throw new InvalidOperationException("Atrium:Mcp:Path must be an absolute path such as /mcp.");
        }

        // NormalizedPath turns an empty or slash-only path into the default /mcp. Reject the site
        // root explicitly instead of silently moving the machine endpoint; "/" is the board page.
        if (!string.IsNullOrWhiteSpace(options.Path) &&
            options.Path.Trim().Trim('/').Length == 0)
        {
            throw new InvalidOperationException(
                "Atrium:Mcp:Path must not be the site root; '/' is the board page.");
        }

        // The MCP guard authenticates the caller before the cookie gate. If the configured path
        // overlapped an app or framework route, a machine credential could stand in for the
        // browser cookie on that surface. Keep MCP on a dedicated path.
        var normalized = options.NormalizedPath;
        foreach (var reserved in ReservedAppPaths)
        {
            if (normalized.Equals(reserved, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(reserved + "/", StringComparison.OrdinalIgnoreCase)
                || reserved.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Atrium:Mcp:Path must not overlap the app route '{reserved}'.");
            }
        }
    }

    /// <summary>
    /// App, auth and framework prefixes that must never be the MCP machine path. Every routable
    /// page under <c>Components/Pages</c> contributes its first literal segment here; the
    /// <c>McpPathOverEveryRealPageRoute_IsRejectedAtStartup</c> test re-derives the list from the
    /// <c>@page</c> directives, so adding a page without reserving it fails the suite.
    /// </summary>
    private static readonly string[] ReservedAppPaths =
    [
        "/",
        "/api",
        "/auth",
        "/login",
        "/register",
        "/account",
        "/office",
        "/office-preview",
        "/designs",
        "/audits",
        "/knowledge",
        "/runs",
        "/knowledge",
        "/settings",
        "/workers",
        "/metrics",
        "/admin",
        "/administration",
        "/autonomy",
        "/Error",
        "/not-found",
        "/_blazor",
        "/_framework",
        "/_content"
    ];
}

/// <summary>Pure authorization decision, kept separate so tests can cover non-loopback callers.</summary>
public static class AtriumMcpAuth
{
    public static bool IsAuthorized(
        AtriumMcpOptions options,
        string? authorizationHeader,
        IPAddress? remoteAddress,
        bool receivedForwardedHeaders = false)
    {
        ArgumentNullException.ThrowIfNull(options);

        var expected = options.Token?.Trim();
        if (!string.IsNullOrEmpty(expected))
        {
            if (!TryReadBearer(authorizationHeader, out var presented))
            {
                return false;
            }

            var expectedBytes = Encoding.UTF8.GetBytes(expected);
            var presentedBytes = Encoding.UTF8.GetBytes(presented);
            return expectedBytes.Length == presentedBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
        }

        // The loopback fallback is a direct local call only. A request that carried forwarding
        // headers reached us through a proxy, so its client is not local even when the proxy
        // rewrote RemoteIpAddress to a loopback value.
        return options.AllowLoopbackWithoutToken &&
               !receivedForwardedHeaders &&
               remoteAddress is not null &&
               IPAddress.IsLoopback(remoteAddress);
    }

    private static bool TryReadBearer(string? header, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = header[prefix.Length..].Trim();
        return token.Length > 0;
    }
}
