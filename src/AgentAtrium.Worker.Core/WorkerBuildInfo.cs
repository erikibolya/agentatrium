using System.Reflection;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// The build identity a worker reports on every heartbeat. The commit is the source-revision tail
/// of the assembly's informational version, so the board can prove which build a worker is running
/// instead of guessing from a version number alone.
/// </summary>
public static class WorkerBuildInfo
{
    private static readonly Assembly WorkerAssembly = typeof(WorkerBuildInfo).Assembly;

    public static string? AppVersion =>
        WorkerAssembly.GetName().Version?.ToString(3);

    public static string? BuildCommit => ParseCommit(
        WorkerAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>
    /// Returns the source-revision tail of an informational version, or null. Only the text after
    /// <c>+</c> is a commit; a plain version like <c>1.0.0</c> is not evidence of a build commit and
    /// must not be shown as one.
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
