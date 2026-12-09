using AgentAtrium.Core.Workers;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The recommendation formula is pure and conservative: API-model sessions are CPU/RAM bound, the
/// GPU is informational, and the hard ceiling keeps a large machine from being oversubscribed.
/// </summary>
public sealed class WorkerHardwareCapacityTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Fact]
    public void Recommend_UsesTheTighterOfCpuAndRam()
    {
        var profile = Profile(logical: 16, physical: 8, totalRam: 32 * GiB, availableRam: 32 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile);

        // cpu (8 - 1) * 2 = 14; ram (32 - 4) / 1 = 28; the hard ceiling clamps the result to 12.
        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.EffectiveSessions);
        Assert.Contains("ceiling", recommendation.Formula);
    }

    [Fact]
    public void Recommend_IsRamBoundOnAManyCoreSmallMachine()
    {
        var profile = Profile(logical: 32, physical: 16, totalRam: 8 * GiB, availableRam: 8 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile);

        // cpu (16 - 1) * 2 = 30; ram (8 - 4) / 1 = 4; RAM is the bound.
        Assert.Equal(4, recommendation.RecommendedSessions);
    }

    [Fact]
    public void Recommend_AssumesHyperthreadingWhenPhysicalCoresAreUnknown()
    {
        var profile = Profile(logical: 8, physical: null, totalRam: 64 * GiB, availableRam: 64 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile);

        // physical = ceil(8 / 2) = 4; cpu (4 - 1) * 2 = 6; ram is not the bound.
        Assert.Equal(6, recommendation.RecommendedSessions);
    }

    [Fact]
    public void Recommend_IgnoresTheGpuForApiModelSessions()
    {
        var profile = Profile(
            logical: 32,
            physical: 16,
            totalRam: 128 * GiB,
            availableRam: 128 * GiB,
            gpuName: "NVIDIA RTX 4090",
            gpuVram: 8 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile);

        // cpu (16 - 1) * 2 = 30, ram (128 - 4) / 1 = 124, hard ceiling 12. The 8 GiB GPU must not
        // turn a 16-core machine into one session: the model runs through an API, so VRAM is not
        // part of the scheduling capacity.
        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
        Assert.Contains("GPU is informational", recommendation.Formula);
    }

    [Fact]
    public void Recommend_APartialGpuReportDoesNotChangeCapacity()
    {
        var nameOnly = Profile(
            logical: 16,
            physical: 8,
            totalRam: 64 * GiB,
            availableRam: 64 * GiB,
            gpuName: "NVIDIA RTX 4090",
            gpuVram: null);

        var recommendation = WorkerHardwareCapacity.Recommend(nameOnly);

        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
        Assert.Contains("GPU is informational", recommendation.Formula);
    }

    [Fact]
    public void Recommend_RespectsTheHardCeiling()
    {
        var profile = Profile(
            logical: 128,
            physical: 64,
            totalRam: 512 * GiB,
            availableRam: 512 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile);

        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
    }

    [Fact]
    public void Recommend_AnOperatorOverrideBeatsTheRecommendation()
    {
        var profile = Profile(logical: 16, physical: 8, totalRam: 32 * GiB, availableRam: 32 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile, overrideSessions: 2);

        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
        Assert.Equal(2, recommendation.EffectiveSessions);
        Assert.Equal(2, recommendation.OverrideSessions);
        Assert.True(recommendation.UsesOverride);
    }

    [Fact]
    public void Recommend_AnOverrideAboveTheRecommendationIsClampedInsteadOfOversubscribing()
    {
        var profile = Profile(logical: 16, physical: 8, totalRam: 32 * GiB, availableRam: 32 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile, overrideSessions: 20);

        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.RecommendedSessions);
        // The operator asked for 20, but the hardware formula is a hard ceiling for scheduling.
        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.EffectiveSessions);
        Assert.Equal(20, recommendation.OverrideSessions);
        Assert.True(recommendation.OverrideExceedsRecommendation);
    }

    [Fact]
    public void EffectiveOrDefault_MatchesTheSchedulerFallbackForAPersistedWorker()
    {
        Assert.Equal(6, WorkerHardwareCapacity.EffectiveOrDefault(6, 9));
        Assert.Equal(9, WorkerHardwareCapacity.EffectiveOrDefault(null, 9));
        Assert.Equal(
            WorkerHardwareCapacity.DefaultWithoutProfile,
            WorkerHardwareCapacity.EffectiveOrDefault(null, null));
        Assert.Equal(
            WorkerHardwareCapacity.DefaultWithoutProfile,
            WorkerHardwareCapacity.EffectiveOrDefault(0, 0));
    }

    [Fact]
    public void Recommend_ClearingTheOverrideReturnsToTheRecommendation()
    {
        var profile = Profile(logical: 16, physical: 8, totalRam: 32 * GiB, availableRam: 32 * GiB);

        var recommendation = WorkerHardwareCapacity.Recommend(profile, overrideSessions: null);

        Assert.Equal(WorkerHardwareCapacity.HardCeiling, recommendation.EffectiveSessions);
        Assert.Null(recommendation.OverrideSessions);
        Assert.False(recommendation.UsesOverride);
    }

    [Fact]
    public void Recommend_AWorkerWithoutAProfileGetsTheConservativeDefault()
    {
        var recommendation = WorkerHardwareCapacity.Recommend(profile: null);

        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, recommendation.RecommendedSessions);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, recommendation.EffectiveSessions);
        Assert.Contains("No hardware profile", recommendation.Formula);
    }

    private static WorkerHardwareProfile Profile(
        int logical,
        int? physical,
        long totalRam,
        long? availableRam,
        string? gpuName = null,
        long? gpuVram = null) =>
        new(
            logical,
            physical,
            totalRam,
            availableRam,
            gpuName,
            gpuVram,
            "Test OS",
            "X64",
            new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
}
