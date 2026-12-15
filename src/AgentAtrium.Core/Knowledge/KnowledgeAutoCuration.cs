using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Why the supervisor ran an orchestrator knowledge-curation step. The trigger is decided by the
/// deterministic outer loop, never by a prompt that asks an agent to keep going.
/// </summary>
public enum KnowledgeAutoCurationTrigger
{
    /// <summary>A reviewed task was merged and reached <see cref="WorkItemStatus.Done"/>.</summary>
    TaskCompleted = 0,

    /// <summary>An orchestrator goal closed without code review (for example already done).</summary>
    GoalCompleted = 1,

    /// <summary>A reviewer rejected a run. Rejections are the strongest source of a durable lesson.</summary>
    ReviewRejected = 2
}

/// <summary>One reviewer finding reduced to the fields an auto-curated guideline may cite.</summary>
public sealed record KnowledgeAutoCurationFinding(
    string File,
    int? Line,
    string Severity,
    string Message)
{
    public string Location => Line is { } line ? $"{File}:{line}" : File;
}

/// <summary>
/// The persisted evidence one orchestrator knowledge-curation step may read. Every id comes from
/// the supervisor; none is supplied by model text.
/// </summary>
public sealed record KnowledgeAutoCurationRequest
{
    public required Guid ProjectId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? RunId { get; init; }

    /// <summary>The role of the run that produced the evidence, when there is one.</summary>
    public Guid? RoleId { get; init; }

    public required string TaskTitle { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? RunSummary { get; init; }
    public string? ReviewerFeedback { get; init; }
    public IReadOnlyList<KnowledgeAutoCurationFinding> Findings { get; init; } = [];
    public KnowledgeAutoCurationTrigger Trigger { get; init; } = KnowledgeAutoCurationTrigger.TaskCompleted;
}

/// <summary>
/// One bounded guideline document proposed by the orchestrator step. The auto-curator validates
/// this shape before it writes an active <see cref="KnowledgeDocument"/> row; a malformed or
/// oversized guideline is skipped and never fails the run.
/// </summary>
public sealed record KnowledgeAutoCurationGuideline
{
    public required string Key { get; init; }
    public required KnowledgeScope Scope { get; init; }
    public Guid? RoleId { get; init; }
    public required string Title { get; init; }
    public IReadOnlyList<string> Bullets { get; init; } = [];
}

/// <summary>A bounded structured proposal from the orchestrator step.</summary>
public sealed record KnowledgeAutoCurationProposal
{
    public IReadOnlyList<KnowledgeAutoCurationGuideline> Guidelines { get; init; } = [];
}

/// <summary>What one validation-and-publish pass did. A skipped guideline never throws.</summary>
public sealed record KnowledgeAutoCurationResult(
    int PublishedCount,
    int UnchangedCount,
    int SkippedCount,
    IReadOnlyList<Guid> DocumentIds,
    IReadOnlyList<string> SkippedKeys)
{
    public static KnowledgeAutoCurationResult None { get; } = new(0, 0, 0, [], []);
}

/// <summary>The stable keys and canonical role names the trusted auto-curator owns.</summary>
public static class KnowledgeAutoCuratorKeys
{
    public const string ProjectGuidelines = "project-guidelines";
    public const string ProgrammerGuidelines = "role-guidelines-programmer";
    public const string ReviewerGuidelines = "role-guidelines-reviewer";
    public const string OrchestratorGuidelines = "role-guidelines-orchestrator";

    /// <summary>The only role names for which the auto-curator maintains a role guideline.</summary>
    public static IReadOnlyList<string> CanonicalRoleNames { get; } =
        ["Programmer", "Reviewer", "Orchestrator"];

    /// <summary>The stable key for a canonical role name, or null for any other role.</summary>
    public static string? RoleKey(string? roleName) => roleName?.Trim().ToLowerInvariant() switch
    {
        "programmer" => ProgrammerGuidelines,
        "reviewer" => ReviewerGuidelines,
        "orchestrator" => OrchestratorGuidelines,
        _ => null
    };

    /// <summary>True when a key belongs to the trusted auto-curator path.</summary>
    public static bool IsOwned(string? key) =>
        string.Equals(key, ProjectGuidelines, StringComparison.Ordinal) ||
        string.Equals(key, ProgrammerGuidelines, StringComparison.Ordinal) ||
        string.Equals(key, ReviewerGuidelines, StringComparison.Ordinal) ||
        string.Equals(key, OrchestratorGuidelines, StringComparison.Ordinal);

    /// <summary>
    /// The auto-curated project brief is pinned so every task in the project, including unrelated
    /// tasks and the reviewer/orchestrator prompts, receives it without relying on task overlap.
    /// </summary>
    public static bool IsPinnedGuideline(string? key) =>
        string.Equals(key, ProjectGuidelines, StringComparison.Ordinal);

    /// <summary>
    /// Tags the trusted path keeps on an auto-curated guideline. The project brief carries review
    /// failure guidance, so it is tagged as such for the reviewer's review-failure selection path;
    /// human-added tags on the current active row are preserved alongside this set.
    /// </summary>
    public static IReadOnlyList<string> DefaultTags(string? key) =>
        IsPinnedGuideline(key) ? [KnowledgeCaps.ReviewFailureTag] : [];

    /// <summary>The human-facing title for one owned key.</summary>
    public static string TitleFor(string key) => key switch
    {
        ProjectGuidelines => "Project guidelines",
        ProgrammerGuidelines => "Programmer guidelines",
        ReviewerGuidelines => "Reviewer guidelines",
        OrchestratorGuidelines => "Orchestrator guidelines",
        _ => "Guidelines"
    };
}

/// <summary>Bounds and the kill switch for the trusted orchestrator auto-curator.</summary>
public sealed class KnowledgeAutoCurationOptions
{
    public const string SectionName = "Knowledge:AutoCurator";

    /// <summary>
    /// When false the supervisor performs no auto-curation step. The human proposal and approval
    /// paths are unaffected. Enabled by default because this is the one deliberate trusted write
    /// path, but an operator can disable it without a code change.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Maximum UTF-8 body size of one auto-curated guideline. Longer candidates are skipped.</summary>
    public int MaxBodyBytes { get; set; } = 4 * 1024;

    /// <summary>Maximum number of bullets in one guideline. A larger proposal is skipped.</summary>
    public int MaxBullets { get; set; } = 12;

    /// <summary>Maximum characters in one normalized bullet.</summary>
    public int MaxBulletLength { get; set; } = 320;

    /// <summary>Maximum reviewer findings copied into one curation step.</summary>
    public int MaxFindings { get; set; } = 6;

    /// <summary>Maximum number of guideline documents one publish pass may write.</summary>
    public int MaxDocumentsPerPass { get; set; } = 4;
}

/// <summary>
/// The trusted Orchestrator auto-curator. It is the only non-human writer allowed to activate
/// project- and role-scoped guideline documents, and it is deliberately narrower than the general
/// knowledge proposal path: it may only write the stable guideline keys, it never approves a
/// <see cref="KnowledgeEntry"/> proposal, and every write is bounded, secret-scanned and
/// supersede-linked.
/// </summary>
public interface IKnowledgeAutoCurator
{
    /// <summary>
    /// Builds a bounded guideline proposal from persisted task/run/review evidence and publishes
    /// the valid documents. A malformed, secret-bearing or oversized document is skipped; the
    /// call never throws to the supervisor.
    /// </summary>
    Task<KnowledgeAutoCurationResult> CurateAsync(
        KnowledgeAutoCurationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and publishes a structured orchestrator proposal. Only the stable guideline keys
    /// are accepted. Superseding keeps the previous active row as history.
    /// </summary>
    Task<KnowledgeAutoCurationResult> PublishAsync(
        Guid projectId,
        KnowledgeAutoCurationProposal proposal,
        CancellationToken cancellationToken = default);
}
