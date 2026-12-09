namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Durable <c>RunEvents</c> types that describe the state of a task's checkout. Lease recovery and
/// the executor share them so the recovery marker and the next attempt cannot drift apart.
/// </summary>
public static class WorktreeEventTypes
{
    /// <summary>A new branch and worktree were created.</summary>
    public const string Created = "worktree.created";

    /// <summary>An existing worktree on the task branch was adopted as-is.</summary>
    public const string Reused = "worktree.reused";

    /// <summary>A kept branch was checked out again at the deterministic path.</summary>
    public const string Recreated = "worktree.recreated";

    /// <summary>
    /// Lease recovery could not interrupt the orphaned OpenCode session. The checkout may still be
    /// edited by that session, so the next attempt must remove/recreate it instead of adopting it.
    /// A later created/reused/recreated/retained event clears this state.
    /// </summary>
    public const string Unsafe = "worktree.unsafe";

    /// <summary>The successful run's checkout is the review artifact and must be kept.</summary>
    public const string Retained = "worktree.retained";

    /// <summary>Every event that describes whether the current checkout is safe to adopt.</summary>
    public static readonly string[] All = [Created, Reused, Recreated, Unsafe, Retained];
}
