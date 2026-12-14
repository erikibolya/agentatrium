using AgentAtrium.Core;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The build the app itself runs. It is the expected worker build: a worker compiled from the same
/// revision reports the same source-revision commit. A test substitutes this seam so drift can be
/// exercised without depending on the test runner's own build metadata.
/// </summary>
public interface IPlatformBuildIdentity
{
    string? Commit { get; }
    string? Version { get; }
}

/// <summary>Reads the informational version stamped into the Web assembly.</summary>
public sealed class PlatformBuildIdentity : IPlatformBuildIdentity
{
    public static PlatformBuildIdentity Instance { get; } = new();

    private static readonly System.Reflection.Assembly AppAssembly =
        typeof(PlatformBuildIdentity).Assembly;

    public string? Commit => BuildStamp.Commit(AppAssembly);

    public string? Version => BuildStamp.Version(AppAssembly);
}
