namespace AgentAtrium.Core.Domain;

public enum WorkItemStatus
{
    Backlog,
    Ready,
    Running,
    Review,
    Blocked,
    Done,
    Cancelled
}

/// <summary>
/// What a task produces. <see cref="Implementation"/> is the normal delivery task. A
/// <see cref="DesignStudy"/> task belongs to the Design Studio: it is created in Backlog, is not
/// claimable until its brief is approved, and never merges into the application.
/// <see cref="Audit"/> is a read-only project audit: the run reads the repository/dossier, stores a
/// structured report and never commits, verifies, reviews or merges.
/// </summary>
public enum TaskKind
{
    Implementation,
    DesignStudy,
    Audit
}

public enum RunStatus
{
    Starting,
    Running,
    WaitingForApproval,
    Succeeded,
    Failed,
    TimedOut,
    Cancelled
}

public enum AgentState
{
    Offline,
    Idle,
    Thinking,
    Working,
    WaitingForApproval,
    Error,
    Done
}

public enum ApprovalStatus
{
    Pending,
    Approved,
    Rejected,
    Expired
}

public enum LoopStatus
{
    Stopped,
    Running,
    Paused
}

public enum LoopStopReason
{
    None,
    QueueEmpty,
    BudgetExhausted,
    Deadline,
    RepeatedFailure,
    OpenCodeUnavailable,
    StoppedByHuman,
    PausedByHuman,

    /// <summary>A deployment drain paused the loop; the next app process resumes it.</summary>
    PausedForDeploy,

    /// <summary>
    /// The project's working-hours schedule paused the loop at the end of a window. In-flight runs
    /// and reviewers finish; the same schedule resumes the loop at the next window. This is never a
    /// run cancellation. A human pause/stop and every safety gate win over it.
    /// </summary>
    PausedBySchedule,
    MaxAttempts,
    UnexpectedError,

    /// <summary>
    /// Work is waiting but no task reached Done inside the configured no-progress window. The
    /// cause is reported in the stop detail; automatic claims stay off until a human repairs it
    /// and starts the loop again.
    /// </summary>
    NoProgress
}

public enum TaskStopReason
{
    None,
    MaxAttempts,
    VerifyFailed,
    WorktreeFailed,
    OpenCodeFailed,
    Timeout,
    Cancelled,
    HumanBlocked,
    EmptyDiff,
    SessionDirectory,

    /// <summary>The run or reviewer could not execute because the worker/OpenCode lane failed repeatedly.</summary>
    InfrastructureFailed,

    /// <summary>Autonomous review could not merge the approved run; a human must resolve the branch.</summary>
    ReviewMergeFailed,

    /// <summary>
    /// The project checkout was not ready when a review tried to merge: wrong branch, dirty
    /// checkout, behind its remote or diverged from it. The task waits for a human; it is never
    /// retried automatically against the same stale checkout.
    /// </summary>
    ReviewCheckoutNotReady,

    /// <summary>
    /// The reviewer never ran because its configuration or the run evidence is invalid: a missing
    /// or unusable reviewer role, an unparsable reviewer model, or a succeeded run without a
    /// worktree, branch or commit. A builder retry cannot repair the cause, so the task is blocked
    /// for a human without spending another normal agent attempt.
    /// </summary>
    ReviewerConfigFailed,

    /// <summary>An autonomy goal returned a multi-task plan; the proposal was rejected.</summary>
    AutonomyMultiTaskRejected,

    /// <summary>
    /// The autonomy session that owns the task is already terminal (completed, failed, cancelled
    /// or skipped). The stopped session must not create new runs, so a reassignment, child plan or
    /// requested change is refused and the task is blocked for a human instead of requeued.
    /// </summary>
    AutonomySessionEnded,

    /// <summary>
    /// A task or loop budget was reached. The run is stopped and the task is blocked; it is never
    /// retried automatically, because a retry would keep spending.
    /// </summary>
    BudgetExhausted,

    /// <summary>
    /// The reviewer rejected the run again with the same feedback signature beyond the configured
    /// limit, and the task was split into a smaller Orchestrator remediation goal. The original
    /// branch, worktree and review evidence are kept; the original task is not claimable.
    /// </summary>
    ReviewFeedbackSplit,

    /// <summary>
    /// The reviewer feedback stopped changing, but the task could not be split safely: automatic
    /// splitting is disabled, the split depth is exhausted, the project has no Orchestrator, or
    /// another bound would create an unsafe loop. The task is blocked for a human instead of being
    /// retried blindly.
    /// </summary>
    ReviewFeedbackStalled,

    /// <summary>
    /// A read-only audit produced a report that the parser refused (malformed, ambiguous, oversized
    /// or over the finding cap). The audit task is blocked for a human; it is never retried, because
    /// a retry would spend another audit without changing the output contract.
    /// </summary>
    AuditFailed,

    /// <summary>
    /// A post-merge reconciliation proved that every commit on the task's retained branch is
    /// already on the default branch. The task is closed as superseded instead of waiting for a
    /// human to resolve a block whose work has already landed.
    /// </summary>
    Superseded
}

/// <summary>
/// How much of the review gate a project delegates to AgentAtrium. Reviewer rejects and reviewer
/// errors always return the task to the queue automatically; this setting only controls the
/// reviewer-approved path.
/// </summary>
public enum ReviewMode
{
    /// <summary>Reviewer-approved work stays in Review until a human approves or rejects it.</summary>
    Human,

    /// <summary>Reviewer-approved work is merged and moved to Done by the supervisor.</summary>
    Autonomous
}

/// <summary>The lifecycle of one command sent to a worker.</summary>
public enum WorkerCommandStatus
{
    Pending,
    Running,
    Completed,
    Failed
}
