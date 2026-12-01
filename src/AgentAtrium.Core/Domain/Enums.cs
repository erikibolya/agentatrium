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
