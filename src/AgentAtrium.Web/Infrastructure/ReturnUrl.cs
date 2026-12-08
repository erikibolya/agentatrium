namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Returns a local redirect target or the fallback. Absolute URLs, protocol-relative URLs,
/// backslash tricks, control characters and the auth pages themselves are rejected.
/// </summary>
public static class ReturnUrl
{
    private const int MaxLength = 2048;

    public static string Normalize(string? value, string fallback = "/")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var candidate = value.Trim();
        if (candidate.Length > MaxLength)
        {
            return fallback;
        }

        if (!candidate.StartsWith('/')
            || candidate.StartsWith("//", StringComparison.Ordinal)
            || candidate.StartsWith("/\\", StringComparison.Ordinal)
            || candidate.Contains('\\')
            || candidate.Any(char.IsControl))
        {
            return fallback;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out _))
        {
            return fallback;
        }

        if (candidate.StartsWith("/login", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("/register", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        return candidate;
    }
}
