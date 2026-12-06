using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Domain;

public sealed class AutonomyStateMachineTests
{
    private static readonly HashSet<(AutonomySessionStatus From, AutonomySessionStatus To)>
        AllowedSessionTransitions =
        [
            (AutonomySessionStatus.Planned, AutonomySessionStatus.Running),
            (AutonomySessionStatus.Planned, AutonomySessionStatus.Skipped),
            (AutonomySessionStatus.Planned, AutonomySessionStatus.Cancelled),
            (AutonomySessionStatus.Running, AutonomySessionStatus.WaitingForDecision),
            (AutonomySessionStatus.Running, AutonomySessionStatus.Completed),
            (AutonomySessionStatus.Running, AutonomySessionStatus.Failed),
            (AutonomySessionStatus.Running, AutonomySessionStatus.Cancelled),
            (AutonomySessionStatus.WaitingForDecision, AutonomySessionStatus.Running),
            (AutonomySessionStatus.WaitingForDecision, AutonomySessionStatus.Completed),
            (AutonomySessionStatus.WaitingForDecision, AutonomySessionStatus.Failed),
            (AutonomySessionStatus.WaitingForDecision, AutonomySessionStatus.Cancelled)
        ];

    private static readonly HashSet<(AutonomyProposalStatus From, AutonomyProposalStatus To)>
        AllowedProposalTransitions =
        [
            (AutonomyProposalStatus.Draft, AutonomyProposalStatus.Submitted),
            (AutonomyProposalStatus.Draft, AutonomyProposalStatus.Withdrawn),
            (AutonomyProposalStatus.Submitted, AutonomyProposalStatus.Draft),
            (AutonomyProposalStatus.Submitted, AutonomyProposalStatus.Accepted),
            (AutonomyProposalStatus.Submitted, AutonomyProposalStatus.Rejected),
            (AutonomyProposalStatus.Submitted, AutonomyProposalStatus.Withdrawn)
        ];

    public static IEnumerable<object[]> SessionTransitionCases() =>
        EverySessionTransition().Select(item => new object[] { item.From, item.To, item.Allowed });

    public static IEnumerable<object[]> ProposalTransitionCases() =>
        EveryProposalTransition().Select(item => new object[] { item.From, item.To, item.Allowed });

    [Theory]
    [MemberData(nameof(SessionTransitionCases))]
    public void SessionTransitions_MatchTheFullTable(
        AutonomySessionStatus from,
        AutonomySessionStatus to,
        bool allowed)
    {
        Assert.Equal(allowed, AutonomySessionStateMachine.CanTransition(from, to));

        if (allowed)
        {
            Assert.Equal(to, AutonomySessionStateMachine.Transition(from, to));
        }
        else
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => AutonomySessionStateMachine.Transition(from, to));
            Assert.Contains(from.ToString(), exception.Message);
            Assert.Contains(to.ToString(), exception.Message);
        }
    }

    [Theory]
    [MemberData(nameof(ProposalTransitionCases))]
    public void ProposalTransitions_MatchTheFullTable(
        AutonomyProposalStatus from,
        AutonomyProposalStatus to,
        bool allowed)
    {
        Assert.Equal(allowed, AutonomyProposalStateMachine.CanTransition(from, to));

        if (allowed)
        {
            Assert.Equal(to, AutonomyProposalStateMachine.Transition(from, to));
        }
        else
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => AutonomyProposalStateMachine.Transition(from, to));
            Assert.Contains(from.ToString(), exception.Message);
            Assert.Contains(to.ToString(), exception.Message);
        }
    }

    [Fact]
    public void SessionTerminalStates_HaveNoOutgoingTransitions()
    {
        var terminals = new[]
        {
            AutonomySessionStatus.Completed,
            AutonomySessionStatus.Failed,
            AutonomySessionStatus.Cancelled,
            AutonomySessionStatus.Skipped
        };

        foreach (var terminal in terminals)
        {
            Assert.True(AutonomySessionStateMachine.IsTerminal(terminal));
            Assert.Empty(AutonomySessionStateMachine.Next(terminal));
        }

        Assert.False(AutonomySessionStateMachine.IsTerminal(AutonomySessionStatus.Planned));
        Assert.False(AutonomySessionStateMachine.IsTerminal(AutonomySessionStatus.Running));
        Assert.False(AutonomySessionStateMachine.IsTerminal(AutonomySessionStatus.WaitingForDecision));
    }

    [Fact]
    public void ProposalTerminalStates_HaveNoOutgoingTransitions()
    {
        var terminals = new[]
        {
            AutonomyProposalStatus.Accepted,
            AutonomyProposalStatus.Rejected,
            AutonomyProposalStatus.Withdrawn
        };

        foreach (var terminal in terminals)
        {
            Assert.True(AutonomyProposalStateMachine.IsTerminal(terminal));
            Assert.Empty(AutonomyProposalStateMachine.Next(terminal));
        }

        Assert.False(AutonomyProposalStateMachine.IsTerminal(AutonomyProposalStatus.Draft));
        Assert.False(AutonomyProposalStateMachine.IsTerminal(AutonomyProposalStatus.Submitted));
    }

    [Theory]
    [InlineData(AutonomyDecisionKind.Approve, AutonomyProposalStatus.Accepted)]
    [InlineData(AutonomyDecisionKind.Reject, AutonomyProposalStatus.Rejected)]
    [InlineData(AutonomyDecisionKind.RequestChanges, AutonomyProposalStatus.Draft)]
    [InlineData(AutonomyDecisionKind.Cancel, AutonomyProposalStatus.Withdrawn)]
    public void ForDecision_MapsEveryDecisionToAValidNextStatus(
        AutonomyDecisionKind kind,
        AutonomyProposalStatus expected)
    {
        var next = AutonomyProposalStateMachine.ForDecision(kind);

        Assert.Equal(expected, next);
        Assert.True(
            AutonomyProposalStateMachine.CanTransition(AutonomyProposalStatus.Submitted, next));
    }

    private static IEnumerable<(AutonomySessionStatus From, AutonomySessionStatus To, bool Allowed)>
        EverySessionTransition()
    {
        foreach (var from in Enum.GetValues<AutonomySessionStatus>())
        {
            foreach (var to in Enum.GetValues<AutonomySessionStatus>())
            {
                yield return (from, to, AllowedSessionTransitions.Contains((from, to)));
            }
        }
    }

    private static IEnumerable<(AutonomyProposalStatus From, AutonomyProposalStatus To, bool Allowed)>
        EveryProposalTransition()
    {
        foreach (var from in Enum.GetValues<AutonomyProposalStatus>())
        {
            foreach (var to in Enum.GetValues<AutonomyProposalStatus>())
            {
                yield return (from, to, AllowedProposalTransitions.Contains((from, to)));
            }
        }
    }
}
