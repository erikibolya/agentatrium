namespace AgentAtrium.Core.Domain;

/// <summary>How a requested project-loop transition ended.</summary>
public enum ProjectLoopTransitionOutcome
{
    /// <summary>The conditional update moved the row to the requested status.</summary>
    Changed,

    /// <summary>The row was in a status that does not allow the requested action; it was not touched.</summary>
    InvalidState,

    /// <summary>
    /// Another actor changed the row between the read and the conditional update. The row returned
    /// by the result is the state that won; the requested transition was not applied.
    /// </summary>
    Conflict
}

/// <summary>
/// Result of a project-loop transition. <see cref="Loop"/> is always a freshly read, detached row:
/// on success it is the new state, on <see cref="ProjectLoopTransitionOutcome.InvalidState"/> it is
/// the unchanged state, and on <see cref="ProjectLoopTransitionOutcome.Conflict"/> it is the state
/// another actor committed first.
/// </summary>
public sealed record ProjectLoopTransitionResult(
    ProjectLoopTransitionOutcome Outcome,
    ProjectLoop Loop)
{
    public bool Succeeded => Outcome == ProjectLoopTransitionOutcome.Changed;
}
