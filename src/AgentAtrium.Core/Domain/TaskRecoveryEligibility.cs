namespace AgentAtrium.Core.Domain;

/// <summary>What the eligibility policy says should happen to a blocked task.</summary>
public enum RecoveryEligibilityDecision
{
    /// <summary>A recovery may be created and a plan applied.</summary>
    Eligible,

    /// <summary>Do nothing: the project disabled recovery, a recovery already owns the task, or a fence refuses it.</summary>
    Skip,

    /// <summary>Create the recovery already escalated; there is not enough evidence for a plan.</summary>
    Escalate
}

/// <summary>The machine-readable reason behind an eligibility decision.</summary>
public enum RecoveryEligibilityReason
{
    None,
    Eligible,
    TaskNotBlocked,
    ProjectDisabled,
    ActiveRecovery,
    ProtectedStop,
    DuplicateSignature,
    DailyCapReached,
    NoRunEvidence
}

public sealed record RecoveryEligibilityResult(RecoveryEligibilityDecision Decision, RecoveryEligibilityReason Reason)
{
    public bool IsEligible => Decision == RecoveryEligibilityDecision.Eligible;
    public bool ShouldEscalate => Decision == RecoveryEligibilityDecision.Escalate;
}

/// <summary>The inputs the policy reads. It is pure, so the order of the fences is testable.</summary>
public sealed record RecoveryEligibilityInput(
    WorkItemStatus TaskStatus,
    TaskStopReason? TaskStopReason,
    LoopStopReason? LoopStopReason,
    bool ProjectEnabled,
    bool HasActiveRecovery,
    bool SignatureAlreadyRecovered,
    bool HasLatestRun,
    int RecoveriesInLastDay,
    int DailyCap);

/// <summary>
/// The eligibility policy for automatic recovery. Protected stops are never retried: a budget,
/// deadline or human stop is a deliberate boundary, not a failure to repair. A block with no run
/// evidence escalates without spending anything, an active recovery owns the task, and the
/// signature and per-task daily cap are the loop fence.
/// </summary>
public static class TaskRecoveryEligibility
{
    public static RecoveryEligibilityResult Evaluate(RecoveryEligibilityInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.TaskStatus != WorkItemStatus.Blocked)
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.TaskNotBlocked);
        }

        if (!input.ProjectEnabled)
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.ProjectDisabled);
        }

        if (input.HasActiveRecovery)
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.ActiveRecovery);
        }

        if (IsProtectedStop(input.TaskStopReason, input.LoopStopReason))
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.ProtectedStop);
        }

        if (input.SignatureAlreadyRecovered)
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.DuplicateSignature);
        }

        if (input.RecoveriesInLastDay >= input.DailyCap)
        {
            return new(RecoveryEligibilityDecision.Skip, RecoveryEligibilityReason.DailyCapReached);
        }

        if (!input.HasLatestRun)
        {
            return new(RecoveryEligibilityDecision.Escalate, RecoveryEligibilityReason.NoRunEvidence);
        }

        return new(RecoveryEligibilityDecision.Eligible, RecoveryEligibilityReason.Eligible);
    }

    /// <summary>
    /// The stops that must never be auto-retried: a budget, a deadline and a human stop. A task
    /// blocked by a human is protected for the same reason as a stopped or paused loop. A reviewer
    /// configuration block is protected because a builder retry cannot repair the reviewer
    /// role/model or the missing run evidence.
    /// </summary>
    public static bool IsProtectedStop(TaskStopReason? taskStopReason, LoopStopReason? loopStopReason) =>
        taskStopReason is TaskStopReason.BudgetExhausted
            or TaskStopReason.HumanBlocked
            or TaskStopReason.ReviewerConfigFailed
            or TaskStopReason.AutonomySessionEnded
        || loopStopReason is LoopStopReason.BudgetExhausted
            or LoopStopReason.Deadline
            or LoopStopReason.StoppedByHuman
            or LoopStopReason.PausedByHuman;

    /// <summary>True while a recovery still owns the task (pending, triaging or waiting remediation).</summary>
    public static bool IsActiveStatus(TaskRecoveryStatus status, TaskRecoveryAction? action) =>
        status is TaskRecoveryStatus.Pending or TaskRecoveryStatus.Triaging
        || (status == TaskRecoveryStatus.Applied && action == TaskRecoveryAction.Remediate);
}
