using System.Reflection;
using AgentAtrium.Core;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// The build identity a worker reports on every heartbeat. The commit is the source-revision tail
/// of the assembly's informational version, so the board can prove which build a worker is running
/// instead of guessing from a version number alone.
/// </summary>
public static class WorkerBuildInfo
{
    private static readonly Assembly WorkerAssembly = typeof(WorkerBuildInfo).Assembly;

    public static string? AppVersion => BuildStamp.Version(WorkerAssembly);

    public static string? BuildCommit => BuildStamp.Commit(WorkerAssembly);

    /// <summary>
    /// Returns the source-revision tail of an informational version, or null. Only the text after
    /// <c>+</c> is a commit; a plain version like <c>1.0.0</c> is not evidence of a build commit and
    /// must not be shown as one.
    /// </summary>
    public static string? ParseCommit(string? informationalVersion) =>
        BuildStamp.ParseCommit(informationalVersion);
}
