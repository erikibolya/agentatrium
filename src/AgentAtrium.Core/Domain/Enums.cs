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
    MaxAttempts,
    UnexpectedError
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
    SessionDirectory
}
