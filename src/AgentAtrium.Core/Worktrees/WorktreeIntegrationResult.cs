namespace AgentAtrium.Core.Worktrees;

/// <summary>Which side wins a content conflict while integrating the default branch.</summary>
public enum WorktreeIntegrationStrategy
{
    /// <summary>The reviewed run branch keeps its version of a conflicted file.</summary>
    Ours,

    /// <summary>The default branch keeps its version of a conflicted file.</summary>
    Theirs
}

/// <summary>How one automatic default-branch integration attempt ended.</summary>
public enum WorktreeIntegrationOutcome
{
    /// <summary>An integration commit was created on the run branch.</summary>
    Integrated,

    /// <summary>The default branch was already an ancestor; no integration commit was needed.</summary>
    AlreadyIntegrated,

    /// <summary>A conflict type the automatic resolver refuses (for example modify/delete) remains.</summary>
    UnresolvedConflicts,

    /// <summary>The run worktree has tracked changes; integrating would mix them in.</summary>
    DirtyWorktree,

    /// <summary>The run branch tip is not the reviewed commit.</summary>
    StaleCommit,

    /// <summary>Git failed for a reason other than a conflict.</summary>
    Failed
}

/// <summary>
/// The outcome of merging the project default branch into the reviewed run branch. A failed
/// integration is always aborted, so the run worktree is left on the reviewed commit.
/// </summary>
/// <param name="Outcome">The typed result.</param>
/// <param name="CommitSha">The run branch tip after a successful integration; null otherwise.</param>
/// <param name="Detail">A human-readable diagnostic, including git's stderr on failure.</param>
/// <param name="ConflictedFiles">Paths that remained unmerged when the attempt was aborted.</param>
public sealed record WorktreeIntegrationResult(
    WorktreeIntegrationOutcome Outcome,
    string? CommitSha,
    string? Detail,
    IReadOnlyList<string> ConflictedFiles)
{
    public bool Succeeded =>
        Outcome is WorktreeIntegrationOutcome.Integrated or WorktreeIntegrationOutcome.AlreadyIntegrated;

    public static WorktreeIntegrationResult Integrated(string commitSha, string? detail = null) =>
        new(WorktreeIntegrationOutcome.Integrated, commitSha, detail, []);

    public static WorktreeIntegrationResult AlreadyIntegrated(string commitSha) =>
        new(WorktreeIntegrationOutcome.AlreadyIntegrated, commitSha, "The default branch is already part of the run branch.", []);

    public static WorktreeIntegrationResult Failed(
        WorktreeIntegrationOutcome outcome,
        string detail,
        IReadOnlyList<string>? conflictedFiles = null) =>
        new(outcome, null, detail, conflictedFiles ?? []);
}
