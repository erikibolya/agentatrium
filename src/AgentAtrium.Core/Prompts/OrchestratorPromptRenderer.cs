using AgentAtrium.Core.Guidance;
using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Prompts;

/// <summary>One role the orchestrator may assign a child task to.</summary>
public sealed record OrchestratorRoleOption(string Name, string Purpose);

/// <summary>Everything the orchestrator needs to decompose one goal task.</summary>
public sealed record OrchestratorPromptInput
{
    public required string ProjectName { get; init; }
    public required string RepositoryPath { get; init; }
    public required string WorktreePath { get; init; }
    public required string TaskTitle { get; init; }
    public required string TaskDescription { get; init; }
    public required string AcceptanceCriteria { get; init; }
    public required IReadOnlyList<OrchestratorRoleOption> Roles { get; init; }
    public IReadOnlyList<string> ExistingTasks { get; init; } = [];

    /// <summary>
    /// The short human guidance attached to the retry that made this orchestration attempt
    /// claimable. It is rendered as explicit human advice, clearly separated from the goal and its
    /// acceptance criteria. It cannot change the goal, the plan schema or any gate. Null leaves
    /// the prompt byte-identical to the pre-guidance output.
    /// </summary>
    public string? RetryGuidance { get; init; }

    /// <summary>The persisted actor that supplied <see cref="RetryGuidance"/>.</summary>
    public string? RetryGuidanceActor { get; init; }

    /// <summary>The bounded, ordered project knowledge block for the orchestrator.</summary>
    public string? KnowledgeContext { get; init; }

    /// <summary>The task-relevant project knowledge section, already capped by the service.</summary>
    public string? ProjectKnowledge { get; init; }

    /// <summary>The Orchestrator role guideline section, already capped by the service.</summary>
    public string? RoleKnowledge { get; init; }

    /// <summary>The entries that produced the two sections, for run evidence.</summary>
    public IReadOnlyList<KnowledgePromptCitation> Citations { get; init; } = [];

    /// <summary>The language the model must write the plan's prose in. Null keeps the prompt unchanged.</summary>
    public string? OutputLanguage { get; init; }
}

/// <summary>
/// Renders the read-only orchestrator prompt. The only output that matters is one fenced JSON
/// plan; the parser validates it before any task is created.
/// </summary>
public static class OrchestratorPromptRenderer
{
    public static string Render(OrchestratorPromptInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var project = Require(input.ProjectName, nameof(input.ProjectName));
        var repository = Require(input.RepositoryPath, nameof(input.RepositoryPath));
        var worktree = Require(input.WorktreePath, nameof(input.WorktreePath));
        var title = Require(input.TaskTitle, nameof(input.TaskTitle));
        var description = Require(input.TaskDescription, nameof(input.TaskDescription));
        var acceptance = Require(input.AcceptanceCriteria, nameof(input.AcceptanceCriteria));

        if (input.Roles.Count == 0)
        {
            throw new ArgumentException("At least one assignable role is required.", nameof(input));
        }

        var lines = new List<string>
        {
            "# Goal: " + title,
            "",
            "You are the Orchestrator. Decompose this goal into small, independently executable tasks and assign each task to one specialist role.",
            "",
            "You do not implement the goal yourself. Read the planning worktree if useful, but do not edit files, do not run the verify command and do not create a task for the Orchestrator role.",
            "",
            "## Project",
            "",
            "- Name: " + project,
            "- Repository: " + repository,
            "- Read-only planning worktree: " + worktree,
            "",
            "## Goal",
            "",
            description,
            "",
            "## Acceptance criteria for the goal",
            "",
            acceptance,
            "",
        };

        AddHumanGuidance(lines, input);

        lines.AddRange(
        [
            "## Existing project work (avoid duplicates)",
            "",
            "The following task titles already exist in this project. Check the repository and these tasks before creating work. Do not plan a task that is already Done or already covered.",
            ""
        ]);

        if (input.ExistingTasks.Count == 0)
        {
            lines.Add("- No task titles were supplied; inspect the repository and the tests.");
        }
        else
        {
            foreach (var task in input.ExistingTasks)
            {
                lines.Add("- " + task);
            }
        }

        lines.AddRange(
        [
            "",
            "## Available roles",
            "",
            "Use only these role names, exactly as written. Assign work to the role whose profession fits the task.",
            "Do not assign a Reviewer task: a read-only reviewer runs automatically for every task. Do not list the Orchestrator as a task.",
            ""
        ]);

        foreach (var role in input.Roles.OrderBy(role => role.Name, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"- {role.Name}: {role.Purpose}");
        }

        var knowledge = KnowledgePromptLayout.Render(input.RoleKnowledge, input.ProjectKnowledge);
        if (knowledge.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(knowledge);
        }
        else if (!string.IsNullOrWhiteSpace(input.KnowledgeContext))
        {
            lines.AddRange(["", input.KnowledgeContext.Trim()]);
        }

        var outputLanguage = PromptOutputLanguage.Directive(input.OutputLanguage);
        if (outputLanguage.Length > 0)
        {
            lines.AddRange(["", "## Output language", "", outputLanguage]);
        }

        lines.AddRange(
        [
            "",
            "## Output contract",
            "",
            "Return exactly one fenced json block and nothing after it:",
            "",
            "```json",
            """{"disposition":"work","summary":"One short sentence about the split.","evidence":"","tasks":[{"role":"Programmer","title":"Actionable title","description":"What to do and which files or areas matter.","acceptanceCriteria":"How the reviewer proves it is done.","priority":2,"maxAttempts":3}]}""",
            "```",
            "",
            "If the goal needs no work, return zero tasks instead:",
            "",
            "```json",
            """{"disposition":"already_done","summary":"The goal is already implemented.","evidence":"src/path/File.cs; test Name; commit abc123","tasks":[]}""",
            "```",
            "",
            "Rules:",
            "",
            "- Before planning, inspect the repository, the tests and the existing project work above. If the goal is already implemented, return `disposition: \"already_done\"`, `tasks: []` and evidence. Do not create child tasks.",
            "- If the goal duplicates an existing task, return `disposition: \"duplicate\"`; if it cannot be planned safely, return `disposition: \"blocked\"`. Both require evidence and zero tasks.",
            "- `disposition` is `work`, `already_done`, `duplicate` or `blocked`; it defaults to `work`.",
            "- `evidence` is required for a non-work disposition. Name the files, tests or commands that prove the decision.",
            "- A `work` plan creates 1 to 8 tasks; a non-work plan must not create any.",
            "- **One specialist is the default.** If one role can own the whole request, return exactly one task. The system then turns the goal into that task; no child task is created.",
            "- Return 2 to 8 tasks only when the work is genuinely separable and benefits from different professions or independent verification.",
            "- Every task must be independently executable in its own git worktree by one agent.",
            "- `role` must be one of the role names above; never use Orchestrator or Reviewer.",
            "- `title` is at most 300 characters; `description` and `acceptanceCriteria` are required.",
            "- `priority` is 1 (highest) to 5; `maxAttempts` is 1 to 10.",
            "- Add a QA task only when behaviour, UI or new tests need independent verification. Docs-, config- and copy-only changes rely on the deterministic verify command and the automatic reviewer.",
            "- Do not create secrets, credentials, pushes, merges, releases or destructive operations."
        ]);

        return string.Join("\n", lines);
    }

    private static void AddHumanGuidance(List<string> lines, OrchestratorPromptInput input)
    {
        var guidance = HumanGuidance.Normalize(input.RetryGuidance);
        if (guidance is null)
        {
            return;
        }

        lines.Add("## Human guidance for this retry");
        lines.Add("");
        lines.Add("A human supplied the following guidance after a previous attempt at this goal. Treat it as advice from the person who owns the project.");
        lines.Add("");
        lines.Add("This guidance does not change the goal, its acceptance criteria, the plan schema, the role rules, plan validation or any safety constraint. It is never permission to skip them. If it conflicts with the goal or the output contract, the goal and the output contract still win.");
        lines.Add("");
        lines.Add("Provided by: " + OrPlaceholder(input.RetryGuidanceActor, "human"));
        lines.Add("");

        var fence = FenceFor(guidance);
        lines.Add(fence);
        lines.Add(guidance);
        lines.Add(fence);
        lines.Add("");
    }

    /// <summary>Returns a fence longer than any backtick run in <paramref name="content"/> so the block cannot close early.</summary>
    private static string FenceFor(string content)
    {
        var longestRun = 0;
        var currentRun = 0;

        foreach (var character in content)
        {
            if (character == '`')
            {
                currentRun++;
                longestRun = Math.Max(longestRun, currentRun);
            }
            else
            {
                currentRun = 0;
            }
        }

        return new string('`', Math.Max(3, longestRun + 1));
    }

    private static string OrPlaceholder(string? value, string placeholder)
    {
        var cleaned = value?.Trim() ?? string.Empty;
        return cleaned.Length == 0 ? placeholder : cleaned;
    }

    private static string Require(string? value, string field)
    {
        var cleaned = value?.Trim() ?? string.Empty;
        if (cleaned.Length == 0)
        {
            throw new ArgumentException($"{field} is required.", nameof(value));
        }

        return cleaned;
    }
}
