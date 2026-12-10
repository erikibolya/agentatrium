using AgentAtrium.Core.Design;
using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Prompts;

/// <summary>
/// Everything the supervisor knows about one task run at prompt time.
/// The renderer treats these values as immutable; nothing here is looked up or inferred.
/// </summary>
public sealed record TaskPromptInput
{
    public required string ProjectName { get; init; }

    public required string RepositoryPath { get; init; }

    public required string BaseBranch { get; init; }

    public required string WorktreePath { get; init; }

    /// <summary>The ignored folder where the builder writes screenshots and manifest.json.</summary>
    public required string EvidencePath { get; init; }

    public required string TaskTitle { get; init; }

    public required string TaskDescription { get; init; }

    public required string AcceptanceCriteria { get; init; }

    /// <summary>The project verify command, or <c>null</c> when the project has none.</summary>
    public string? VerifyCommand { get; init; }

    /// <summary>The attempt number for the run that receives this prompt. The first attempt is 1.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>Why the previous attempt did not pass. Rendered only when <see cref="Attempt"/> is greater than 1.</summary>
    public string? PreviousFailureReason { get; init; }

    /// <summary>Previous verify stderr or reviewer feedback. Rendered verbatim as a UTF-8 4 KB tail only when <see cref="Attempt"/> is greater than 1.</summary>
    public string? PreviousFeedback { get; init; }

    /// <summary>
    /// The short human guidance attached to the retry that made this attempt claimable. It is
    /// rendered as explicit human advice, clearly separated from the task and its acceptance
    /// criteria, and it cannot change the goal or bypass any gate. Null leaves the prompt
    /// byte-identical to the pre-guidance output.
    /// </summary>
    public string? RetryGuidance { get; init; }

    /// <summary>The persisted actor that supplied <see cref="RetryGuidance"/>.</summary>
    public string? RetryGuidanceActor { get; init; }

    /// <summary>
    /// Extra autonomy guardrails, rendered only for a task linked to an autonomy session. A normal
    /// task leaves this null and its prompt is byte-identical to the pre-autonomy output.
    /// </summary>
    public string? AutonomyRules { get; init; }

    /// <summary>
    /// The already-bounded, already-ordered knowledge block for this project and role. Null or
    /// empty leaves the prompt unchanged. It is the legacy combined form; prefer the per-scope
    /// <see cref="ProjectKnowledge"/> and <see cref="RoleKnowledge"/> sections.
    /// </summary>
    public string? KnowledgeContext { get; init; }

    /// <summary>
    /// The task-relevant project knowledge section, already capped by the knowledge service. Null
    /// or empty adds no project section and leaves the prompt otherwise unchanged.
    /// </summary>
    public string? ProjectKnowledge { get; init; }

    /// <summary>
    /// The role guideline section, already capped by the knowledge service. Two agents that hold
    /// the same role receive the identical block.
    /// </summary>
    public string? RoleKnowledge { get; init; }

    /// <summary>
    /// The entries that produced <see cref="ProjectKnowledge"/> and <see cref="RoleKnowledge"/>.
    /// The supervisor persists them as run evidence; this input only carries the same snapshot so
    /// the caller cannot render a citation for an entry it did not inject.
    /// </summary>
    public IReadOnlyList<KnowledgePromptCitation> Citations { get; init; } = [];

    /// <summary>
    /// The language the model must write task text and the run summary in. Null keeps the prompt
    /// unchanged; the supervisor passes the persisted setting so a normal run is explicit.
    /// </summary>
    public string? OutputLanguage { get; init; }

    /// <summary>
    /// Set only for a design task. The prompt then names the one writable Design Lab folder and
    /// explains that the platform renders the variants instead of running the verify command.
    /// A normal task leaves it null and its prompt is byte-identical to the pre-design output.
    /// </summary>
    public DesignLabPrompt? DesignLab { get; init; }

    /// <summary>
    /// Set only for an implementation task created by an approved design. The prompt then carries
    /// the approved variant contract and the reference copy the executor materialized. A normal
    /// task leaves it null and its prompt is byte-identical to the pre-design output.
    /// </summary>
    public ApprovedDesignContract? ApprovedDesign { get; init; }
}

/// <summary>Design-specific prompt facts derived from the study row.</summary>
public sealed record DesignLabPrompt(string StudyId, string StudyFolder, string AdapterKey, int VariantCount);
