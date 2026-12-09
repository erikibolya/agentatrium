namespace AgentAtrium.Core.Domain;

/// <summary>
/// Allowed autonomy session transitions. The table is deliberately explicit: a session can only
/// move forward through its lifecycle, and a decision that requests changes is the one path back
/// to Running.
/// </summary>
public static class AutonomySessionStateMachine
{
    private static readonly IReadOnlyDictionary<AutonomySessionStatus, AutonomySessionStatus[]> Allowed =
        new Dictionary<AutonomySessionStatus, AutonomySessionStatus[]>
        {
            [AutonomySessionStatus.Planned] =
            [
                AutonomySessionStatus.Running,
                AutonomySessionStatus.Skipped,
                AutonomySessionStatus.Cancelled
            ],
            [AutonomySessionStatus.Running] =
            [
                AutonomySessionStatus.WaitingForDecision,
                AutonomySessionStatus.Completed,
                AutonomySessionStatus.Failed,
                AutonomySessionStatus.Cancelled
            ],
            [AutonomySessionStatus.WaitingForDecision] =
            [
                AutonomySessionStatus.Running,
                AutonomySessionStatus.Completed,
                AutonomySessionStatus.Failed,
                AutonomySessionStatus.Cancelled
            ],
            [AutonomySessionStatus.Completed] = [],
            [AutonomySessionStatus.Failed] = [],
            [AutonomySessionStatus.Cancelled] = [],
            [AutonomySessionStatus.Skipped] = []
        };

    public static IReadOnlyList<AutonomySessionStatus> Next(AutonomySessionStatus from) => Allowed[from];

    public static bool CanTransition(AutonomySessionStatus from, AutonomySessionStatus to) =>
        Allowed[from].Contains(to);

    public static bool IsTerminal(AutonomySessionStatus status) =>
        status is AutonomySessionStatus.Completed
            or AutonomySessionStatus.Failed
            or AutonomySessionStatus.Cancelled
            or AutonomySessionStatus.Skipped;

    /// <summary>
    /// True while the session may still queue or execute work. A terminal session is a closed
    /// envelope: it never creates a new run, a reassigned goal or a child task. The check is
    /// shared by the review decision, the lifecycle and the control surfaces so a stopped session
    /// cannot silently requeue work through a second path.
    /// </summary>
    public static bool AcceptsNewWork(AutonomySessionStatus status) => !IsTerminal(status);

    public static AutonomySessionStatus Transition(
        AutonomySessionStatus from,
        AutonomySessionStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException(
                $"Cannot transition an autonomy session from {from} to {to}.");
        }

        return to;
    }
}

/// <summary>Allowed autonomy proposal transitions from Draft to a single terminal outcome.</summary>
public static class AutonomyProposalStateMachine
{
    private static readonly IReadOnlyDictionary<AutonomyProposalStatus, AutonomyProposalStatus[]> Allowed =
        new Dictionary<AutonomyProposalStatus, AutonomyProposalStatus[]>
        {
            [AutonomyProposalStatus.Draft] =
            [
                AutonomyProposalStatus.Submitted,
                AutonomyProposalStatus.Withdrawn
            ],
            [AutonomyProposalStatus.Submitted] =
            [
                AutonomyProposalStatus.Draft,
                AutonomyProposalStatus.Accepted,
                AutonomyProposalStatus.Rejected,
                AutonomyProposalStatus.Withdrawn
            ],
            [AutonomyProposalStatus.Accepted] = [],
            [AutonomyProposalStatus.Rejected] = [],
            [AutonomyProposalStatus.Withdrawn] = []
        };

    public static IReadOnlyList<AutonomyProposalStatus> Next(AutonomyProposalStatus from) => Allowed[from];

    public static bool CanTransition(AutonomyProposalStatus from, AutonomyProposalStatus to) =>
        Allowed[from].Contains(to);

    public static bool IsTerminal(AutonomyProposalStatus status) =>
        status is AutonomyProposalStatus.Accepted
            or AutonomyProposalStatus.Rejected
            or AutonomyProposalStatus.Withdrawn;

    public static AutonomyProposalStatus Transition(
        AutonomyProposalStatus from,
        AutonomyProposalStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException(
                $"Cannot transition an autonomy proposal from {from} to {to}.");
        }

        return to;
    }

    /// <summary>Maps a durable decision to the proposal's next status.</summary>
    public static AutonomyProposalStatus ForDecision(AutonomyDecisionKind kind) => kind switch
    {
        AutonomyDecisionKind.Approve => AutonomyProposalStatus.Accepted,
        AutonomyDecisionKind.Reject => AutonomyProposalStatus.Rejected,
        AutonomyDecisionKind.RequestChanges => AutonomyProposalStatus.Draft,
        AutonomyDecisionKind.Cancel => AutonomyProposalStatus.Withdrawn,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown autonomy decision.")
    };
}
