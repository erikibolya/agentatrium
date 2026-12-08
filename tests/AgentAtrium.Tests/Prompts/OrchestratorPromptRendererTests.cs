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
