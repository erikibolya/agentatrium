namespace AgentAtrium.Core.Domain;

/// <summary>
/// Why a supervisor run did not succeed. Persisted as <see cref="Run.FailureReason"/> using the
/// enum name, so the value survives a schema round trip and is readable in SQL.
/// </summary>
/// <remarks>
/// <see cref="None"/> means no failure: the run either succeeded or has not finished yet.
/// <see cref="ActiveRunExists"/> and the resolution reasons are returned without a run row when
/// the executor could not start one; M2.11 treats <see cref="ActiveRunExists"/> as "back off or
/// requeue", not as a terminal task failure.
/// Unknown persisted strings map to <see cref="Unexpected"/> in <c>RunOutcome.FromRun</c>, so a
/// legacy or future reason is never silently reported as success.
/// </remarks>
public enum RunFailureReason
{
    None,

    /// <summary>The worktree could not be created or reused.</summary>
    WorktreeFailed,

    /// <summary>OpenCode created the session in a directory other than the worktree.</summary>
    SessionDirectory,

    /// <summary>OpenCode failed, returned a failed idle outcome or could not be collected.</summary>
    OpenCodeFailed,

    /// <summary>The session did not become idle within <c>Supervisor:RunTimeoutSeconds</c>.</summary>
    Timeout,

    /// <summary>
    /// The run could not execute because the worker command lane or OpenCode was unavailable,
    /// timed out or failed to transport a command. This is an infrastructure failure: it is
    /// retried on the separate infrastructure budget and never spends the task's agent attempt.
    /// </summary>
    Infrastructure,

    /// <summary>The run produced no diff and <c>Supervisor:RequireNonEmptyDiff</c> is enabled.</summary>
    EmptyDiff,

    /// <summary>The project verify command exited non-zero, timed out or is not configured.</summary>
    VerifyFailed,

    /// <summary>
    /// The verify command left the worktree dirty, so the commit the reviewer would be given is
    /// not the tree that was verified. The run commit was written before verify and is kept
    /// together with the verify output and the dirty worktree; the output is never folded into
    /// the reviewed commit.
    /// </summary>
    VerifyDirtyTree,

    /// <summary>
    /// The task lease was lost before the run finished. This is an infrastructure failure: the
    /// worker, database or queue coordination lost the renewal, not the task. It is retried on the
    /// separate infrastructure budget and never counts as a task-attributable failure in the
    /// project loop's repeated-failure streak.
    /// </summary>
    LeaseLost,

    /// <summary>
    /// The queue recovered an expired lease and marked the orphaned run failed. This reason is
    /// written by <c>ITaskQueue.RecoverExpiredAsync</c> rather than by the run executor. Recovery
    /// classifies the expired lease as an infrastructure failure at the task level: it gives the
    /// agent attempt back and spends the separate infrastructure budget.
    /// </summary>
    LeaseExpired,

    /// <summary>
    /// The M2 migration closed an older active run for the same task. This value exists only in
    /// migrated data; the executor never writes it.
    /// </summary>
    SupersededByMigration,

    /// <summary>Another non-terminal run already exists for the task.</summary>
    ActiveRunExists,

    /// <summary>No agent instance exists for the task's project and role.</summary>
    AgentMissing,

    /// <summary>The claimed task's project does not exist.</summary>
    ProjectMissing,

    /// <summary>The task or role prompt fields are missing, blank or invalid.</summary>
    PromptFailed,

    /// <summary>The orchestrator returned a plan that could not be parsed or validated; retryable.</summary>
    DelegationPlanInvalid,

    /// <summary>An unexpected error stopped the run; the worktree was kept for inspection.</summary>
    Unexpected,

    /// <summary>
    /// A task, project or daily budget was reached while the run was active (or before it started).
    /// The executor interrupts the session once and persists the accrued cost. The lifecycle blocks
    /// the task with <see cref="TaskStopReason.BudgetExhausted"/>; it never retries, because a retry
    /// would keep spending.
    /// </summary>
    BudgetExhausted,

    /// <summary>
    /// A read-only audit returned a report the parser refused: missing, ambiguous, malformed,
    /// oversized or over the finding cap. The run fails, the report is persisted as Failed with the
    /// typed reason and the task is blocked for a human. It is never retried automatically.
    /// </summary>
    AuditReportInvalid
}
