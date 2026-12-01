using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Database;

internal static class TestData
{
    public static Project NewProject(string name) => new()
    {
        Name = name,
        RepoPath = "/tmp/agentatrium-tests",
        DefaultBranch = "dev",
        CreatedAt = DateTimeOffset.UtcNow
    };
}
