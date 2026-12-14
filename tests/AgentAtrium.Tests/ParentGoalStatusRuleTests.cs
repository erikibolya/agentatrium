using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests;

/// <summary>
/// The pure parent-goal rule. It owns the only mapping from child statuses to a goal's persisted
/// status, so every writer and the board projection agree.
/// </summary>
public sealed class ParentGoalStatusRuleTests
{
    [Fact]
    public void Derive_WithNoChildren_ReturnsNullSoAPlainTaskIsNeverRewritten()
    {
        Assert.Null(ParentGoalStatusRule.Derive([]));
    }

    [Theory]
    [InlineData(WorkItemStatus.Backlog)]
    [InlineData(WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Review)]
    [InlineData(WorkItemStatus.Blocked)]
    public void Derive_WithAnyOpenChild_KeepsTheGoalOpen(WorkItemStatus openStatus)
    {
        var derived = ParentGoalStatusRule.Derive([WorkItemStatus.Done, openStatus]);

        Assert.Equal(WorkItemStatus.Backlog, derived);
    }

    [Fact]
    public void Derive_WhenEveryChildIsDone_CompletesTheGoal()
    {
        Assert.Equal(
            WorkItemStatus.Done,
            ParentGoalStatusRule.Derive([WorkItemStatus.Done, WorkItemStatus.Done]));
    }

    [Fact]
    public void Derive_WhenEveryChildIsCancelled_CompletesTheGoal()
    {
        Assert.Equal(
            WorkItemStatus.Done,
            ParentGoalStatusRule.Derive([WorkItemStatus.Cancelled, WorkItemStatus.Cancelled]));
    }

    [Fact]
    public void Derive_MixingDoneAndCancelledChildren_CountsBothAsClosed()
    {
        Assert.Equal(
            WorkItemStatus.Done,
            ParentGoalStatusRule.Derive([WorkItemStatus.Done, WorkItemStatus.Cancelled]));
    }

    [Fact]
    public void Next_ReopensADoneGoalWhileAChildIsOpen()
    {
        Assert.Equal(
            WorkItemStatus.Backlog,
            ParentGoalStatusRule.Next(WorkItemStatus.Done, [WorkItemStatus.Ready]));
    }

    [Fact]
    public void Next_CompletesANonDoneGoalWhenEveryChildIsClosed()
    {
        Assert.Equal(
            WorkItemStatus.Done,
            ParentGoalStatusRule.Next(WorkItemStatus.Backlog, [WorkItemStatus.Done]));
        Assert.Equal(
            WorkItemStatus.Done,
            ParentGoalStatusRule.Next(WorkItemStatus.Blocked, [WorkItemStatus.Cancelled]));
    }

    [Fact]
    public void Next_IsIdempotentForAGoalThatAlreadyAgrees()
    {
        Assert.Null(ParentGoalStatusRule.Next(WorkItemStatus.Done, [WorkItemStatus.Done]));
        Assert.Null(ParentGoalStatusRule.Next(WorkItemStatus.Backlog, [WorkItemStatus.Running]));
        Assert.Null(ParentGoalStatusRule.Next(WorkItemStatus.Cancelled, [WorkItemStatus.Done]));
    }

    [Fact]
    public void Next_WithNoChildren_LeavesTheTaskAlone()
    {
        Assert.Null(ParentGoalStatusRule.Next(WorkItemStatus.Done, []));
        Assert.Null(ParentGoalStatusRule.Next(WorkItemStatus.Backlog, []));
    }

    [Fact]
    public void IsOpen_TreatsOnlyDoneAndCancelledAsClosed()
    {
        Assert.True(ParentGoalStatusRule.IsOpen(WorkItemStatus.Backlog));
        Assert.True(ParentGoalStatusRule.IsOpen(WorkItemStatus.Ready));
        Assert.True(ParentGoalStatusRule.IsOpen(WorkItemStatus.Running));
        Assert.True(ParentGoalStatusRule.IsOpen(WorkItemStatus.Review));
        Assert.True(ParentGoalStatusRule.IsOpen(WorkItemStatus.Blocked));
        Assert.False(ParentGoalStatusRule.IsOpen(WorkItemStatus.Done));
        Assert.False(ParentGoalStatusRule.IsOpen(WorkItemStatus.Cancelled));
    }
}
