using System.Globalization;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// A cheap snapshot of the machine that hosts a worker. It is intentionally a measurement, not a
/// benchmark: cores, memory, an optional GPU report and the OS/architecture. A missing value means
/// "not detectable" and is never replaced by a guess on the server. The GPU is reported for
/// diagnostics and future local-inference adapters; API-model sessions are CPU/RAM bound and the
/// scheduling formula does not use it.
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
/// operator override when one is configured, otherwise the recommendation. An override can only
/// lower the recommendation: the hardware ceiling is never raised by an operator setting.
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

    /// <summary>True when the operator asked for more sessions than the hardware recommends.</summary>
    public bool OverrideExceedsRecommendation =>
        OverrideSessions is { } requested && requested > RecommendedSessions;
}

/// <summary>
/// Derives a conservative number of OpenCode sessions a worker can serve. The model runs through
/// an API, so a session is mostly waiting on the provider; the local work is event handling, file
/// edits and bounded git/build/test commands. The worker serializes the heavy command lanes
/// (`GitConcurrency = 1`, `CommandRunConcurrency = 1`), so sessions do not each need a dedicated
/// core or several GiB of RAM. The formula keeps a one-core and 4 GiB reserve for the OS, worker
/// and verify spikes, allows two sessions per remaining physical core, budgets 1 GiB per session,
/// and never exceeds a hard ceiling. A GPU does not constrain API-model sessions.
/// </summary>
/// <remarks>
/// <para>
/// <c>physical = profile.PhysicalCores ?? ceil(LogicalCores / 2)</c>. When the platform cannot
/// distinguish SMT siblings, assuming two logical processors per physical core is the conservative
/// choice (a non-SMT machine is then under-provisioned, never oversubscribed).
/// </para>
/// <para>
/// <c>cpuSlots = max(1, (physical - ReserveCores) * SessionsPerPhysicalCore)</c>. Two API sessions
/// per remaining physical core is deliberately not 1:1: a session waits on the remote provider
/// while the worker's git/verify lanes run one heavy command at a time. <c>ramSource =
/// AvailableRamBytes ?? TotalRamBytes</c>; <c>ramSlots = max(1, (ramSource - RamReserveBytes) /
/// RamPerSessionBytes)</c> when the memory is known, otherwise 1. The GPU is deliberately absent:
/// API-model sessions are not VRAM-bound, and a local-inference worker will need its own adapter
/// and formula rather than this shared default.
/// </para>
/// <para>
/// <c>recommended = clamp(min(cpuSlots, ramSlots), 1, HardCeiling)</c>. An operator
/// override can only lower the effective value: <c>effective = min(override, recommended)</c>.
/// Both values are shown in the UI so nothing changes silently, and a stored legacy override above
/// the recommendation is clamped rather than allowed to widen the machine.
/// </para>
/// <para>
/// <b>Why these reserves:</b> one physical core and 4 GiB are kept for the OS, the worker and the
/// serialized verify/build lane. The 2x per-core allowance is safe because the worker's
/// `GitConcurrency` and `CommandRunConcurrency` are one; if those lanes are ever widened, this
/// formula must be revisited. The 12-session ceiling keeps a large machine from being
/// oversubscribed; a slow provider merely holds its slot longer. Observed saturation is not hidden:
/// the supervisor reports "waiting for worker lane" when a worker's cap is full, the worker page
/// shows the cap, the boost dialog shows how many agents already share it, and the operator can
/// lower the override. If builds start starving the machine, lower the override or the worker's
/// OpenCode lane count.
/// Available RAM is read at probe time, so a machine already under memory pressure recommends fewer
/// sessions. This is deliberately
/// conservative: the cost of under-provisioning is slower throughput, the cost of oversubscribing is
/// a createSession storm and timeouts.
/// </para>
/// <para>
/// A worker that has never reported a profile has no measured hardware. It is treated as the
/// conservative <see cref="DefaultWithoutProfile"/> cap everywhere (page, cluster pool and claim
/// predicate), never as unlimited. That keeps the displayed effective value identical to the value
/// the scheduler enforces.
/// </para>
/// </remarks>
public static class WorkerHardwareCapacity
{
    /// <summary>The lowest effective capacity; a worker can always run one session.</summary>
    public const int MinimumSessions = 1;

    /// <summary>The recommendation is never above this, regardless of a huge machine.</summary>
    public const int HardCeiling = 12;

    /// <summary>
    /// The absolute input bound for an operator override before the recommendation is known. The
    /// effective value is still clamped to the recommendation; an override can only lower a cap.
    /// </summary>
    public const int MaxOverrideSessions = 64;

    /// <summary>One physical core is left for the OS, the worker process and the serialized verify lane.</summary>
    public const int ReserveCores = 1;

    /// <summary>Memory kept for the OS, git and verify before any model sessions are counted.</summary>
    public const long RamReserveBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// API sessions are mostly waiting on the provider; 1 GiB covers the OpenCode client, the
    /// shell/editor and the event stream. The 4 GiB reserve absorbs a verify/build spike because
    /// the command lanes are serialized.
    /// </summary>
    public const long RamPerSessionBytes = 1L * 1024 * 1024 * 1024;

    /// <summary>
    /// API sessions are not 1:1 with physical cores; the provider wait leaves the core mostly idle.
    /// Two sessions per remaining physical core, with the serialized git/verify lanes, is the
    /// conservative default. Revisit this if `GitConcurrency` or `CommandRunConcurrency` grows.
    /// </summary>
    public const int SessionsPerPhysicalCore = 2;

    /// <summary>
    /// Recommendation used by a worker that has not reported hardware yet. It is enforced, not only
    /// displayed: the cluster pool and the claim predicate use the same fallback.
    /// </summary>
    public const int DefaultWithoutProfile = 2;

    /// <summary>
    /// The effective cap for a persisted worker, using the conservative fallback when it has not
    /// reported hardware. This is the one helper the page, the cluster pool and the boost service
    /// share so a displayed value always matches enforcement.
    /// </summary>
    public static int EffectiveOrDefault(int? effectiveSessions, int? recommendedSessions) =>
        Math.Max(
            MinimumSessions,
            effectiveSessions is > 0
                ? effectiveSessions.Value
                : recommendedSessions is > 0
                    ? recommendedSessions.Value
                    : DefaultWithoutProfile);

    public static HardwareCapacityRecommendation Recommend(
        WorkerHardwareProfile? profile,
        int? overrideSessions = null)
    {
        var recommended = profile is null
            ? DefaultWithoutProfile
            : ComputeRecommended(profile);

        // An operator override is a maximum, never a way to widen the hardware ceiling. A legacy
        // stored value above the recommendation is clamped here instead of oversubscribing.
        var requested = overrideSessions is > 0
            ? Math.Min(overrideSessions.Value, MaxOverrideSessions)
            : (int?)null;
        var effective = requested is { } value
            ? Math.Min(value, recommended)
            : recommended;

        var formula = profile is null
            ? $"No hardware profile reported; the conservative default of {DefaultWithoutProfile} sessions is enforced."
            : Describe(profile, recommended);

        return new HardwareCapacityRecommendation(
            recommended,
            Math.Max(MinimumSessions, effective),
            requested,
            formula);
    }

    private static int ComputeRecommended(WorkerHardwareProfile profile)
    {
        var logical = Math.Max(1, profile.LogicalCores);
        var physical = profile.PhysicalCores is > 0
            ? profile.PhysicalCores.Value
            : (int)Math.Ceiling(logical / 2d);

        var cpuSlots = Math.Max(
            MinimumSessions,
            (physical - ReserveCores) * SessionsPerPhysicalCore);

        var ramSource = profile.AvailableRamBytes is > 0
            ? profile.AvailableRamBytes.Value
            : profile.TotalRamBytes;
        var ramSlots = ramSource > 0
            ? Math.Max(MinimumSessions, (int)((ramSource - RamReserveBytes) / RamPerSessionBytes))
            : MinimumSessions;

        return Math.Clamp(
            Math.Min(cpuSlots, ramSlots),
            MinimumSessions,
            HardCeiling);
    }

    private static string Describe(WorkerHardwareProfile profile, int recommended)
    {
        var logical = Math.Max(1, profile.LogicalCores);
        var physical = profile.PhysicalCores is > 0
            ? profile.PhysicalCores.Value
            : (int)Math.Ceiling(logical / 2d);
        var cpuSlots = Math.Max(
            MinimumSessions,
            (physical - ReserveCores) * SessionsPerPhysicalCore);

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
                "min(cpu {0} = ({1} physical - {2} reserve) x {3} sessions/core, ram {4} = {5} - {6} reserve / {7} per session",
                cpuSlots,
                physical,
                ReserveCores,
                SessionsPerPhysicalCore,
                ramSlots,
                FormatBytes(ramSource),
                FormatBytes(RamReserveBytes),
                FormatBytes(RamPerSessionBytes))
        };

        parts.Add(string.Format(CultureInfo.InvariantCulture, "ceiling {0})", HardCeiling));
        return string.Join(", ", parts) +
            $"; recommended {recommended}. GPU is informational; API-model sessions are CPU/RAM bound.";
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
