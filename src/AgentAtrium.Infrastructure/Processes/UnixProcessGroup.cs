using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentAtrium.Infrastructure.Processes;

/// <summary>
/// Unix containment through a dedicated session and process group. The shell is started through
/// <c>setsid</c>, so the shell pid, its session id and its process group id are the same value.
/// Killing <c>-pgid</c> reaches every descendant that stayed in the group, including children
/// that outlived the shell.
/// </summary>
internal sealed class UnixProcessGroup : ProcessContainment
{
    private const int SigKill = 9;
    private const int Esrch = 3;
    private const int XOk = 1;
    private static readonly TimeSpan SessionAttachTimeout = TimeSpan.FromMilliseconds(250);

    private int _killed;

    private UnixProcessGroup(Process process, int processGroupId)
        : base(process)
    {
        ProcessGroupId = processGroupId;
    }

    public int ProcessGroupId { get; }

    /// <summary>
    /// Resolves the <c>setsid</c> binary. A null option auto-detects it on <c>PATH</c> and in the
    /// usual system locations. An empty option disables session containment on purpose. An explicit
    /// path is used only when it is executable; otherwise the runner falls back to a tree kill.
    /// </summary>
    public static string? ResolveSetSid(string? configured)
    {
        if (configured is not null)
        {
            return string.IsNullOrWhiteSpace(configured) || !IsExecutable(configured)
                ? null
                : configured;
        }

        return FindOnPath("setsid")
            ?? FirstExecutable("/usr/bin/setsid", "/bin/setsid", "/usr/local/bin/setsid");
    }

    /// <summary>
    /// Resolves the configured Unix shell to an executable absolute path. The runner validates it
    /// before starting because a shell started through <c>setsid</c> fails inside the wrapper
    /// (exit 127) instead of throwing <c>Win32Exception</c> from <c>Process.Start</c>.
    /// </summary>
    public static string? ResolveShell(string shell)
    {
        if (shell.Contains('/'))
        {
            return IsExecutable(shell) ? shell : null;
        }

        return FindOnPath(shell);
    }

    /// <summary>
    /// Attaches to a shell started through the <c>setsid</c> wrapper. <see cref="Process.Start"/>
    /// returns before the child has executed <c>setsid</c> on Unix, so the session check waits
    /// briefly for the wrapper to become a session leader. <c>setsid</c> only forks when its own
    /// process is already a group leader, which cannot happen for a freshly spawned child; the
    /// exec path keeps the tracked pid as the session id. If the shell exits before the check
    /// observes it, the pid is still used as the group id: the group either has surviving children
    /// to kill or the kill is a harmless <c>ESRCH</c>.
    /// </summary>
    public static async Task<UnixProcessGroup?> TryCreateAsync(Process process, bool startedThroughSetSid)
    {
        if (!startedThroughSetSid || OperatingSystem.IsWindows() || OperatingSystem.IsBrowser())
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (process.HasExited)
                {
                    return new UnixProcessGroup(process, process.Id);
                }

                var pid = process.Id;
                var sessionId = Getsid(pid);
                if (sessionId == pid)
                {
                    return new UnixProcessGroup(process, pid);
                }

                if (sessionId < 0)
                {
                    // The process vanished between HasExited and getsid; do not guess.
                    return null;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }

            if (stopwatch.Elapsed > SessionAttachTimeout)
            {
                // A live shell that is not its own session leader means the configured wrapper did
                // not call setsid. Fall back to the live-tree kill instead of claiming containment.
                return null;
            }

            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    public override void Kill()
    {
        // Idempotent: the group is killed at most once, so a late cancellation cannot signal a
        // recycled process group.
        if (Interlocked.Exchange(ref _killed, 1) != 0)
        {
            return;
        }

        if (KillGroup() != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != Esrch)
            {
                // The group could not be signalled (for example a permission boundary). Fall
                // back to the live tree so a timeout still stops what it can see.
                KillLiveTree();
            }
        }
    }

    public override void OnShellExited(bool killBackgroundChildren)
    {
        if (killBackgroundChildren)
        {
            Kill();
        }
    }

    public override void Dispose()
    {
        // No OS handle to release: the group id disappears with its last member.
    }

    private int KillGroup()
    {
        try
        {
            return kill(-ProcessGroupId, SigKill);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return -1;
        }
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (IsExecutable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? FirstExecutable(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (IsExecutable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsExecutable(string path)
    {
        try
        {
            return Path.IsPathRooted(path) && File.Exists(path) && Access(path, XOk) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "getsid", SetLastError = true)]
    private static extern int Getsid(int pid);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    private static extern int Access(string path, int mode);
}
