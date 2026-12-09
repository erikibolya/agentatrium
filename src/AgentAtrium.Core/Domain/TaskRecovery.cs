namespace AgentAtrium.Core.Domain;

/// <summary>The lifecycle of one automatic recovery attempt for one blocked task.</summary>
public enum TaskRecoveryStatus
{
    /// <summary>A recovery row exists but no triage plan has been applied yet.</summary>
    Pending,

    /// <summary>An Orchestrator triage run owns this recovery. (Created in R2.)</summary>
    Triaging,

    /// <summary>The plan was applied: the retry was requested or remediation work was created.</summary>
    Applied,

    /// <summary>The recovery stopped and left the task blocked for a human.</summary>
    Escalated,

    /// <summary>The plan could not be applied and the task needs a human.</summary>
    Failed,

    /// <summary>A human cancelled the active recovery.</summary>
    Cancelled
}

/// <summary>The action a validated recovery plan asks the coordinator to take.</summary>
public enum TaskRecoveryAction
{
    /// <summary>Retry the blocked task once with the plan guidance.</summary>
    Retry,

    /// <summary>Create Programmer remediation tasks; retry the original after they are Done.</summary>
    Remediate,

    /// <summary>Leave the task blocked and hand it to a human with a summary.</summary>
    Escalate
}

/// <summary>The actors allowed to create, apply, finish or cancel a recovery.</summary>
public static class TaskRecoveryActors
{
    public const string Orchestrator = "orchestrator";
    public const string Human = "human";
}

/// <summary>
/// One audited automatic recovery for one blocked task and one failure signature. The row is the
/// durable state machine: eligibility is evaluated before insert, a plan is applied by the
/// coordinator, and the unique (TaskId, FailureSignature) index prevents two recoveries of the
/// same evidence. R1 has no triage agent; a supplied plan drives the state machine.
/// </summary>
public sealed class TaskRecovery
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;

    public TaskRecoveryStatus Status { get; set; } = TaskRecoveryStatus.Pending;

    /// <summary>
    /// Stable identity of the blocked evidence: <c>&lt;stopReason&gt;@&lt;latest run id/failure&gt;#&lt;commit&gt;</c>.
    /// A new commit or a new run is a new signature and may be recovered again.
    /// </summary>
    public string FailureSignature { get; set; } = string.Empty;

    /// <summary>Snapshot of the task stop reason when the recovery was created.</summary>
    public TaskStopReason? StopReason { get; set; }
    public string? StopDetail { get; set; }

    /// <summary>The Orchestrator triage task and run that produced the plan. Null in R1.</summary>
    public Guid? TriageTaskId { get; set; }
    public Guid? TriageRunId { get; set; }

    /// <summary>The raw fenced JSON plan returned by triage or supplied as a fixture.</summary>
    public string? PlanJson { get; set; }

    /// <summary>The validated action. Null while the recovery is Pending or Triaging.</summary>
    public TaskRecoveryAction? Action { get; set; }

    /// <summary>Retry guidance appended to the task description, at most 1000 characters.</summary>
    public string? Guidance { get; set; }

    /// <summary>Short human-readable reason used by the attention panel and escalation.</summary>
    public string? Summary { get; set; }

    /// <summary>The Programmer remediation tasks created by a remediate plan.</summary>
    public List<Guid> RemediationTaskIds { get; set; } = [];

    public DateTimeOffset? RetryAt { get; set; }
    public DateTimeOffset? AppliedAt { get; set; }
    public DateTimeOffset? EscalatedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>The recovery attempt for this block. Always 1 in the first slice.</summary>
    public int Attempt { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Builds the stable failure signature that fences a second recovery of the same evidence. The
/// retry of one block keeps the same latest run and commit, so its signature does not change; a
/// new run, a new failure reason or a new commit is a new signature.
/// </summary>
public static class TaskFailureSignature
{
    public const string NoRun = "no-run";
    public const string NoFailure = "None";

    public static string Build(TaskStopReason? stopReason, Run? latestRun, string? defaultBranch)
    {
        var stop = stopReason?.ToString() ?? "None";
        var run = latestRun is null
            ? NoRun
            : $"{latestRun.Id:N}:{(string.IsNullOrWhiteSpace(latestRun.FailureReason) ? NoFailure : latestRun.FailureReason)}";
        var commit = latestRun is { CommitSha.Length: > 0 }
            ? latestRun.CommitSha
            : string.IsNullOrWhiteSpace(defaultBranch) ? "default" : defaultBranch;
        return $"{stop}@{run}#{commit}";
    }
}
