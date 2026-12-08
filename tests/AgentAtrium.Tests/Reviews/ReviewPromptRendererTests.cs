using AgentAtrium.Core.Reviews;
using Xunit.Abstractions;

namespace AgentAtrium.Tests.Reviews;

public sealed class ReviewPromptRendererTests(ITestOutputHelper output)
{
    [Fact]
    public void Render_IncludesTaskEvidenceSchemaAndReadOnlyConstraint()
    {
        var prompt = Render();

        Assert.Contains("# Review: Add the review gate", prompt);
        Assert.Contains("You are the Reviewer.", prompt);
        Assert.Contains("read-only", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not edit, create or delete files.", prompt);
        Assert.Contains("## Acceptance criteria", prompt);
        Assert.Contains("The human approves the merge.", prompt);
        Assert.Contains("abc123", prompt);
        Assert.Contains("atrium/task-1", prompt);
        Assert.Contains("src/AgentAtrium.Web/Program.cs | 4 ++--", prompt);
        Assert.Contains("dotnet test AgentAtrium.slnx", prompt);
        Assert.Contains("Exit code: 0", prompt);
        Assert.Contains("\"verdict\": \"approve\" | \"reject\"", prompt);
        Assert.Contains("\"severity\": \"blocker\" | \"major\" | \"minor\" | \"nit\"", prompt);
        Assert.Contains("Return exactly one JSON object", prompt);
        Assert.Contains("reject and say what is missing", prompt);
    }

    [Fact]
    public void Render_IsByteIdenticalForTheSameInput()
    {
        var first = Render();
        var second = Render();

        Assert.Equal(first, second);
        Assert.DoesNotContain("\r", first);
    }

    [Fact]
    public void Render_LongDiffAndVerifyOutput_AreBounded()
    {
        var input = Input() with
        {
            DiffStat = new string('d', ReviewPromptRenderer.DiffStatLimit + 500),
            VerifyStdout = new string('o', ReviewPromptRenderer.VerifyOutputLimit + 500),
            VerifyStderr = new string('e', ReviewPromptRenderer.VerifyOutputLimit + 500)
        };

        var prompt = ReviewPromptRenderer.Render(input);

        Assert.Contains("[truncated: showing the last", prompt);
        Assert.True(prompt.Length < 20_000, $"The prompt was {prompt.Length} characters.");
    }

    [Fact]
    public void Render_MissingRequiredProjectField_Throws()
    {
        var input = Input() with { WorktreePath = "  " };

        Assert.Throws<ArgumentException>(() => ReviewPromptRenderer.Render(input));
    }

    [Fact]
    public void Render_RejectsAttemptBelowOne()
    {
        var input = Input() with { Attempt = 0 };

        Assert.Throws<ArgumentOutOfRangeException>(() => ReviewPromptRenderer.Render(input));
    }

    [Fact]
    public void Render_CzechOutputLanguage_CarriesTheCzechDirective()
    {
        var prompt = ReviewPromptRenderer.Render(Input() with { OutputLanguage = "cs" });
        output.WriteLine(prompt);

        Assert.Contains("## Output language", prompt);
        Assert.Contains("in Czech (čeština)", prompt);
        Assert.Contains("review summary", prompt);
        Assert.Contains("findings", prompt);
        Assert.Contains("task title", prompt);
        Assert.Contains("Write code, identifiers, log lines, commands and file paths unchanged.", prompt);
        Assert.Contains("## Verdict", prompt);
    }

    [Fact]
    public void Render_EnglishOutputLanguage_CarriesTheEnglishDirective()
    {
        var prompt = ReviewPromptRenderer.Render(Input() with { OutputLanguage = "en" });

        Assert.Contains("## Output language", prompt);
        Assert.Contains("in English.", prompt);
    }

    private static string Render() => ReviewPromptRenderer.Render(Input());

    private static ReviewPromptInput Input() => new()
    {
        ProjectName = "AgentAtrium",
        RepositoryPath = "D:/dev/AgentAtrium",
        BaseBranch = "dev",
        WorktreePath = "D:/dev/AgentAtrium/.atrium/worktrees/1",
        TaskTitle = "Add the review gate",
        TaskDescription = "A successful run stays in Review until a human decides.",
        AcceptanceCriteria = "The reviewer verdict is persisted. The human approves the merge.",
        Attempt = 1,
        CommitSha = "abc123",
        BranchName = "atrium/task-1",
        DiffStat = "src/AgentAtrium.Web/Program.cs | 4 ++--",
        RunSummary = "Added the review gate.",
        VerifyCommand = "dotnet test AgentAtrium.slnx",
        VerifyExitCode = 0,
        VerifyDurationMs = 1234,
        VerifyStdout = "Passed!",
        VerifyStderr = string.Empty
    };
}
