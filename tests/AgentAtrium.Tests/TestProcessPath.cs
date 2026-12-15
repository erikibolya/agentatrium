using System.Runtime.CompilerServices;

namespace AgentAtrium.Tests;

/// <summary>
/// A Windows test host can start with a reduced PATH that omits Git, for example when the test
/// process is launched from a POSIX shell. The git-backed fixtures and worktree tests need the
/// real git executable on PATH. When it is missing, add a discovered Git installation directory
/// (including one on a secondary drive) to this process's PATH so the tests do not fail to start
/// git with a Win32Exception.
/// </summary>
internal static class TestProcessPath
{
    [ModuleInitializer]
    internal static void EnsureGitOnPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (HasExecutable(path, "git.exe"))
        {
            return;
        }

        foreach (var directory in CandidateGitDirectories())
        {
            if (!File.Exists(Path.Combine(directory, "git.exe")))
            {
                continue;
            }

            // Both the cmd directory (git.exe) and its sibling bin directory (bash.exe for the
            // deploy script tests) belong on PATH. They share the Git installation root.
            var directories = new List<string> { directory };
            var installRoot = Path.GetDirectoryName(directory);
            if (!string.IsNullOrEmpty(installRoot))
            {
                foreach (var sibling in new[] { "cmd", "bin" })
                {
                    var siblingDirectory = Path.Combine(installRoot, sibling);
                    if (Directory.Exists(siblingDirectory) &&
                        !directories.Contains(siblingDirectory, StringComparer.OrdinalIgnoreCase))
                    {
                        directories.Add(siblingDirectory);
                    }
                }
            }

            var addition = string.Join(Path.PathSeparator, directories);
            Environment.SetEnvironmentVariable(
                "PATH",
                path.Length == 0 ? addition : path + Path.PathSeparator + addition);
            return;
        }
    }

    private static bool HasExecutable(string path, string fileName)
    {
        foreach (var directory in path.Split(
                     Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(directory.Trim('"'), fileName)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // An entry from another OS shell is not a Windows directory; keep looking.
            }
        }

        return false;
    }

    private static IEnumerable<string> CandidateGitDirectories()
    {
        // Git is often installed on a secondary drive (D:\Program Files\Git) as well as the
        // system drive, so probe the standard locations on every ready fixed drive.
        foreach (var drive in DriveInfo.GetDrives())
        {
            var root = drive.RootDirectory.FullName;
            yield return Path.Combine(root, "Program Files", "Git", "cmd");
            yield return Path.Combine(root, "Program Files", "Git", "bin");
            yield return Path.Combine(root, "Program Files (x86)", "Git", "cmd");
            yield return Path.Combine(root, "Program Files (x86)", "Git", "bin");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "Git", "cmd");
            yield return Path.Combine(localAppData, "Programs", "Git", "bin");
        }
    }
}
