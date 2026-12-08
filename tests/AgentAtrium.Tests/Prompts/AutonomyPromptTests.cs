using AgentAtrium.Core.Prompts;

namespace AgentAtrium.Tests.Prompts;

/// <summary>
/// The autonomy prompt is a safety contract: it permits fixing your own failing checks and forbids
/// merging, pushing to main or bypassing review.
/// </summary>
public sealed class AutonomyPromptTests
{
    [Fact]
    public void GoalDescription_AllowsFixingOwnChecks_AndForbidsMergePushMainAndBypassingReview()
    {
        var description = AutonomyPrompt.RenderGoalDescription("Make the board search faster.");

        Assert.Contains("Make the board search faster.", description, StringComparison.Ordinal);
        Assert.Contains("fix your own failing tests, verification or CI", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not merge, push to main", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bypass review", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exactly one specialist task", description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GoalDescription_CzechOutputLanguage_CarriesTheCzechDirective()
    {
        var description = AutonomyPrompt.RenderGoalDescription("Zrychlit hledání.", "cs");

        Assert.Contains("## Output language", description, StringComparison.Ordinal);
        Assert.Contains("in Czech (čeština)", description, StringComparison.Ordinal);
        Assert.Contains("task title", description, StringComparison.Ordinal);
    }

    [Fact]
    public void GoalDescription_EnglishOutputLanguage_CarriesTheEnglishDirective()
    {
        var description = AutonomyPrompt.RenderGoalDescription("Speed up search.", "en");

        Assert.Contains("## Output language", description, StringComparison.Ordinal);
        Assert.Contains("in English.", description, StringComparison.Ordinal);
    }

    [Fact]
    public void GoalDescription_WithoutLanguage_KeepsTheDescriptionUnchanged()
    {
        var description = AutonomyPrompt.RenderGoalDescription("Speed up search.");

        Assert.DoesNotContain("## Output language", description, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskPrompt_WithAutonomyRules_RendersTheGuardrails_AndANormalPromptDoesNot()
    {
        var normal = TaskPromptRenderer.Render(Input(null));
        var autonomy = TaskPromptRenderer.Render(Input(AutonomyPrompt.Rules));

        Assert.DoesNotContain("## Autonomy guardrails", normal, StringComparison.Ordinal);
        Assert.Contains("## Autonomy guardrails", autonomy, StringComparison.Ordinal);
        Assert.Contains("fix your own failing tests", autonomy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not merge, push to main", autonomy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bypass review", autonomy, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildTitle_PrefixesTheObjectiveAndCapsTheLength()
    {
        var title = AutonomyPrompt.BuildTitle("  Improve   the board\nDetails.");

        Assert.Equal("Autonomy: Improve the board", title);
        Assert.True(AutonomyPrompt.BuildTitle(new string('x', 400)).Length <= 300);
    }

    [Fact]
    public void ReviewModeRefusal_IsTheExactNormativeMessage()
    {
        Assert.Contains(
            "Autonomy is blocked in Autonomous review mode.",
            AutonomyPrompt.ReviewModeAutonomousMessage,
            StringComparison.Ordinal);
        Assert.Contains(
            "Switch Review mode to Human",
            AutonomyPrompt.ReviewModeAutonomousMessage,
            StringComparison.Ordinal);
    }

    private static TaskPromptInput Input(string? autonomyRules) => new()
    {
        ProjectName = "AgentAtrium",
        RepositoryPath = "/repo",
        BaseBranch = "dev",
        WorktreePath = "/repo/.worktree",
        EvidencePath = "/repo/.evidence",
        TaskTitle = "One task",
        TaskDescription = "Do one small thing.",
        AcceptanceCriteria = "It is done.",
        VerifyCommand = "dotnet test",
        AutonomyRules = autonomyRules
    };
}
