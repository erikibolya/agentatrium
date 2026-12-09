namespace AgentAtrium.Core.Reviews;

/// <summary>
/// Stable reviewer error codes and the classification the review policy uses. A reviewer session
/// that never ran because the worker/OpenCode lane timed out or was unavailable is an
/// infrastructure failure: the completed run is kept in Review and the reviewer is retried on the
/// separate infrastructure budget instead of returning the builder's work to the queue.
/// </summary>
public static class ReviewErrorCodes
{
    /// <summary>Creating the reviewer session failed at the worker/OpenCode lane.</summary>
    public const string InfrastructureFailed = "ReviewInfrastructureFailed";

    /// <summary>The reviewer session did not become idle before the configured deadline.</summary>
    public const string Timeout = "ReviewTimeout";

    /// <summary>The wait call failed at the worker/OpenCode lane.</summary>
    public const string OpenCodeFailed = "ReviewOpenCodeFailed";

    /// <summary>The reviewer result could not be collected through the worker lane.</summary>
    public const string EvidenceFailed = "ReviewEvidenceFailed";

    /// <summary>
    /// An existing <c>review</c> approval row exists but its persisted payload cannot be read. This
    /// is durable evidence corruption, not a transient reviewer error: the review policy blocks the
    /// task for a human instead of retrying the same unreadable row on every tick.
    /// </summary>
    public const string MalformedApprovalPayload = "MalformedApprovalPayload";

    /// <summary>Another process or tick holds the run's durable reviewer attempt.</summary>
    public const string InProgress = "ReviewInProgress";

    /// <summary>The durable reviewer claim was lost before a verdict could be persisted.</summary>
    public const string ClaimLost = "ReviewClaimLost";

    /// <summary>The project names a reviewer role that does not exist.</summary>
    public const string ReviewerRoleMissing = "ReviewerRoleMissing";

    /// <summary>The reviewer role exists but has no AgentName OpenCode can select.</summary>
    public const string ReviewerRoleInvalid = "ReviewerRoleInvalid";

    /// <summary>The reviewer role's model reference cannot be parsed.</summary>
    public const string ReviewerModelInvalid = "ReviewerModelInvalid";

    /// <summary>The succeeded run has no retained worktree to review.</summary>
    public const string WorktreeMissing = "WorktreeMissing";

    /// <summary>The succeeded run has no branch to review or merge.</summary>
    public const string BranchMissing = "BranchMissing";

    /// <summary>The succeeded run has no commit to review.</summary>
    public const string CommitMissing = "CommitMissing";

    /// <summary>
    /// True for a reviewer configuration or run-evidence failure. The reviewer never ran, and a
    /// builder retry cannot fix the cause: the task is blocked for a human instead of being
    /// requeued and spending the builder's normal agent attempts.
    /// </summary>
    public static bool IsConfiguration(string? code) =>
        code is ReviewerRoleMissing
            or ReviewerRoleInvalid
            or ReviewerModelInvalid
            or WorktreeMissing
            or BranchMissing
            or CommitMissing;

    public static bool IsInfrastructure(string? code) =>
        code is InfrastructureFailed or Timeout or OpenCodeFailed or EvidenceFailed;
}
