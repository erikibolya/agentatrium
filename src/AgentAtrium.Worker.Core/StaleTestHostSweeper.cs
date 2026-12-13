using System.ComponentModel;
using System.Diagnostics;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// Terminates test hosts that outlived an agent session and still hold a run worktree's build
/// output. The OpenCode shell runs outside the worker's process containment, so an interrupted
/// <c>dotnet test</c> can leave <c>testhost</c> running; the next verify build then cannot copy
/// its DLLs and fails with MSB3026/MSB3027 ("the file is being used by another process",
/// locked by <c>testhost</c>).
/// </summary>
/// <remarks>
/// Selection is restricted to processes named <c>testhost</c>/<c>testhost.x86</c> whose executable
/// lives inside the given worktree. The shared project checkout and other worktrees are never
/// touched, and killing the test host releases the DLL locks the verify build needs.
/// </remarks>
public static class StaleTestHostSweeper
{
    private static readonly string[] TestHostNames = ["testhost", "testhost.x86"];

    /// <summary>
    /// One process row used by the pure selection. <paramref name="CommandLine"/> is optional and
    /// lets a test (or a platform that can read it) match a host whose command line points into the
    /// worktree even when its executable lives elsewhere. The runtime sweep falls back to the
    /// executable path, which is the reliable signal on Windows.
    /// </summary>
    public readonly record struct ProcessSnapshot(
        int ProcessId,
        string ProcessName,
        string? ExecutablePath,
        string? CommandLine = null);

    /// <summary>True for the test-host process names that hold a worktree's test assemblies.</summary>
    public static bool IsTestHostProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        foreach (var name in TestHostNames)
        {
            if (string.Equals(name, processName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="executablePath"/> is inside <paramref name="worktreeRoot"/>.</summary>
    public static bool IsUnderRoot(string? executablePath, string worktreeRoot)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(worktreeRoot))
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(worktreeRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var path = Path.GetFullPath(executablePath);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the command line contains a path inside <paramref name="worktreeRoot"/>. The root
    /// must end at a directory boundary, so <c>C:\wt-other</c> never matches <c>C:\wt</c>.
    /// </summary>
    public static bool CommandLineMentionsRoot(string? commandLine, string worktreeRoot)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(worktreeRoot))
        {
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(worktreeRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var slashRoot = root.Replace('\\', '/');
        return commandLine.Contains(root + Path.DirectorySeparatorChar, comparison) ||
               commandLine.Contains(root + Path.AltDirectorySeparatorChar, comparison) ||
               commandLine.Contains(slashRoot + '/', comparison);
    }

    /// <summary>Pure selection of stale test hosts; the runtime sweep and the tests share it.</summary>
    public static IReadOnlyList<int> SelectStaleTestHosts(
        IEnumerable<ProcessSnapshot> processes,
        string worktreeRoot,
        int currentProcessId)
    {
        var selected = new List<int>();
        foreach (var process in processes)
        {
            if (process.ProcessId == currentProcessId)
            {
                continue;
            }

            if (!IsTestHostProcessName(process.ProcessName))
            {
                continue;
            }

            if (!IsUnderRoot(process.ExecutablePath, worktreeRoot) &&
                !CommandLineMentionsRoot(process.CommandLine, worktreeRoot))
            {
                continue;
            }

            selected.Add(process.ProcessId);
        }

        return selected;
    }

    /// <summary>
    /// Kills every stale test host under <paramref name="worktreeRoot"/> and returns the number of
    /// kills. Best effort: a host that exited in between is skipped. No-op outside Windows, where
    /// the lock class was observed.
    /// </summary>
    public static int Sweep(string worktreeRoot)
    {
        if (string.IsNullOrWhiteSpace(worktreeRoot) || !OperatingSystem.IsWindows())
        {
            return 0;
        }

        var snapshots = new List<ProcessSnapshot>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (!IsTestHostProcessName(process.ProcessName))
                {
                    continue;
                }

                string? executable = null;
                try
                {
                    executable = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // A protected or already exiting process has no readable main module.
                }

                snapshots.Add(new ProcessSnapshot(process.Id, process.ProcessName, executable));
            }
        }

        var killed = 0;
        foreach (var processId in SelectStaleTestHosts(snapshots, worktreeRoot, Environment.ProcessId))
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
                killed++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
            {
                // The host exited in between or the OS refused part of the tree kill.
            }
        }

        return killed;
    }
}
