using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Domain;

/// <summary>What a read-only audit inspects. The first slice covers repository code, docs or both.</summary>
public enum AuditScope
{
    Code,
    Docs,
    All
}

/// <summary>How the report's findings become remediation tasks.</summary>
public enum AuditMode
{
    /// <summary>Persist the report and wait for a human to select findings.</summary>
    ReportOnly,

    /// <summary>Create tasks automatically for findings at or above the threshold, up to the max.</summary>
    AutoCreate
}

public enum ProjectAuditStatus
{
    Queued,
    Running,
    ReportReady,
    Completed,
    Failed,
    Cancelled
}

/// <summary>Finding severity, ordered from most to least urgent.</summary>
public enum AuditSeverity
{
    Critical,
    High,
    Medium,
    Low,
    Info
}

public enum AuditFindingStatus
{
    Open,
    Created,
    Dismissed
}

/// <summary>The immutable caps the parser, prompt and UI share. They are constants, not settings.</summary>
public static class AuditLimits
{
    /// <summary>Maximum UTF-8 bytes of the untrusted agent output accepted for one report.</summary>
    public const int MaxOutputBytes = 512 * 1024;

    /// <summary>Maximum findings one report may contain; a larger report is refused, not truncated.</summary>
    public const int MaxFindings = 50;

    public const int SummaryBytes = 8 * 1024;
    public const int EvidenceBytes = 8 * 1024;
    public const int ImpactBytes = 4 * 1024;
    public const int SuggestedFixBytes = 8 * 1024;
    public const int TestGapBytes = 4 * 1024;
    public const int FocusBytes = 2 * 1024;
    public const int ErrorBytes = 4 * 1024;
    public const int AreaChars = 120;
    public const int TitleChars = 300;
    public const int RoleChars = 120;
    public const int DismissReasonChars = 2000;
    public const int AutoMaxTasksMin = 1;
    public const int AutoMaxTasksMax = 20;
    public const int DefaultAutoMaxTasks = 8;
    public const int TaskDescriptionBytes = 16 * 1024;
    public const int TaskAcceptanceBytes = 4 * 1024;

    /// <summary>Default title placeholder when the agent omits an area.</summary>
    public const string DefaultArea = "general";
}

/// <summary>The one audit task contract shared by the start service and the executor.</summary>
public static class AuditTaskContract
{
    public const string AcceptanceCriteria =
        "A structured findings report with evidence and suggested remediation; no project changes";
}

/// <summary>
/// One read-only project audit. It is created with its <see cref="TaskKind.Audit"/> task and stores
/// the resulting report. Findings are proposals; the app, never the agent, creates tasks.
/// </summary>
public sealed class ProjectAudit
{
    /// <summary>Time-ordered UUIDv7 so reports sort with their creation time.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>The audit task; unique, because one audit task owns exactly one report.</summary>
    public Guid AuditTaskId { get; set; }
    public TaskItem AuditTask { get; set; } = null!;

    public string Title { get; set; } = string.Empty;
    public AuditScope Scope { get; set; } = AuditScope.Code;
    public AuditMode Mode { get; set; } = AuditMode.ReportOnly;
    public ProjectAuditStatus Status { get; set; } = ProjectAuditStatus.Queued;

    /// <summary>The agent's bounded, redacted summary. Empty until the report is parsed.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Optional human focus, bounded and scanned before it reaches the prompt.</summary>
    public string? FocusNote { get; set; }

    public AuditSeverity AutoThreshold { get; set; } = AuditSeverity.High;
    public int AutoMaxTasks { get; set; } = AuditLimits.DefaultAutoMaxTasks;
    public int FindingCount { get; set; }

    /// <summary>The typed parser failure and a bounded excerpt, never the full untrusted output.</summary>
    public string? Error { get; set; }

    /// <summary>The account that started the audit; null for a supervisor-created audit.</summary>
    public Guid? CreatedByAccountId { get; set; }
    public Account? CreatedByAccount { get; set; }
    public string CreatedBy { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<AuditFinding> Findings { get; set; } = [];
}

/// <summary>One structured audit result. It is a proposal, never an action by itself.</summary>
public sealed class AuditFinding
{
    /// <summary>Time-ordered UUIDv7 so findings sort with their creation time.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid ProjectAuditId { get; set; }
    public ProjectAudit ProjectAudit { get; set; } = null!;

    /// <summary>The finding's position in the agent report, used for deterministic ordering.</summary>
    public int ReportOrder { get; set; }

    public AuditSeverity Severity { get; set; } = AuditSeverity.Info;
    public string Area { get; set; } = AuditLimits.DefaultArea;
    public string Title { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public string SuggestedFix { get; set; } = string.Empty;
    public string TestGap { get; set; } = string.Empty;
    public string SuggestedRole { get; set; } = string.Empty;

    /// <summary>Derived by the app from severity: Critical/High = 1, Medium = 2, Low/Info = 3.</summary>
    public int Priority { get; set; } = 3;

    public AuditFindingStatus Status { get; set; } = AuditFindingStatus.Open;

    /// <summary>The remediation task created from this finding; null while the finding is Open.</summary>
    public Guid? RemediationTaskId { get; set; }
    public TaskItem? RemediationTask { get; set; }

    public string? DismissReason { get; set; }
    public DateTimeOffset? DismissedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>The standard role identifiers an audit finding may suggest.</summary>
public static class AuditRoleNames
{
    public const string Orchestrator = "Orchestrator";
    public const string Programmer = "Programmer";
    public const string Reviewer = "Reviewer";
    public const string QA = "QA";
    public const string Designer = "Designer";

    private static readonly string[] Standard = [Orchestrator, Programmer, Reviewer, QA, Designer];

    /// <summary>
    /// Trim and canonicalize a standard role name case-insensitively; an unknown role keeps its
    /// trimmed text so a project-specific role can still be matched by the remediation service.
    /// </summary>
    public static string Normalize(string? role)
    {
        var trimmed = KnowledgeText.Clean(role);
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return Standard.FirstOrDefault(
                   candidate => string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
               ?? trimmed;
    }
}

/// <summary>Severity ordering and the app-owned severity-to-priority policy.</summary>
public static class AuditSeverityRules
{
    /// <summary>Most urgent first. Unknown enum values sort last.</summary>
    public static int Rank(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical => 0,
        AuditSeverity.High => 1,
        AuditSeverity.Medium => 2,
        AuditSeverity.Low => 3,
        AuditSeverity.Info => 4,
        _ => int.MaxValue
    };

    /// <summary>Critical/High are P1, Medium is P2, Low/Info are P3.</summary>
    public static int PriorityFor(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical or AuditSeverity.High => 1,
        AuditSeverity.Medium => 2,
        _ => 3
    };

    /// <summary>True when <paramref name="severity"/> is at or above <paramref name="threshold"/>.</summary>
    public static bool MeetsThreshold(AuditSeverity severity, AuditSeverity threshold) =>
        Rank(severity) <= Rank(threshold);

    public static string Label(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical => "Critical",
        AuditSeverity.High => "High",
        AuditSeverity.Medium => "Medium",
        AuditSeverity.Low => "Low",
        _ => "Info"
    };
}
