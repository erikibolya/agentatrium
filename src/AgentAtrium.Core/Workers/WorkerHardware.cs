using System.Globalization;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// A cheap snapshot of the machine that hosts a worker. It is intentionally a measurement, not a
/// benchmark: cores, memory, an optional GPU report and the OS/architecture. A missing value means
/// "not detectable" and is never replaced by a guess on the server.
/// </summary>
/// <param name="LogicalCores">Cores reported by the runtime/OS, including SMT siblings.</param>
/// <param name="PhysicalCores">Physical cores when the platform exposes them; otherwise null.</param>
/// <param name="TotalRamBytes">Physical memory visible to the worker process, or 0 when unknown.</param>
/// <param name="AvailableRamBytes">Free memory at probe time, or null when the platform cannot say.</param>
/// <param name="GpuName">The GPU adapter name when a vendor tool reports one; never invented.</param>
/// <param name="GpuVramBytes">The adapter's dedicated memory when reported; otherwise null.</param>
/// <param name="OperatingSystem">Human-readable OS description.</param>
/// <param name="Architecture">Process/OS architecture (for example X64 or Arm64).</param>
/// <param name="CapturedAt">When the probe ran.</param>
public sealed record WorkerHardwareProfile(
    int LogicalCores,
    int? PhysicalCores,
    long TotalRamBytes,
    long? AvailableRamBytes,
    string? GpuName,
    long? GpuVramBytes,
    string OperatingSystem,
    string Architecture,
    DateTimeOffset CapturedAt)
{
    /// <summary>True only when a GPU adapter and its memory were both reported by the host tool.</summary>
    public bool GpuDetected =>
        !string.IsNullOrWhiteSpace(GpuName) && GpuVramBytes is > 0;
}

/// <summary>
/// The conservative session recommendation for one worker and the effective value the scheduler
/// uses. The recommendation is derived from the hardware profile; the effective value is the
/// operator override when one is configured, otherwise the recommendation.
/// </summary>
/// <param name="RecommendedSessions">The formula's result, clamped to the platform ceiling.</param>
/// <param name="EffectiveSessions">What the supervisor is allowed to schedule on this worker.</param>
/// <param name="OverrideSessions">The operator's configured maximum, when present.</param>
/// <param name="Formula">A short human-readable explanation of the inputs and the bound.</param>
public sealed record HardwareCapacityRecommendation(
    int RecommendedSessions,
    int EffectiveSessions,
    int? OverrideSessions,
    string Formula)
{
    public bool UsesOverride => OverrideSessions is > 0;
}

/// <summary>
/// Derives a conservative number of OpenCode sessions a worker can serve. CPU and RAM are not a
/// perfect predictor of model latency, so the formula keeps a reserve for the OS, the worker, the
/// OpenCode process and the git/verify lanes, and it never exceeds a hard ceiling. A GPU only ever
/// lowers the result: it is included only when the host actually reported one.
/// </summary>
/// <remarks>
/// <para>
/// <c>physical = profile.PhysicalCores ?? ceil(LogicalCores / 2)</c>. When the platform cannot
/// distinguish SMT siblings, assuming two logical processors per physical core is the conservative
/// choice (a non-SMT machine is then under-provisioned, never oversubscribed).
/// </para>
/// <para>
/// <c>cpuSlots = max(1, physical - ReserveCores)</c>.
/// <c>ramSource = AvailableRamBytes ?? TotalRamBytes</c>;
/// <c>ramSlots = max(1, (ramSource - RamReserveBytes) / RamPerSessionBytes)</c> when the memory is
/// known, otherwise 1. When a GPU is detected, <c>gpuSlots = max(1, GpuVramBytes / GpuVramPerSessionBytes)</c>;
/// otherwise it does not constrain the result.
/// </para>
/// <para>
/// <c>recommended = clamp(min(cpuSlots, ramSlots, gpuSlots), 1, HardCeiling)</c>. An operator
/// override, when set, becomes the effective value as-is (the operator is explicitly choosing a
/// lower or higher safe limit); both values are shown in the UI so nothing changes silently.
/// </para>
/// </remarks>
public static class WorkerHardwareCapacity
{
    /// <summary>The lowest effective capacity; a worker can always run one session.</summary>
    public const int MinimumSessions = 1;

    /// <summary>The recommendation is never above this, regardless of a huge machine.</summary>
    public const int HardCeiling = 12;

    /// <summary>The absolute accepted operator override; above the recommendation is allowed but explicit.</summary>
    public const int MaxOverrideSessions = 64;

    /// <summary>One physical core is left for the OS, the worker process and the verify lane.</summary>
    public const int ReserveCores = 2;

    /// <summary>Memory kept for the OS, git and verify before any model sessions are counted.</summary>
    public const long RamReserveBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>Memory budgeted for one OpenCode/model session.</summary>
    public const long RamPerSessionBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>VRAM budgeted for one session when a GPU is actually reported.</summary>
    public const long GpuVramPerSessionBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>Recommendation used by an old worker that has not reported hardware yet.</summary>
    public const int DefaultWithoutProfile = 2;

    public static HardwareCapacityRecommendation Recommend(
        WorkerHardwareProfile? profile,
        int? overrideSessions = null)
    {
        var recommended = profile is null
            ? DefaultWithoutProfile
            : ComputeRecommended(profile);

        var effective = overrideSessions is > 0
            ? Math.Min(overrideSessions.Value, MaxOverrideSessions)
            : recommended;

        var formula = profile is null
            ? $"No hardware profile reported; a conservative default of {DefaultWithoutProfile} sessions is used."
            : Describe(profile, recommended);

        return new HardwareCapacityRecommendation(
            recommended,
            Math.Max(MinimumSessions, effective),
            overrideSessions is > 0 ? Math.Min(overrideSessions.Value, MaxOverrideSessions) : null,
            formula);
    }

    private static int ComputeRecommended(WorkerHardwareProfile profile)
    {
        var logical = Math.Max(1, profile.LogicalCores);
        var physical = profile.PhysicalCores is > 0
            ? profile.PhysicalCores.Value
            : (int)Math.Ceiling(logical / 2d);

        var cpuSlots = Math.Max(MinimumSessions, physical - ReserveCores);

        var ramSource = profile.AvailableRamBytes is > 0
            ? profile.AvailableRamBytes.Value
            : profile.TotalRamBytes;
        var ramSlots = ramSource > 0
            ? Math.Max(MinimumSessions, (int)((ramSource - RamReserveBytes) / RamPerSessionBytes))
            : MinimumSessions;

        var gpuSlots = profile.GpuDetected && profile.GpuVramBytes is { } vram
            ? Math.Max(MinimumSessions, (int)(vram / GpuVramPerSessionBytes))
            : int.MaxValue;

        return Math.Clamp(
            Math.Min(Math.Min(cpuSlots, ramSlots), gpuSlots),
            MinimumSessions,
            HardCeiling);
    }

    private static string Describe(WorkerHardwareProfile profile, int recommended)
    {
        var logical = Math.Max(1, profile.LogicalCores);
        var physical = profile.PhysicalCores is > 0
            ? profile.PhysicalCores.Value
            : (int)Math.Ceiling(logical / 2d);
        var cpuSlots = Math.Max(MinimumSessions, physical - ReserveCores);

        var ramSource = profile.AvailableRamBytes is > 0
            ? profile.AvailableRamBytes.Value
            : profile.TotalRamBytes;
        var ramSlots = ramSource > 0
            ? Math.Max(MinimumSessions, (int)((ramSource - RamReserveBytes) / RamPerSessionBytes))
            : MinimumSessions;

        var parts = new List<string>
        {
            string.Format(
                CultureInfo.InvariantCulture,
                "min(cpu {0} = {1} physical - {2} reserve, ram {3} = {4} - {5} reserve / {6} per session",
                cpuSlots,
                physical,
                ReserveCores,
                ramSlots,
                FormatBytes(ramSource),
                FormatBytes(RamReserveBytes),
                FormatBytes(RamPerSessionBytes))
        };

        if (profile.GpuDetected && profile.GpuVramBytes is { } vram)
        {
            var gpuSlots = Math.Max(MinimumSessions, (int)(vram / GpuVramPerSessionBytes));
            parts.Add(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "gpu {0} = {1} / {2}",
                    gpuSlots,
                    FormatBytes(vram),
                    FormatBytes(GpuVramPerSessionBytes)));
        }

        parts.Add(string.Format(CultureInfo.InvariantCulture, "ceiling {0})", HardCeiling));
        return string.Join(", ", parts) + $"; recommended {recommended}.";
    }

    /// <summary>Stable, compact size text for status lines and the worker page.</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "unknown";
        }

        const double gib = 1024d * 1024d * 1024d;
        const double mib = 1024d * 1024d;
        return bytes >= gib
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} GiB", bytes / gib)
            : string.Format(CultureInfo.InvariantCulture, "{0:0} MiB", bytes / mib);
    }
}
