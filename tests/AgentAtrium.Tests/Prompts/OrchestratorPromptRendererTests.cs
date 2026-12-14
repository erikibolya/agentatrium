using AgentAtrium.Core.Prompts;
using Xunit.Abstractions;

namespace AgentAtrium.Tests.Prompts;

/// <summary>The orchestrator prompt is the contract for work and no-work decisions.</summary>
public sealed class OrchestratorPromptRendererTests(ITestOutputHelper output)
{
    [Fact]
    public void Render_IncludesExistingWorkAndTheNoWorkDispositionContract()
    {
        var prompt = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.atrium/worktrees/goal",
            TaskTitle = "Add the health endpoint",
            TaskDescription = "Expose /healthz.",
            AcceptanceCriteria = "It returns 200.",
            Roles =
            [
                new OrchestratorRoleOption("Programmer", "Writes code."),
                new OrchestratorRoleOption("QA", "Tests behaviour.")
            ],
            ExistingTasks =
            [
                "[Done] Health endpoint",
                "[Review] Health endpoint tests"
            ]
        });

        Assert.Contains("# Goal: Add the health endpoint", prompt);
        Assert.Contains("[Done] Health endpoint", prompt);
        Assert.Contains("[Review] Health endpoint tests", prompt);
        Assert.Contains("already_done", prompt);
        Assert.Contains("duplicate", prompt);
        Assert.Contains("blocked", prompt);
        Assert.Contains("\"disposition\":\"already_done\"", prompt);
        Assert.Contains("evidence", prompt);
        Assert.Contains("Programmer", prompt);
        Assert.Contains("QA", prompt);
    }

    [Fact]
    public void Render_WithoutExistingTasks_StillExplainsTheDuplicateCheck()
    {
        var prompt = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")]
        });

        Assert.Contains("No task titles were supplied", prompt);
        Assert.Contains("already_done", prompt);
    }

    [Fact]
    public void Render_CzechOutputLanguage_CarriesTheCzechDirective()
    {
        var prompt = Render("cs");
        output.WriteLine(prompt);

        // The directive names every prose field the plan owns, while the plan schema, its
        // disposition values and the assigned role identifiers stay the English contract.
        Assert.Contains("## Output language", prompt);
        Assert.Contains("in Czech (čeština)", prompt);
        Assert.Contains("task title", prompt);
        Assert.Contains("description", prompt);
        Assert.Contains("acceptance criteria", prompt);
        Assert.Contains("review summary", prompt);
        Assert.Contains("findings", prompt);
        Assert.Contains("run summary", prompt);
        Assert.Contains("Write code, identifiers, log lines, commands and file paths unchanged.", prompt);
        Assert.Contains("\"disposition\":\"work\"", prompt);
        Assert.Contains("\"tasks\":[{\"role\":\"Programmer\",\"title\":", prompt);
        Assert.Contains("\"description\":", prompt);
        Assert.Contains("\"acceptanceCriteria\":", prompt);
        Assert.Contains("\"priority\":2", prompt);
        Assert.Contains("\"maxAttempts\":3", prompt);
        Assert.Contains("- Programmer: Writes code.", prompt);
        Assert.DoesNotContain("\"role\":\"Programátor\"", prompt);
    }

    [Fact]
    public void Render_EnglishOutputLanguage_CarriesTheEnglishDirective()
    {
        var prompt = Render("en");

        Assert.Contains("## Output language", prompt);
        Assert.Contains("in English.", prompt);
    }

    [Fact]
    public void Render_WithoutOutputLanguage_KeepsThePlanSchemaUnchanged()
    {
        var prompt = Render(null);

        Assert.DoesNotContain("## Output language", prompt);
        Assert.Contains("\"disposition\":\"work\"", prompt);
    }

    [Fact]
    public void Render_WithRetryGuidance_AddsAnIsolatedHumanAdviceSectionThatCannotBypassTheOutputContract()
    {
        var prompt = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")],
            RetryGuidance = "The last plan ignored the existing health endpoint. Check it before planning.",
            RetryGuidanceActor = "human"
        });

        output.WriteLine(prompt);
        Assert.Contains("## Human guidance for this retry", prompt);
        Assert.Contains("The last plan ignored the existing health endpoint.", prompt);
        Assert.Contains("Provided by: human", prompt);
        Assert.Contains("does not change the goal, its acceptance criteria, the plan schema", prompt);
        Assert.Contains("never permission to skip them", prompt);
        Assert.Contains("the goal and the output contract still win", prompt);

        // The advice is fenced and sits before the output contract, so it cannot be confused with
        // the goal or read as permission to change the plan schema.
        var guidanceStart = prompt.IndexOf("## Human guidance for this retry", StringComparison.Ordinal);
        var contractStart = prompt.IndexOf("## Output contract", StringComparison.Ordinal);
        Assert.True(guidanceStart > 0);
        Assert.True(contractStart > guidanceStart);
        var fenceStart = prompt.IndexOf("```", guidanceStart, StringComparison.Ordinal);
        Assert.True(fenceStart > guidanceStart);
        Assert.True(fenceStart < prompt.IndexOf("The last plan ignored", StringComparison.Ordinal));
        Assert.Contains("\"disposition\":\"work\"", prompt);
    }

    [Fact]
    public void Render_WithoutRetryGuidance_IsByteIdenticalToThePreGuidancePrompt()
    {
        var withoutProperty = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")]
        });
        var explicitlyNull = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")],
            RetryGuidance = null,
            RetryGuidanceActor = null
        });

        Assert.Equal(withoutProperty, explicitlyNull);
        Assert.DoesNotContain("## Human guidance for this retry", withoutProperty);
    }

    [Fact]
    public void Render_WithRetryGuidance_RedactsSecrets()
    {
        var prompt = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")],
            RetryGuidance = "Use token=super-secret-value when probing the endpoint.",
            RetryGuidanceActor = "human"
        });

        Assert.Contains("token=[redacted]", prompt);
        Assert.DoesNotContain("super-secret-value", prompt);
        Assert.Contains("when probing the endpoint", prompt);
    }

    private static string Render(string? outputLanguage) =>
        OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "/repo",
            WorktreePath = "/repo/.worktree",
            TaskTitle = "One goal",
            TaskDescription = "Do it.",
            AcceptanceCriteria = "It is done.",
            Roles = [new OrchestratorRoleOption("Programmer", "Writes code.")],
            OutputLanguage = outputLanguage
        });
}
