using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests;

public sealed class TaskStateMachineTests
{
    [Theory]
    [InlineData(WorkItemStatus.Backlog, WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Ready, WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Running, WorkItemStatus.Review)]
    [InlineData(WorkItemStatus.Running, WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Running, WorkItemStatus.Blocked)]
    [InlineData(WorkItemStatus.Review, WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Review, WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Blocked, WorkItemStatus.Ready)]
    public void CanTransition_AllowsExpectedTransitions(WorkItemStatus from, WorkItemStatus to)
    {
        Assert.True(TaskStateMachine.CanTransition(from, to));
    }

    [Theory]
    [InlineData(WorkItemStatus.Running, WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Ready, WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Done, WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Cancelled, WorkItemStatus.Ready)]
    [InlineData(WorkItemStatus.Backlog, WorkItemStatus.Running)]
    public void CanTransition_RejectsInvalidTransitions(WorkItemStatus from, WorkItemStatus to)
    {
        Assert.False(TaskStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void Transition_ThrowsForInvalidTransition()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => TaskStateMachine.Transition(WorkItemStatus.Running, WorkItemStatus.Done));

        Assert.Contains("Running", exception.Message);
        Assert.Contains("Done", exception.Message);
    }

    [Theory]
    [InlineData(WorkItemStatus.Done, true)]
    [InlineData(WorkItemStatus.Cancelled, true)]
    [InlineData(WorkItemStatus.Review, false)]
    public void IsTerminal_MatchesExpectedStates(WorkItemStatus status, bool expected)
    {
        Assert.Equal(expected, TaskStateMachine.IsTerminal(status));
    }
}
