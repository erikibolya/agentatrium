using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The pure project-loop maintenance policy. A repeated-failure stop is recoverable only when its
/// durable terminal runs are infrastructure-shaped; a genuine agent failure stays an attention
/// state, and the other safety gates keep their typed reason.
/// </summary>
public sealed class LoopMaintenancePolicyTests
{
    [Fact]
    public void RepeatedFailureWithInfrastructureHistory_RestartsOnTheInfrastructureBudget()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            hasClaimableWork: true,
            lastTerminalRunsAreInfrastructure: true,
            blockedReviewAttentionReason: null);

        Assert.Equal(LoopMaintenanceDisposition.RestartInfrastructure, decision.Disposition);
        Assert.True(decision.ShouldRestart);
        Assert.False(decision.NeedsAttention);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), decision.TypedReason);
        Assert.Contains("infrastructure budget", decision.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedFailureWithGenuineAgentHistory_StaysNeedsAttention()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            hasClaimableWork: true,
            lastTerminalRunsAreInfrastructure: false,
            blockedReviewAttentionReason: null);

        Assert.Equal(LoopMaintenanceDisposition.NeedsAttention, decision.Disposition);
        Assert.False(decision.ShouldRestart);
        Assert.True(decision.NeedsAttention);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), decision.TypedReason);
    }

    [Fact]
    public void InfrastructureStopWithInfrastructureHistory_Restarts()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.OpenCodeUnavailable,
            hasClaimableWork: false,
            lastTerminalRunsAreInfrastructure: true,
            blockedReviewAttentionReason: null);

        Assert.Equal(LoopMaintenanceDisposition.RestartInfrastructure, decision.Disposition);
        Assert.True(decision.ShouldRestart);
        Assert.False(decision.NeedsAttention);
    }

    [Fact]
    public void InfrastructureStopWithoutInfrastructureHistory_StaysNeedsAttention()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.UnexpectedError,
            hasClaimableWork: false,
            lastTerminalRunsAreInfrastructure: false,
            blockedReviewAttentionReason: null);

        Assert.Equal(LoopMaintenanceDisposition.NeedsAttention, decision.Disposition);
        Assert.False(decision.ShouldRestart);
        Assert.True(decision.NeedsAttention);
        Assert.Equal(LoopStopReason.UnexpectedError.ToString(), decision.TypedReason);
    }

    [Fact]
    public void QueueEmptyWithABlockedReviewerConfiguration_IsNeedsAttentionWithTheTypedReason()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            hasClaimableWork: false,
            lastTerminalRunsAreInfrastructure: false,
            blockedReviewAttentionReason: TaskStopReason.ReviewerConfigFailed);

        Assert.Equal(LoopMaintenanceDisposition.NeedsAttention, decision.Disposition);
        Assert.False(decision.ShouldRestart);
        Assert.Equal(TaskStopReason.ReviewerConfigFailed.ToString(), decision.TypedReason);
        Assert.Contains("configuration", decision.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueueEmptyWithABlockedReviewMerge_StillUsesTheMergeReason()
    {
        var decision = LoopMaintenancePolicy.Classify(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            hasClaimableWork: false,
            lastTerminalRunsAreInfrastructure: false,
            blockedReviewAttentionReason: TaskStopReason.ReviewMergeFailed);

        Assert.Equal(LoopMaintenanceDisposition.NeedsAttention, decision.Disposition);
        Assert.Equal(TaskStopReason.ReviewMergeFailed.ToString(), decision.TypedReason);
    }
}
