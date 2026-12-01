namespace AgentAtrium.Core.Domain;

public static class RunStateMachine
{
    private static readonly IReadOnlyDictionary<RunStatus, RunStatus[]> Allowed =
        new Dictionary<RunStatus, RunStatus[]>
        {
            [RunStatus.Starting] = [RunStatus.Running, RunStatus.Failed, RunStatus.Cancelled],
            [RunStatus.Running] =
            [
                RunStatus.WaitingForApproval,
                RunStatus.Succeeded,
                RunStatus.Failed,
                RunStatus.TimedOut,
                RunStatus.Cancelled
            ],
            [RunStatus.WaitingForApproval] =
            [
                RunStatus.Running,
                RunStatus.Failed,
                RunStatus.Cancelled
            ],
            [RunStatus.Succeeded] = [],
            [RunStatus.Failed] = [RunStatus.Starting],
            [RunStatus.TimedOut] = [RunStatus.Starting],
            [RunStatus.Cancelled] = []
        };

    public static IReadOnlyList<RunStatus> Next(RunStatus from) => Allowed[from];

    public static bool CanTransition(RunStatus from, RunStatus to) => Allowed[from].Contains(to);

    public static bool IsTerminal(RunStatus status) =>
        status is RunStatus.Succeeded or RunStatus.Cancelled;

    public static RunStatus Transition(RunStatus from, RunStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Cannot transition a run from {from} to {to}.");
        }

        return to;
    }
}
