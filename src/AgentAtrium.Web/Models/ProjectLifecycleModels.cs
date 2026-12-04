namespace AgentAtrium.Web.Models;

/// <summary>
/// Typed outcome of a project lifecycle action. A failed action always carries a message a human
/// can read and never reports an optimistic archived/deleted state.
/// </summary>
public enum ProjectLifecycleError
{
    None,
    HumanOnly,
    ProjectNotFound,
    AlreadyArchived,
    NotArchived,
    LastActiveProject,
    NameMismatch,
    ReplacementRequired,
    ReplacementInvalid,
    ActiveRun,
    LiveLease,
    ActiveSession,
    OpenCodeUnreachable,
    InvalidWorktreePath,
    CleanupFailed,
    Conflict
}

/// <summary>
/// What an archive keeps or a delete removes. The numbers are the recorded project inventory, not
/// a guess from the filesystem; a missing directory is still counted when the run/task row exists.
/// </summary>
public sealed record ProjectArtifactCounts(
    int Tasks,
    int Runs,
    int RunEvents,
    int Approvals,
    int Agents,
    int Worktrees,
    int Branches,
    int EvidenceDirectories,
    int IntakeDirectories);

/// <summary>
/// One project row for the lifecycle UI. <see cref="Counts"/> is the recorded inventory used by
/// the archive and delete dialogs; it is never guessed from a browser snapshot.
/// </summary>
public sealed record ProjectLifecycleProject(
    Guid Id,
    string Name,
    string RepoPath,
    string DefaultBranch,
    DateTimeOffset? ArchivedAt,
    ProjectArtifactCounts Counts)
{
    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>The modal currently open on a lifecycle entry point.</summary>
public enum ProjectLifecycleDialogKind
{
    None,
    Archive,
    Delete,
    Restore
}

/// <summary>Result of archiving a project. <see cref="Counts"/> is the retained history.</summary>
public sealed record ProjectArchiveResult(
    ProjectLifecycleError Error,
    string? Message,
    ProjectArtifactCounts? Counts,
    DateTimeOffset? ArchivedAt)
{
    public bool Succeeded => Error == ProjectLifecycleError.None && ArchivedAt is not null;

    public static ProjectArchiveResult Success(ProjectArtifactCounts counts, DateTimeOffset archivedAt) =>
        new(ProjectLifecycleError.None, null, counts, archivedAt);

    public static ProjectArchiveResult Failure(ProjectLifecycleError error, string message) =>
        new(error, message, null, null);
}

/// <summary>Result of restoring an archived project. Restore never starts the loop.</summary>
public sealed record ProjectRestoreResult(
    ProjectLifecycleError Error,
    string? Message,
    DateTimeOffset? RestoredAt)
{
    public bool Succeeded => Error == ProjectLifecycleError.None && RestoredAt is not null;

    public static ProjectRestoreResult Success(DateTimeOffset restoredAt) =>
        new(ProjectLifecycleError.None, null, restoredAt);

    public static ProjectRestoreResult Failure(ProjectLifecycleError error, string message) =>
        new(error, message, null);
}

/// <summary>
/// Result of a permanent delete. <see cref="Removed"/> is the recorded inventory that was removed;
/// <see cref="ReplacementProjectId"/> is the project restored to active, if one was required.
/// </summary>
public sealed record ProjectDeleteResult(
    ProjectLifecycleError Error,
    string? Message,
    ProjectArtifactCounts? Removed,
    Guid? ReplacementProjectId)
{
    public bool Succeeded => Error == ProjectLifecycleError.None;

    public static ProjectDeleteResult Success(ProjectArtifactCounts removed, Guid? replacementProjectId) =>
        new(ProjectLifecycleError.None, null, removed, replacementProjectId);

    public static ProjectDeleteResult Failure(ProjectLifecycleError error, string message) =>
        new(error, message, null, null);
}

/// <summary>
/// Opt-in cleanup switches for a permanent delete. The defaults remove the normal workspace
/// artifacts but refuse to touch live work; a human must explicitly select
/// <see cref="CleanupActiveWork"/> to override an active run, live lease or OpenCode session.
/// </summary>
public sealed record ProjectCleanupOptions
{
    /// <summary>
    /// Explicitly allows a delete while an active run, live lease or active OpenCode session
    /// exists. The service stops the loop and interrupts recorded sessions first.
    /// </summary>
    public bool CleanupActiveWork { get; init; }

    public bool RemoveWorktrees { get; init; } = true;
    public bool DeleteBranches { get; init; } = true;
    public bool DeleteEvidence { get; init; } = true;
    public bool DeleteIntake { get; init; } = true;

    /// <summary>Use <c>git worktree remove --force</c> for a dirty run worktree.</summary>
    public bool ForceWorktreeRemoval { get; init; } = true;

    /// <summary>Use <c>git branch -D</c>. Permanent delete is the documented force policy.</summary>
    public bool ForceBranchDeletion { get; init; } = true;

    /// <summary>The normal delete: remove every recorded artifact, refuse live work.</summary>
    public static ProjectCleanupOptions Default { get; } = new();

    /// <summary>Explicitly selected cleanup: stop the loop, interrupt sessions, then delete.</summary>
    public static ProjectCleanupOptions Full { get; } = new() { CleanupActiveWork = true };
}
