using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>Finds git repositories under a worker's repository root.</summary>
public static class RepoScanner
{
    public const int MaxRepositories = 50;

    public static IReadOnlyList<WorkerRepositoryInfo> Scan(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
        {
            return [];
        }

        var root = Path.GetFullPath(repoRoot);
        var result = new List<WorkerRepositoryInfo>();
        if (IsGitRepository(root))
        {
            result.Add(ToInfo(root, root));
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root)
                         .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (result.Count >= MaxRepositories)
                {
                    break;
                }

                if (IsGitRepository(directory))
                {
                    result.Add(ToInfo(root, directory));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The worker still reports the repositories it could see.
        }

        return result;
    }

    private static bool IsGitRepository(string directory) =>
        Directory.Exists(Path.Combine(directory, ".git")) ||
        File.Exists(Path.Combine(directory, ".git"));

    private static WorkerRepositoryInfo ToInfo(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        var key = relative == "." ? Path.GetFileName(path) : relative;
        var name = Path.GetFileName(path);
        return new WorkerRepositoryInfo(
            string.IsNullOrWhiteSpace(key) ? name : key,
            string.IsNullOrWhiteSpace(name) ? key : name,
            path);
    }
}
