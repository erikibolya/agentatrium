using System.Globalization;
using System.Text;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Prompts;

namespace AgentAtrium.Core.Reviews;

/// <summary>
/// Everything the reviewer is allowed to see. It is copied from persisted run evidence, so the
/// prompt is a pure function of durable state and cannot drift from what the board shows.
/// </summary>
public sealed record ReviewPromptInput
{
    public required string ProjectName { get; init; }
    public required string RepositoryPath { get; init; }
    public required string BaseBranch { get; init; }
    public required string WorktreePath { get; init; }

    /// <summary>The optional in-worktree screenshot folder the builder was asked to fill.</summary>
    public string? EvidencePath { get; init; }

    public required string TaskTitle { get; init; }
    public required string TaskDescription { get; init; }
    public required string AcceptanceCriteria { get; init; }
    public required int Attempt { get; init; }
    public string? CommitSha { get; init; }

    /// <summary>The bounded, ordered knowledge block for this project and reviewer role.</summary>
    public string? KnowledgeContext { get; init; }

    /// <summary>
    /// The project knowledge section, including any review failure patterns tagged for the
    /// project. Already capped by the knowledge service.
    /// </summary>
    public string? ProjectKnowledge { get; init; }

    /// <summary>The reviewer role guideline section, already capped by the knowledge service.</summary>
    public string? RoleKnowledge { get; init; }

    /// <summary>The entries that produced the two sections, for run evidence.</summary>
    public IReadOnlyList<KnowledgePromptCitation> Citations { get; init; } = [];
    public string? BranchName { get; init; }
    public string? DiffStat { get; init; }
    public string? RunSummary { get; init; }
    public string? VerifyCommand { get; init; }
    public int? VerifyExitCode { get; init; }
    public int? VerifyDurationMs { get; init; }
    public string? VerifyStdout { get; init; }
    public string? VerifyStderr { get; init; }

    /// <summary>
    /// The approved design contract for an implementation task created from a Design Studio
    /// variant. Null for every other task and leaves the reviewer prompt unchanged.
    /// </summary>
    public ApprovedDesignContract? ApprovedDesign { get; init; }

    /// <summary>The language the reviewer must write the verdict prose in. Null keeps the prompt unchanged.</summary>
    public string? OutputLanguage { get; init; }
}

/// <summary>
/// Renders the single, deterministic reviewer prompt. It carries the task, acceptance criteria,
/// commit, diff stat and verify evidence, asks for one structured JSON verdict and states the
/// read-only constraint. It never contains timestamps, random values or platform line endings.
/// </summary>
public static class ReviewPromptRenderer
{
    public const int DiffStatLimit = 4000;
    public const int VerifyOutputLimit = 2000;
    public const int TaskTextLimit = 8000;
    public const int SummaryLimit = 2000;

    public static string Render(ReviewPromptInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Attempt < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                input.Attempt,
                "Attempt must be at least 1.");
        }

        var projectName = Require(input.ProjectName, nameof(ReviewPromptInput.ProjectName));
        var repositoryPath = Require(input.RepositoryPath, nameof(ReviewPromptInput.RepositoryPath));
        var baseBranch = Require(input.BaseBranch, nameof(ReviewPromptInput.BaseBranch));
        var worktree = Require(input.WorktreePath, nameof(ReviewPromptInput.WorktreePath));

        var lines = new List<string>
        {
            "# Review: " + OrPlaceholder(input.TaskTitle, "(untitled task)"),
            string.Empty,
            "You are the Reviewer. Read the task, the acceptance criteria and the run evidence below,",
            "then decide whether the work may proceed to the final review decision.",
            string.Empty,
            "You are read-only. Do not edit, create or delete files. Do not commit, merge, rebase, tag,",
            "push or change repository settings. Do not run commands that write to the worktree.",
            string.Empty,
            "## Project",
            string.Empty,
            "- Name: " + projectName,
            "- Repository: " + repositoryPath,
            "- Base branch: " + baseBranch,
            "- Worktree: " + worktree,
            string.Empty,
            "## Task",
            string.Empty,
            CapHead(input.TaskDescription, TaskTextLimit, "(not provided)"),
            string.Empty,
            "## Acceptance criteria",
            string.Empty,
            CapHead(input.AcceptanceCriteria, TaskTextLimit, "(not provided)"),
            string.Empty,
            "## Run evidence",            string.Empty,
            "- Attempt: " + input.Attempt.ToString(CultureInfo.InvariantCulture),
            "- Commit: " + OrPlaceholder(input.CommitSha, "(not recorded)"),
            "- Branch: " + OrPlaceholder(input.BranchName, "(not recorded)"),
            "- Worktree: " + worktree,
            string.Empty,
            "### Agent summary",
            string.Empty,
            CapHead(input.RunSummary, SummaryLimit, "(not recorded)"),
            string.Empty,
            "### Visual evidence",
            string.Empty,
            "The builder may have captured screenshots and captions under:",
            string.Empty,
            OrPlaceholder(input.EvidencePath, "(no evidence path recorded)"),
            string.Empty,
            "Review them when present. For a visible UI change, missing screenshots or captions that do not describe the change are a finding.",
            string.Empty,
            "### Diff stat",
            string.Empty,
            "```",
            Cap(input.DiffStat, DiffStatLimit, "(empty diff)"),
            "```",
            string.Empty,
            "## Verify evidence",
            string.Empty,
            "- Command: " + OrPlaceholder(input.VerifyCommand, "(not configured)"),
            "- Exit code: " + (input.VerifyExitCode?.ToString(CultureInfo.InvariantCulture) ?? "(not recorded)"),
            "- Duration: " + (input.VerifyDurationMs?.ToString(CultureInfo.InvariantCulture) ?? "(not recorded)") + " ms",
            string.Empty,
            "stdout excerpt:",
            string.Empty,
            "```",
            Cap(input.VerifyStdout, VerifyOutputLimit, "(no stdout)"),
            "```",
            string.Empty,
            "stderr excerpt:",
            string.Empty,
            "```",
            Cap(input.VerifyStderr, VerifyOutputLimit, "(no stderr)"),
            "```",
            string.Empty
        };

        var outputLanguage = PromptOutputLanguage.Directive(input.OutputLanguage);
        var knowledge = KnowledgePromptLayout.Render(input.RoleKnowledge, input.ProjectKnowledge);
        if (knowledge.Count > 0)
        {
            lines.AddRange(knowledge);
        }
        else if (!string.IsNullOrWhiteSpace(input.KnowledgeContext))
        {
            lines.Add(input.KnowledgeContext.Trim());
            lines.Add(string.Empty);
        }

        if (input.ApprovedDesign is { } design)
        {
            lines.AddRange(
            [
                "## Approved design contract",
                string.Empty,
                "This implementation implements one approved Design Studio variant. The approved component is the contract; the approved visual direction must survive integration.",
                string.Empty,
                "- Study: `" + design.StudyTitle + "` (`" + design.StudyId.ToString("N") + "`)",
                "- Approved variant: `" + design.VariantName + "` (`" + design.VariantId.ToString("N") + "`)",
                "- Rationale: " + design.VariantRationale,
                "- Component on the design branch: `" + (design.ComponentPath ?? "(not recorded)") + "`",
                "- Approved content hash: `" + design.ContentHash + "`",
                "- Reference copy: `" + design.ReferencePath + "`",
                string.Empty,
                "Reject when the implementation ignores or redesigns the approved direction, when the real data/bindings are missing, or when the final diff still contains any file under `" +
                    ApprovedDesignContract.DesignLabDiffPrefix + "` (the Design Lab wrapper and unselected variants must be removed).",
                string.Empty
            ]);
        }

        if (outputLanguage.Length > 0)
        {
            lines.Add("## Output language");
            lines.Add(string.Empty);
            lines.Add(outputLanguage);
            lines.Add(string.Empty);
        }

        lines.AddRange(
        [
            "## Verdict",
            string.Empty,
            "Return exactly one JSON object and nothing else. Use this schema:",
            string.Empty,
            "```json",
            "{",
            "  \"verdict\": \"approve\" | \"reject\",",
            "  \"summary\": \"one short paragraph with the decision and the evidence behind it\",",
            "  \"findings\": [",
            "    { \"file\": \"relative/path\", \"line\": 1, \"severity\": \"blocker\" | \"major\" | \"minor\" | \"nit\", \"message\": \"what is wrong and what must change\" }",
            "  ],",
            "  \"feedback\": \"actionable feedback for the next attempt; required when verdict is reject\"",
            "}",
            "```",
            string.Empty,
            "Rules:",
            string.Empty,
            "- Approve only when the acceptance criteria are met, the diff is in scope and the verify command exited 0.",
            "- Reject when the work is incomplete, out of scope, unsafe, unverified or the evidence is insufficient.",
            "- A reject must include at least one finding or a non-empty feedback string.",
            "- Keep the summary, findings and feedback concise. Do not paste the whole diff back.",
            "- Never return an approval when you could not inspect the evidence; reject and say what is missing.",
            string.Empty
        ]);

        return string.Join("\n", lines);
    }

    private static string Cap(string? value, int max, string placeholder)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return placeholder;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= max)
        {
            return trimmed;
        }

        // Keep the tail: verify errors and diff summaries usually end with the useful line.
        var start = trimmed.Length - max;
        while (start < trimmed.Length && char.IsLowSurrogate(trimmed[start]))
        {
            start++;
        }

        return "[truncated: showing the last " + (trimmed.Length - start).ToString(CultureInfo.InvariantCulture) +
               " of " + trimmed.Length.ToString(CultureInfo.InvariantCulture) + " characters]\n" +
               trimmed[start..];
    }

    private static string Require(string? value, string fieldName)
    {
        var cleaned = value?.Trim() ?? string.Empty;
        if (cleaned.Length == 0)
        {
            throw new ArgumentException(
                $"ReviewPromptInput.{fieldName} is required and cannot be empty.",
                "input");
        }

        return cleaned;
    }

    private static string OrPlaceholder(string? value, string placeholder)
    {
        var cleaned = value?.Trim() ?? string.Empty;
        return cleaned.Length == 0 ? placeholder : cleaned;
    }

    /// <summary>Keeps the first part of a long task text; the beginning carries the requirement.</summary>
    private static string CapHead(string? value, int max, string placeholder)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return placeholder;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= max)
        {
            return trimmed;
        }

        var length = max;
        while (length > 0 && char.IsHighSurrogate(trimmed[length - 1]))
        {
            length--;
        }

        return trimmed[..length] +
               "\n[truncated: showing the first " + length.ToString(CultureInfo.InvariantCulture) +
               " of " + trimmed.Length.ToString(CultureInfo.InvariantCulture) + " characters]";
    }
}
