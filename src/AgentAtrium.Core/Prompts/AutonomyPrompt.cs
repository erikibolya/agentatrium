namespace AgentAtrium.Core.Prompts;

/// <summary>
/// Prompt and refusal text shared by the autonomy runner, the orchestrator goal and the specialist
/// prompt. The rules are deterministic and never depend on a model: they are appended to every
/// autonomy-linked task so the agent cannot argue its way past the review boundary.
/// </summary>
public static class AutonomyPrompt
{
    /// <summary>
    /// The normative refusal for a project in Autonomous review mode. The same text is persisted on
    /// the skipped session, returned by the API and shown by the board.
    /// </summary>
    public const string ReviewModeAutonomousMessage =
        "Autonomy is blocked in Autonomous review mode. This project is set to Autonomous review, " +
        "where reviewer-approved work merges without a human. Autonomy sessions require Human review " +
        "mode so every merge waits for you. Switch Review mode to Human in Settings, or cancel this " +
        "session.";

    /// <summary>The guardrails every autonomy-linked run sees.</summary>
    public const string Rules = """
        - Propose exactly one small, independently verifiable improvement for this session.
        - You may fix your own failing tests, verification or CI inside the run.
        - Do not merge, push to main or master, tag, release, rebase shared branches or change
          repository settings.
        - Do not bypass review. Every result is reviewed by a human before it can be merged.
        - Return exactly one specialist task. A multi-task plan is rejected for an autonomy session.
        """;

    /// <summary>Builds the orchestrator goal description for one autonomy proposal.</summary>
    public static string RenderGoalDescription(string objective, string? outputLanguage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);

        var description = $"""
            ## Autonomy session objective

            {objective.Trim()}

            ## Autonomy guardrails

            {Rules}
            """;

        var directive = PromptOutputLanguage.Directive(outputLanguage);
        return directive.Length == 0
            ? description
            : description + "\n\n## Output language\n\n" + directive + "\n";
    }

    /// <summary>Builds the human-facing title for the proposal goal.</summary>
    public static string BuildTitle(string objective)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);

        var firstLine = objective
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?
            .Trim() ?? "Autonomy proposal";
        var title = string.Join(' ', firstLine.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
        title = "Autonomy: " + title;
        return title.Length <= 300 ? title : title[..299] + "…";
    }

    /// <summary>The acceptance criteria placed on the orchestrator goal.</summary>
    public const string AcceptanceCriteria =
        "The orchestrator plans exactly one small, independently verifiable improvement, the " +
        "specialist completes it with tests and green verification, and the result waits for a " +
        "human review decision without a merge or a push to main.";
}
