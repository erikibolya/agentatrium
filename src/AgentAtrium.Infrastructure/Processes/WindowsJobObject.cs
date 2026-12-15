using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentAtrium.Infrastructure.Processes;

/// <summary>
/// Windows containment through a Job Object. The shell is assigned to a private job immediately
/// after it is created; every descendant it starts afterwards inherits the job. Terminating the
/// job therefore reaches children that outlived the shell. With
/// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> the OS also kills the tree if the runner process
/// dies without cleaning up.
/// </summary>
internal sealed class WindowsJobObject : ProcessContainment
{
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    private SafeJobHandle? _job;

    private WindowsJobObject(Process process, SafeJobHandle job)
        : base(process)
    {
        _job = job;
    }

    /// <summary>
    /// Creates the job and assigns the started shell. Returns null when the OS refuses nested
    /// jobs, the process already exited, or the job cannot be configured; the caller then falls
    /// back to <c>Process.Kill(entireProcessTree: true)</c>.
    /// </summary>
    /// <remarks>
    /// The assignment happens after <see cref="Process.Start"/> returns, because
    /// <see cref="ProcessStartInfo"/> has no suspended-start option. The guarantee covers every
    /// descendant created after the assignment. A descendant created in the window between the
    /// shell's <c>CreateProcess</c> and this assignment is not covered; cmd.exe has not run any
    /// part of the command line yet when the assignment completes in practice, but this is a
    /// best-effort bound, not a proof.
    /// </remarks>
    public static WindowsJobObject? TryCreate(Process process, bool killBackgroundChildrenOnExit) =>
        TryPrepare(killBackgroundChildrenOnExit)?.TryAssign(process);

    /// <summary>
    /// Creates and configures the job before the shell process exists, so only the single
    /// assignment call remains between <see cref="Process.Start"/> and job membership. This
    /// shrinks the documented pre-assignment race to the shortest window the Process API allows.
    /// </summary>
    public static Prepared? TryPrepare(bool killBackgroundChildrenOnExit)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        SafeJobHandle? job = null;
        try
        {
            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            if (killBackgroundChildrenOnExit)
            {
                var information = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose
                    }
                };

                if (!SetInformationJobObject(
                        job,
                        JobObjectExtendedLimitInformationClass,
                        ref information,
                        (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                {
                    job.Dispose();
                    return null;
                }
            }

            return new Prepared(job);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            job?.Dispose();
            return null;
        }
    }

    internal sealed class Prepared : IDisposable
    {
        private SafeJobHandle? _job;

        internal Prepared(SafeJobHandle job)
        {
            _job = job;
        }

        public WindowsJobObject? TryAssign(Process process)
        {
            var job = Interlocked.Exchange(ref _job, null);
            if (job is null)
            {
                return null;
            }

            try
            {
                if (AssignProcessToJobObject(job, process.Handle))
                {
                    return new WindowsJobObject(process, job);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
            {
                // Fall through to dispose and let the caller use the live-tree fallback.
            }

            job.Dispose();
            return null;
        }

        public void Dispose()
        {
            var job = Interlocked.Exchange(ref _job, null);
            job?.Dispose();
        }
    }

    public override void Kill()
    {
        var job = Interlocked.Exchange(ref _job, null);
        if (job is null)
        {
            return;
        }

        try
        {
            if (!TerminateJobObject(job, 1))
            {
                // The job had no processes left, or the handle was already terminating.
                KillLiveTree();
            }
        }
        finally
        {
            job.Dispose();
        }
    }

    public override void OnShellExited(bool killBackgroundChildren)
    {
        if (killBackgroundChildren)
        {
            Kill();
            return;
        }

        // Opted out: leave the job open until the run is disposed. Keeping the handle lets a
        // cancellation that arrives during the post-exit drain still terminate the descendants;
        // the job was created without KILL_ON_JOB_CLOSE, so disposing the handle later does not
        // kill them either.
    }

    public override void Dispose()
    {
        var job = Interlocked.Exchange(ref _job, null);
        if (job is null)
        {
            return;
        }

        // When KILL_ON_JOB_CLOSE was set, closing the last handle kills the remaining members. That
        // only happens when the run ended without an explicit Kill (for example an unexpected
        // exception), which is exactly when the safety net is wanted. In opt-out mode the limit was
        // never set, so disposing the handle leaves the intentional background child alone.
        job.Dispose();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle job,
        int informationClass,
        ref JobObjectExtendedLimitInformation information,
        uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    internal sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
