namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Compares the worktree paths reported by git and OpenCode. Both sides are made absolute and
/// separator-normalized so <c>/</c> and <c>\</c> describe the same path on Windows; trailing
/// separators are ignored. The comparison is case-insensitive only on Windows.
/// </summary>
public static class WorktreePathComparer
{
    public static bool AreEquivalent(string? left, string? right)
    {
        var normalizedLeft = Normalize(left);
        var normalizedRight = Normalize(right);

        if (normalizedLeft is null || normalizedRight is null)
        {
            return false;
        }

        return string.Equals(
            normalizedLeft,
            normalizedRight,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    /// <summary>Returns an absolute path with platform separators and no trailing separator.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path
            .Trim()
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        try
        {
            normalized = Path.GetFullPath(normalized);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }

        return Path.TrimEndingDirectorySeparator(normalized);
    }
}
