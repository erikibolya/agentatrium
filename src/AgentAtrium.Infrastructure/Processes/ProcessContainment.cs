using System.ComponentModel;
using System.Diagnostics;
using AgentAtrium.Core.Processes;

namespace AgentAtrium.Infrastructure.Processes;

/// <summary>
/// OS-level containment for one shell run. A contained shell is killed together with every
/// descendant that stayed inside its session/process group (Unix) or job object (Windows),
/// including children that outlived the shell. When the platform cannot attach containment the
/// runner falls back to <see cref="Process.Kill(bool)"/> on the live tree.
/// </summary>
internal abstract class ProcessContainment : IDisposable
{
    protected ProcessContainment(Process process)
    {
        Process = process;
    }

    protected Process Process { get; }

    /// <summary>Kills the shell and every contained descendant. Idempotent.</summary>
    public abstract void Kill();

    /// <summary>
    /// Called once the shell exited on its own. <paramref name="killBackgroundChildren"/> is
    /// <see cref="CommandRunnerOptions.KillBackgroundChildrenOnExit"/>.
    /// </summary>
    public abstract void OnShellExited(bool killBackgroundChildren);

    public abstract void Dispose();

    /// <summary>
    /// Attaches the platform container to a shell that has just been started. The containment is
    /// attached as close to process creation as the platform allows; on Windows a descendant
    /// created before the job assignment is outside the guarantee.
    /// </summary>
    /// <param name="process">The started shell.</param>
    /// <param name="options">Runner options; <see cref="CommandRunnerOptions.KillBackgroundChildrenOnExit"/> configures the Windows job.</param>
    /// <param name="startedThroughSetSid">True when the shell was launched through the Unix <c>setsid</c> wrapper.</param>
    public static async Task<ProcessContainment> CreateAsync(
        Process process,
        CommandRunnerOptions options,
        bool startedThroughSetSid)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsJobObject.TryCreate(process, options.KillBackgroundChildrenOnExit)
                ?? (ProcessContainment)new LiveTreeContainment(process);
        }

        if (!OperatingSystem.IsBrowser())
        {
            return await UnixProcessGroup.TryCreateAsync(process, startedThroughSetSid).ConfigureAwait(false)
                ?? (ProcessContainment)new LiveTreeContainment(process);
        }

        return new LiveTreeContainment(process);
    }

    /// <summary>Best-effort fallback used when the platform container is unavailable.</summary>
    protected void KillLiveTree()
    {
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // The process exited in between, or the platform refused part of the tree kill.
        }
    }

    private sealed class LiveTreeContainment : ProcessContainment
    {
        public LiveTreeContainment(Process process)
            : base(process)
        {
        }

        public override void Kill() => KillLiveTree();

        public override void OnShellExited(bool killBackgroundChildren)
        {
            // Without an OS container there is no handle on descendants that outlived the shell.
            // This is the pre-M2.7b behaviour: only the live tree can be killed.
        }

        public override void Dispose()
        {
        }
    }
}
