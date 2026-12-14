using System.Reflection;

namespace AgentAtrium.Core;

/// <summary>
/// Reads the build identity stamped into an assembly by the .NET SDK. The informational version is
/// <c>version+sourceRevision</c> when the project is built from a git checkout, so the source-revision
/// tail is the exact commit a binary was built from. A plain version such as <c>1.0.0</c> is not a
/// commit and must not be shown as one.
/// </summary>
public static class BuildStamp
{
    /// <summary>The three-part assembly version, or null when the assembly has no version.</summary>
    public static string? Version(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return assembly.GetName().Version?.ToString(3);
    }

    /// <summary>The source-revision tail of the assembly informational version, or null.</summary>
    public static string? Commit(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return ParseCommit(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
    }

    /// <summary>
    /// Returns the source-revision tail of an informational version. Only the text after the first
    /// <c>+</c> is a commit; an informational version without one is not build evidence.
    /// </summary>
    public static string? ParseCommit(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return null;
        }

        var value = informationalVersion.Trim();
        var separator = value.IndexOf('+');
        if (separator < 0)
        {
            return null;
        }

        var commit = value[(separator + 1)..].Trim();
        return commit.Length == 0 ? null : commit;
    }
}
