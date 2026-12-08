using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// A cheap, bounded hardware probe for one worker. It reads counters the OS already maintains and
/// only shells out to a vendor GPU query with a short timeout. It never runs a benchmark and never
/// guesses a GPU the host does not report.
/// </summary>
public static class WorkerHardwareProbe
{
    /// <summary>How long the optional vendor GPU query may take before it is killed.</summary>
    public static readonly TimeSpan GpuQueryTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Captures a profile on the current thread; the GPU query is still time-bounded.</summary>
    public static WorkerHardwareProfile Probe(TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        var logical = Math.Max(1, Environment.ProcessorCount);
        var physical = TryPhysicalCores(logical);
        var totalRam = TryTotalRam();
        var availableRam = TryAvailableRam(totalRam);
        var (gpuName, gpuVram) = TryGpu();

        return new WorkerHardwareProfile(
            logical,
            physical,
            totalRam,
            availableRam,
            gpuName,
            gpuVram,
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            clock.GetUtcNow());
    }

    /// <summary>Runs <see cref="Probe"/> off the caller's thread so a heartbeat is never blocked.</summary>
    public static Task<WorkerHardwareProfile> ProbeAsync(
        TimeProvider? time = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Probe(time), cancellationToken);

    private static int? TryPhysicalCores(int logical)
    {
        if (OperatingSystem.IsWindows())
        {
            return TryWindowsPhysicalCores(logical);
        }

        if (OperatingSystem.IsLinux())
        {
            return TryLinuxPhysicalCores(logical);
        }

        // Other platforms do not expose a cheap physical-core counter here; the planner then
        // assumes two logical processors per physical core (conservative).
        return null;
    }

    /// <summary>
    /// Windows exposes one <c>RelationProcessorCore</c> record per physical core through
    /// <c>GetLogicalProcessorInformationEx</c>. It is a single kernel32 call, unlike WMI, so it is
    /// safe on the heartbeat path and does not require a separate process.
    /// </summary>
    private static int? TryWindowsPhysicalCores(int logical)
    {
        try
        {
            uint length = 0;
            // The first call is expected to fail with ERROR_INSUFFICIENT_BUFFER and report the
            // required size. A zero length means the API is unavailable, not that there are no cores.
            _ = GetLogicalProcessorInformationEx(
                RelationProcessorCore,
                IntPtr.Zero,
                ref length);
            if (length == 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
                {
                    return null;
                }

                var count = 0;
                var offset = 0;
                while (offset + 8 <= length)
                {
                    var relationship = Marshal.ReadInt32(buffer, offset);
                    var size = Marshal.ReadInt32(buffer, offset + 4);
                    if (size <= 0 || offset + size > length)
                    {
                        break;
                    }

                    if (relationship == RelationProcessorCore)
                    {
                        count++;
                    }

                    offset += size;
                }

                return count > 0 ? Math.Min(count, logical) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int? TryLinuxPhysicalCores(int logical)
    {
        try
        {
            if (!File.Exists("/proc/cpuinfo"))
            {
                return null;
            }

            var cores = new Dictionary<string, int>(StringComparer.Ordinal);
            string? physicalId = null;
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("physical id", StringComparison.OrdinalIgnoreCase))
                {
                    physicalId = ValueAfterColon(line);
                }
                else if (line.StartsWith("cpu cores", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(ValueAfterColon(line), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) &&
                         count > 0 &&
                         physicalId is not null)
                {
                    cores[physicalId] = count;
                }
            }

            if (cores.Count == 0)
            {
                return null;
            }

            var total = cores.Values.Sum();
            return total > 0 ? Math.Min(total, logical) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long TryTotalRam()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            if (info.TotalAvailableMemoryBytes > 0)
            {
                return info.TotalAvailableMemoryBytes;
            }
        }
        catch (Exception)
        {
            // Fall through to the OS probe.
        }

        if (OperatingSystem.IsWindows())
        {
            return TryWindowsMemory()?.TotalPhys ?? 0;
        }

        return TryLinuxMemInfo()?.Total ?? 0;
    }

    private static long? TryAvailableRam(long totalRam)
    {
        if (OperatingSystem.IsWindows())
        {
            var memory = TryWindowsMemory();
            return memory?.AvailPhys is > 0 ? memory.Value.AvailPhys : null;
        }

        if (OperatingSystem.IsLinux())
        {
            var info = TryLinuxMemInfo();
            if (info is { } mem)
            {
                return mem.Available is > 0 ? mem.Available : mem.Free;
            }
        }

        // A conservative chunk of the total is better than pretending the machine is empty.
        return totalRam > 0 ? totalRam / 2 : null;
    }

    private static LinuxMemInfo? TryLinuxMemInfo()
    {
        try
        {
            if (!File.Exists("/proc/meminfo"))
            {
                return null;
            }

            long total = 0;
            long available = 0;
            long free = 0;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    total = KiloBytes(line);
                }
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                {
                    available = KiloBytes(line);
                }
                else if (line.StartsWith("MemFree:", StringComparison.Ordinal))
                {
                    free = KiloBytes(line);
                }
            }

            return total > 0 ? new LinuxMemInfo(total, available, free) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long KiloBytes(string line)
    {
        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var index = 1; index < parts.Length; index++)
        {
            if (long.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value * 1024;
            }
        }

        return 0;
    }

    private static WindowsMemory? TryWindowsMemory()
    {
        try
        {
            var status = new MemoryStatusEx();
            if (!GlobalMemoryStatusEx(status))
            {
                return null;
            }

            return new WindowsMemory((long)status.ullTotalPhys, (long)status.ullAvailPhys);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Detects an NVIDIA adapter through <c>nvidia-smi</c> when the tool is on PATH. Any other
    /// vendor or a missing tool leaves both values null; the recommendation then ignores the GPU
    /// instead of pretending the machine has one.
    /// </summary>
    private static (string? Name, long? VramBytes) TryGpu()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = OperatingSystem.IsWindows() ? "nvidia-smi.exe" : "nvidia-smi",
                    Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (!process.Start())
            {
                return (null, null);
            }

            if (!process.WaitForExit((int)GpuQueryTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // The probe is best effort.
                }

                return (null, null);
            }

            if (process.ExitCode != 0)
            {
                return (null, null);
            }

            var line = process.StandardOutput
                .ReadToEnd()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(line))
            {
                return (null, null);
            }

            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            var name = parts.Length > 0 ? parts[0] : null;
            long? vram = null;
            if (parts.Length > 1 &&
                long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mib) &&
                mib > 0)
            {
                vram = mib * 1024 * 1024;
            }

            return (string.IsNullOrWhiteSpace(name) ? null : name, vram);
        }
        catch (Exception)
        {
            // A missing executable or a permission failure is not an error for the worker.
            return (null, null);
        }
    }

    private static string? ValueAfterColon(string line)
    {
        var index = line.IndexOf(':');
        return index >= 0 ? line[(index + 1)..].Trim() : null;
    }

    /// <summary><c>LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore</c> from winnt.h.</summary>
    private const int RelationProcessorCore = 0;

    private readonly record struct LinuxMemInfo(long Total, long Available, long Free);

    private readonly record struct WindowsMemory(long TotalPhys, long AvailPhys);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatusEx
    {
        public uint dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>();
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);
}
