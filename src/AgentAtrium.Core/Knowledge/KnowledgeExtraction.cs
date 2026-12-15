namespace AgentAtrium.Core.Knowledge;

/// <summary>Which durable event triggered a post-run extraction pass.</summary>
public enum KnowledgeExtractionPhase
{
    /// <summary>The builder run was marked Succeeded and the task moved to Review.</summary>
    RunSucceeded = 0,

    /// <summary>The reviewer persisted a verdict; the task state machine has not decided yet.</summary>
    ReviewVerdict = 1
}

/// <summary>One reviewer finding, reduced to what a knowledge proposal needs.</summary>
public sealed record KnowledgeExtractionFinding(
    string File,
    int? Line,
    string Severity,
    string Message)
{
    public string Location => Line is { } line ? $"{File}:{line}" : File;
}

/// <summary>
/// The persisted facts a post-run extraction pass may read. The extractor never invents a source
/// link: every proposal carries the triggering task and run, and the role comes from the task.
/// </summary>
public sealed record KnowledgeExtractionRequest
{
    public required Guid ProjectId { get; init; }
    public required Guid TaskId { get; init; }
    public required Guid RunId { get; init; }
    public Guid? RoleId { get; init; }
    public required string TaskTitle { get; init; }
    public string? RunSummary { get; init; }
    public string? DiffStat { get; init; }
    public string? ReviewerFeedback { get; init; }
    public IReadOnlyList<KnowledgeExtractionFinding> Findings { get; init; } = [];
    public KnowledgeExtractionPhase Phase { get; init; } = KnowledgeExtractionPhase.RunSucceeded;
}

/// <summary>What one extraction pass did. A re-run over the same run proposes nothing new.</summary>
public sealed record KnowledgeExtractionResult(
    int ProposedCount,
    int SkippedCount,
    IReadOnlyList<Guid> EntryIds)
{
    public static KnowledgeExtractionResult None { get; } = new(0, 0, []);
}

/// <summary>
/// Configuration for deterministic post-run knowledge extraction. Disabled by default so a fresh
/// installation never fills the curation inbox until an operator opts in.
/// </summary>
public sealed class KnowledgeExtractionOptions
{
    public const string SectionName = "Knowledge:Extraction";

    /// <summary>When false no proposal is derived from a run or a reviewer verdict.</summary>
    public bool Enabled { get; set; }

    /// <summary>Upper bound on proposals created by one extraction pass.</summary>
    public int MaxProposalsPerRun { get; set; } = 8;
}

/// <summary>
/// Derives Proposed knowledge entries from successful runs and reviewer verdicts. The extractor is
/// deterministic, never activates anything, and is idempotent for a given project/task/run pair.
/// </summary>
public interface IKnowledgeProposalExtractor
{
    Task<KnowledgeExtractionResult> ExtractAsync(
        KnowledgeExtractionRequest request,
        CancellationToken cancellationToken = default);
}
