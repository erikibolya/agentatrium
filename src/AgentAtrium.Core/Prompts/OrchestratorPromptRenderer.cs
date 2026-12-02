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
            "## Available roles",
            "",
            "Use only these role names, exactly as written. Assign work to the role whose profession fits the task.",
            "Do not assign a Reviewer task: a read-only reviewer runs automatically for every task. Do not list the Orchestrator as a task.",
            ""
        };

        foreach (var role in input.Roles.OrderBy(role => role.Name, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"- {role.Name}: {role.Purpose}");
        }

        lines.AddRange(
        [
            "",
            "## Output contract",
            "",
            "Return exactly one fenced json block and nothing after it:",
            "",
            "```json",
            """{"summary":"One short sentence about the split.","tasks":[{"role":"Programmer","title":"Actionable title","description":"What to do and which files or areas matter.","acceptanceCriteria":"How the reviewer proves it is done.","priority":2,"maxAttempts":3}]}""",
            "```",
            "",
            "Rules:",
            "",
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
