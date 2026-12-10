using AgentAtrium.Web.Services;

namespace AgentAtrium.Tests.Web;

/// <summary>A fixed expected build commit so drift tests do not depend on the test runner's build.</summary>
internal sealed class FixedBuildIdentity(string? commit) : IPlatformBuildIdentity
{
    public string? Commit => commit;

    public string? Version => "1.0.0";
}
