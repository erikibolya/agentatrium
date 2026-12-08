using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The probe is a real OS read, so this test asserts its invariants rather than exact host values:
/// it always produces a usable profile, and a GPU is either fully reported or not reported at all.
/// </summary>
public sealed class WorkerHardwareProbeTests
{
    [Fact]
    public void Probe_ReturnsAConsistentProfileAndNeverAPartialGpu()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var profile = WorkerHardwareProbe.Probe();

        Assert.True(profile.LogicalCores >= 1);
        Assert.False(string.IsNullOrWhiteSpace(profile.OperatingSystem));
        Assert.False(string.IsNullOrWhiteSpace(profile.Architecture));
        Assert.True(profile.CapturedAt >= before);
        Assert.True(profile.CapturedAt <= DateTimeOffset.UtcNow.AddSeconds(1));

        // Windows is the real worker host and must report its physical cores through
        // GetLogicalProcessorInformationEx, not only through the SMT-assumption fallback. Linux
        // reads /proc/cpuinfo. Other platforms may legitimately return null.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.NotNull(profile.PhysicalCores);
            Assert.InRange(profile.PhysicalCores!.Value, 1, profile.LogicalCores);
        }

        if (profile.GpuName is null)
        {
            Assert.Null(profile.GpuVramBytes);
            Assert.False(profile.GpuDetected);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(profile.GpuName));
        }

        // The recommendation is always safe even on a tiny or virtualized machine.
        var recommendation = WorkerHardwareCapacity.Recommend(profile);
        Assert.InRange(
            recommendation.RecommendedSessions,
            WorkerHardwareCapacity.MinimumSessions,
            WorkerHardwareCapacity.HardCeiling);
    }
}
