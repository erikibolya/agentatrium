using AgentAtrium.Core;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The StaleWorker state is only raised for a known, different commit. An older worker without a
/// commit and a platform build without one are both Unknown, not a false alarm.
/// </summary>
public sealed class WorkerBuildDriftTests
{
    [Fact]
    public void Classify_MatchingCommits_IsCurrent()
    {
        var state = WorkerBuildDrift.Classify(
            "abc1234",
            "abc1234",
            out var reason);

        Assert.Equal(WorkerBuildState.Current, state);
        Assert.Equal(WorkerBuildDriftReason.None, reason);
    }

    [Fact]
    public void Classify_DifferentCommits_IsTheTypedStaleState()
    {
        var state = WorkerBuildDrift.Classify(
            "abc1234",
            "def5678",
            out var reason);

        Assert.Equal(WorkerBuildState.Stale, state);
        Assert.Equal(WorkerBuildDriftReason.CommitMismatch, reason);
    }

    [Fact]
    public void Classify_WithoutAWorkerCommit_IsUnknownInsteadOfStale()
    {
        var state = WorkerBuildDrift.Classify(
            "abc1234",
            null,
            out var reason);

        Assert.Equal(WorkerBuildState.Unknown, state);
        Assert.Equal(WorkerBuildDriftReason.WorkerCommitMissing, reason);
    }

    [Fact]
    public void Classify_WithoutAnExpectedCommit_IsUnknown()
    {
        var state = WorkerBuildDrift.Classify(
            " ",
            "abc1234",
            out var reason);

        Assert.Equal(WorkerBuildState.Unknown, state);
        Assert.Equal(WorkerBuildDriftReason.NoExpectedCommit, reason);
    }

    [Fact]
    public void Classify_IgnoresCaseAndWhitespace()
    {
        Assert.Equal(
            WorkerBuildState.Current,
            WorkerBuildDrift.Classify(" ABC1234 ", "abc1234"));
    }

    [Theory]
    [InlineData("1.0.0+66467883dbf58ea2b8f6066b1d57bdeb7d6ceb49", "66467883dbf58ea2b8f6066b1d57bdeb7d6ceb49")]
    [InlineData("1.0.0", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseCommit_ReadsTheSourceRevisionTail(string? informational, string? expected)
    {
        Assert.Equal(expected, BuildStamp.ParseCommit(informational));
    }
}
