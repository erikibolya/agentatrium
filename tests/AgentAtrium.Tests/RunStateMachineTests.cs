using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests;

public sealed class RunStateMachineTests
{
    [Theory]
    [InlineData(RunStatus.Starting, RunStatus.Running)]
    [InlineData(RunStatus.Running, RunStatus.WaitingForApproval)]
    [InlineData(RunStatus.Running, RunStatus.Succeeded)]
    [InlineData(RunStatus.Running, RunStatus.TimedOut)]
    [InlineData(RunStatus.WaitingForApproval, RunStatus.Running)]
    [InlineData(RunStatus.Failed, RunStatus.Starting)]
    public void CanTransition_AllowsExpectedTransitions(RunStatus from, RunStatus to)
    {
        Assert.True(RunStateMachine.CanTransition(from, to));
    }

    [Theory]
    [InlineData(RunStatus.Starting, RunStatus.Succeeded)]
    [InlineData(RunStatus.Succeeded, RunStatus.Running)]
    [InlineData(RunStatus.Cancelled, RunStatus.Running)]
    [InlineData(RunStatus.WaitingForApproval, RunStatus.Succeeded)]
    public void CanTransition_RejectsInvalidTransitions(RunStatus from, RunStatus to)
    {
        Assert.False(RunStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void Transition_ThrowsForInvalidTransition()
    {
        Assert.Throws<InvalidOperationException>(
            () => RunStateMachine.Transition(RunStatus.Starting, RunStatus.Succeeded));
    }
}
