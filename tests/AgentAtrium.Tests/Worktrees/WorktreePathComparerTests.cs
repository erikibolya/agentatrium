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
    public void AreEquivalent_MixedCaseTempProjectRoot_MatchesOnlyEquivalentPath()
    {
        var tempRoot = Path.GetTempPath();
        var mixedCaseTempRoot = ToggleAsciiCase(tempRoot);
        Assert.NotEqual(tempRoot, mixedCaseTempRoot, StringComparer.Ordinal);

        var project = Path.Combine(tempRoot, "agentatrium-fixtures", "MixedCaseProject");
        var equivalent = Path.Combine(mixedCaseTempRoot, "agentatrium-fixtures", "MixedCaseProject");
        var distinct = Path.Combine(mixedCaseTempRoot, "agentatrium-fixtures", "DistinctProject");

        // Git canonicalizes an existing Windows directory to its on-disk casing while the test
        // path can keep the mixed-case TEMP root. Equivalent paths match on Windows (ordinal
        // elsewhere), and a different path never matches.
        Assert.Equal(
            OperatingSystem.IsWindows(),
            WorktreePathComparer.AreEquivalent(project, equivalent));
        Assert.False(WorktreePathComparer.AreEquivalent(project, distinct));
    }

    [Fact]
    public void AreEquivalent_DifferentPaths_ReturnsFalse()
    {
        var root = Path.GetTempPath();

        Assert.False(WorktreePathComparer.AreEquivalent(
            Path.Combine(root, "agentatrium", "one"),
            Path.Combine(root, "agentatrium", "two")));
    }

    private static string ToggleAsciiCase(string path)
    {
        var characters = path.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            var character = characters[index];
            if (!char.IsLetter(character))
            {
                continue;
            }

            characters[index] = char.IsUpper(character)
                ? char.ToLowerInvariant(character)
                : char.ToUpperInvariant(character);
        }

        return new string(characters);
    }
}
