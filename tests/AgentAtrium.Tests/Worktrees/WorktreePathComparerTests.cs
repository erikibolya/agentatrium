using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Tests.Worktrees;

public sealed class WorktreePathComparerTests
{
    [Fact]
    public void AreEquivalent_NormalizesMixedSeparatorsAndTrailingSeparators()
    {
        var path = Path.Combine(Path.GetTempPath(), "agentatrium", "worktree");
        var mixed = path
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace('/', '\\') + Path.DirectorySeparatorChar;

        Assert.True(WorktreePathComparer.AreEquivalent(path, mixed));
    }

    [Fact]
    public void AreEquivalent_OnWindows_IgnoresCase()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), "agentatrium", "worktree");
        Assert.True(WorktreePathComparer.AreEquivalent(path, path.ToUpperInvariant()));
    }

    [Fact]
    public void AreEquivalent_DifferentPaths_ReturnsFalse()
    {
        var root = Path.GetTempPath();

        Assert.False(WorktreePathComparer.AreEquivalent(
            Path.Combine(root, "agentatrium", "one"),
            Path.Combine(root, "agentatrium", "two")));
    }
}
