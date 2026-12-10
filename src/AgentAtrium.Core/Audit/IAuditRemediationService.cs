using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Audit;

/// <summary>Stable outcomes for one finding in a remediation batch.</summary>
public enum AuditRemediationOutcome
{
    /// <summary>A new remediation task was inserted.</summary>
    Created,

    /// <summary>The finding already had a remediation task; the existing id is returned.</summary>
    Existing,

    /// <summary>The finding is dismissed or not part of the selected set.</summary>
    Skipped,

    /// <summary>No eligible project role matched the finding; the finding stays Open.</summary>
    RoleUnresolved,

    /// <summary>Task creation failed; the finding stays Open and the reason is reported.</summary>
    Failed
}

/// <summary>One finding's result in a remediation batch.</summary>
public sealed record AuditRemediationItem(
    Guid FindingId,
    AuditRemediationOutcome Outcome,
    Guid? TaskId,
    string? Reason);

/// <summary>The result of creating tasks for a finding set, in auto or manual mode.</summary>
public sealed record AuditRemediationResult(
    bool Succeeded,
    bool NotFound,
    int Created,
    int Existing,
    int Skipped,
    int RoleUnresolved,
    int Failed,
    IReadOnlyList<AuditRemediationItem> Items,
    string? Error)
{
    public static AuditRemediationResult Missing(string error) =>
        new(false, true, 0, 0, 0, 0, 0, Array.Empty<AuditRemediationItem>(), error);
}

/// <summary>The result of dismissing one finding set. A Created finding is never dismissed.</summary>
public sealed record AuditDismissResult(
    bool Succeeded,
    bool NotFound,
    int Dismissed,
    IReadOnlyList<Guid> Skipped,
    string? Error);

/// <summary>
/// Creates ordinary remediation tasks from audit findings and dismisses findings. It is shared by
/// the automatic threshold path and the human selection UI, and it never lets agent text create a
/// task on its own.
/// </summary>
public interface IAuditRemediationService
{
    /// <summary>
    /// Auto-create tasks for Open findings at or above the report's persisted threshold, ordered by
    /// severity then report order, up to the report's max. Idempotent per finding.
    /// </summary>
    Task<AuditRemediationResult> AutoCreateAsync(
        Guid projectId,
        Guid auditId,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Create tasks for the explicitly selected finding ids. A non-Open finding is skipped.</summary>
    Task<AuditRemediationResult> CreateTasksAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Dismiss Open findings with an optional reason. The report and its history are retained.</summary>
    Task<AuditDismissResult> DismissAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        string? reason,
        string actor,
        CancellationToken cancellationToken = default);
}
