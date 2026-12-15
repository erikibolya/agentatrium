using System.Globalization;
using System.Text;
using AgentAtrium.Core.Prompts;

namespace AgentAtrium.Tests.Prompts;

public sealed class TaskPromptRendererTests
{
    private const string WorktreePath = "D:/dev/AgentAtrium-worktrees/m2-prompt-renderer";
    private const string VerifyCommand = "dotnet test AgentAtrium.slnx";

    [Fact]
    public void Render_AttemptOne_MatchesExactExpectedPrompt()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput());

        Assert.Equal(Normalize("""
            # Task: M2.9 - task prompt renderer

            You are the Builder for one task in one git worktree. Work only inside the worktree, follow the constraints below, and stop when the acceptance criteria are met.

            ## Project

            - Name: AgentAtrium
            - Repository: D:/dev/AgentAtrium
            - Base branch: dev
            - Worktree: D:/dev/AgentAtrium-worktrees/m2-prompt-renderer

            ## Task

            Render a deterministic prompt for one supervisor task run.

            ## Acceptance criteria

            - [ ] The output is stable for identical input.
            - [ ] Attempts after the first include the previous feedback.

            ## Review evidence (visible UI changes)

            If this task changes something a person can see, capture at least one screenshot per changed view at a representative viewport and save it under:

            D:/dev/AgentAtrium-worktrees/m2-prompt-renderer/.agentatrium/evidence

            Write a `manifest.json` next to the images:

            ```json
            {"items":[{"file":"office-1440.png","title":"Office at 1440 px","caption":"What changed and why."}]}
            ```

            Use PNG, JPEG or WebP, at most 20 images and 5 MB per image. The folder is ignored by git; do not commit it. The reviewer and the human see the images with these captions. If the task has no visible change, skip this section.

            ## Verify command

            The supervisor runs the official verify after this run, in this worktree:

            ```
            dotnet test AgentAtrium.slnx
            ```

            Do not run that full project verify yourself in this session. If you need feedback before finishing, run only targeted tests for the files you changed. The supervisor owns the official run, its output and the lock failure classification.

            ## Hard constraints

            - Work only inside the worktree: D:/dev/AgentAtrium-worktrees/m2-prompt-renderer. Do not read or write files outside it.
            - Never push, merge, rebase shared branches, tag or change repository settings.
            - Never commit secrets, .env files, tokens or credentials.
            - Do not run destructive commands.
            - Do not run the full project verify command yourself; the supervisor runs the official verify after the run. Run only targeted tests for the files you changed.
            - Never kill testhosts or any process outside your own worktree. Never run a global process kill; the supervisor sweeps only this worktree before verify.
            - Commit your work with a conventional commit message.
            - End with a short summary: what changed, files touched, tests run, and anything left open.
            """), prompt);
    }

    [Fact]
    public void Render_AttemptTwo_MatchesExactExpectedPrompt()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: "error CS0103: The name 'foo' does not exist in the current context\nBuild FAILED."));

        Assert.Equal(Normalize("""
            # Task: M2.9 - task prompt renderer

            You are the Builder for one task in one git worktree. Work only inside the worktree, follow the constraints below, and stop when the acceptance criteria are met.

            ## Project

            - Name: AgentAtrium
            - Repository: D:/dev/AgentAtrium
            - Base branch: dev
            - Worktree: D:/dev/AgentAtrium-worktrees/m2-prompt-renderer

            ## Task

            Render a deterministic prompt for one supervisor task run.

            ## Acceptance criteria

            - [ ] The output is stable for identical input.
            - [ ] Attempts after the first include the previous feedback.

            ## Previous attempt

            This is attempt 2. The previous attempt did not pass.

            Previous failure reason: verify command exited 1

            Previous feedback:

            ```
            error CS0103: The name 'foo' does not exist in the current context
            Build FAILED.
            ```

            ## Review evidence (visible UI changes)

            If this task changes something a person can see, capture at least one screenshot per changed view at a representative viewport and save it under:

            D:/dev/AgentAtrium-worktrees/m2-prompt-renderer/.agentatrium/evidence

            Write a `manifest.json` next to the images:

            ```json
            {"items":[{"file":"office-1440.png","title":"Office at 1440 px","caption":"What changed and why."}]}
            ```

            Use PNG, JPEG or WebP, at most 20 images and 5 MB per image. The folder is ignored by git; do not commit it. The reviewer and the human see the images with these captions. If the task has no visible change, skip this section.

            ## Verify command

            The supervisor runs the official verify after this run, in this worktree:

            ```
            dotnet test AgentAtrium.slnx
            ```

            Do not run that full project verify yourself in this session. If you need feedback before finishing, run only targeted tests for the files you changed. The supervisor owns the official run, its output and the lock failure classification.

            ## Hard constraints

            - Work only inside the worktree: D:/dev/AgentAtrium-worktrees/m2-prompt-renderer. Do not read or write files outside it.
            - Never push, merge, rebase shared branches, tag or change repository settings.
            - Never commit secrets, .env files, tokens or credentials.
            - Do not run destructive commands.
            - Do not run the full project verify command yourself; the supervisor runs the official verify after the run. Run only targeted tests for the files you changed.
            - Never kill testhosts or any process outside your own worktree. Never run a global process kill; the supervisor sweeps only this worktree before verify.
            - Commit your work with a conventional commit message.
            - End with a short summary: what changed, files touched, tests run, and anything left open.
            """), prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Render_WithoutVerifyCommand_StatesThatNoneIsConfigured(string? verifyCommand)
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(verifyCommand: verifyCommand));

        Assert.Contains("No verify command is configured for this project.", prompt);
        Assert.DoesNotContain(VerifyCommand, prompt);
        Assert.DoesNotContain("Do not run that full project verify yourself in this session.", prompt);
        Assert.Contains("do not start a full project suite in this session", prompt);
    }

    [Fact]
    public void Render_WithVerifyCommand_IncludesTheCommandWithoutTellingTheBuilderToRunIt()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput());

        Assert.Contains("The supervisor runs the official verify after this run, in this worktree:", prompt);
        Assert.Contains($"```\n{VerifyCommand}\n```", prompt);
        Assert.Contains("Do not run that full project verify yourself in this session.", prompt);
        Assert.Contains("run only targeted tests for the files you changed", prompt);
        Assert.DoesNotContain("No verify command is configured for this project.", prompt);
    }

    [Fact]
    public void Render_BuilderPromptForbidsFullVerifyAndGlobalProcessKills()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput());

        // The supervisor owns the official verify. An agent that runs it in-session competes with
        // the verify lane and can leave a testhost holding the worktree DLLs.
        Assert.Contains("The supervisor runs the official verify after this run", prompt);
        Assert.Contains("Do not run the full project verify command yourself", prompt);
        Assert.DoesNotContain("Run this command in the worktree before you report done", prompt);

        // A global testhost kill would reach another worktree. The prompt must scope the rule to
        // the agent's own worktree and forbid the global variant explicitly.
        Assert.Contains("Never kill testhosts or any process outside your own worktree.", prompt);
        Assert.Contains("Never run a global process kill", prompt);
        Assert.DoesNotContain("kill all testhosts", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Render_AttemptTwo_TruncatesFeedbackToLast4KbWithMarker()
    {
        var feedback = "HEAD-MARKER\n" + new string('a', 5000) + "TAIL-MARKER";
        var totalBytes = Encoding.UTF8.GetByteCount(feedback);

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains(
            $"[truncated: showing the last {TaskPromptRenderer.FeedbackTailBytes} of {totalBytes} bytes]",
            prompt);
        Assert.DoesNotContain("HEAD-MARKER", prompt);
        Assert.Contains("TAIL-MARKER", prompt);
    }

    [Fact]
    public void Render_FeedbackAtTheLimit_IsNotTruncated()
    {
        var feedback = new string('f', TaskPromptRenderer.FeedbackTailBytes);

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.DoesNotContain("[truncated:", prompt);
        Assert.Contains(feedback, prompt);
    }

    [Fact]
    public void Render_Truncation_DoesNotSplitMultibyteCharacters()
    {
        // Three-byte code points make a 4096-byte cut land inside a character.
        var feedback = new string('€', 2000);
        var totalBytes = Encoding.UTF8.GetByteCount(feedback);

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains($"[truncated: showing the last 4095 of {totalBytes} bytes]", prompt);
        Assert.False(prompt.Contains('\uFFFD'));
        Assert.Contains(new string('€', 1365), prompt);
    }

    [Fact]
    public void Render_FeedbackOneByteOverLimit_KeepsTheLast4096Bytes()
    {
        var feedback = new string('b', TaskPromptRenderer.FeedbackTailBytes + 1);

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains("[truncated: showing the last 4096 of 4097 bytes]", prompt);
        Assert.Contains(new string('b', TaskPromptRenderer.FeedbackTailBytes), prompt);
        Assert.DoesNotContain(new string('b', TaskPromptRenderer.FeedbackTailBytes + 1), prompt);
    }

    [Fact]
    public void Render_TruncationCountsRawFeedbackBytesIncludingTrailingWhitespace()
    {
        var feedback = new string('a', TaskPromptRenderer.FeedbackTailBytes) + "\n  ";

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains("[truncated: showing the last 4096 of 4099 bytes]", prompt);
        Assert.Contains(new string('a', 4093) + "\n  \n```", prompt);
    }

    [Fact]
    public void Render_FeedbackContainingBackticks_UsesALongerFence()
    {
        const string feedback = "before\n```\ncode\n```\nafter";

        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains("````\n" + feedback + "\n````", prompt);
    }

    [Fact]
    public void Render_IsLfOnlyAndIndependentOfCurrentCulture()
    {
        var input = CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: "boom");
        var originalCulture = CultureInfo.CurrentCulture;
        string invariantPrompt;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            invariantPrompt = TaskPromptRenderer.Render(input);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var arabicPrompt = TaskPromptRenderer.Render(input);

            Assert.Equal(invariantPrompt, arabicPrompt);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        Assert.False(invariantPrompt.Contains('\r'));
    }

    [Theory]
    [InlineData(nameof(TaskPromptInput.ProjectName))]
    [InlineData(nameof(TaskPromptInput.RepositoryPath))]
    [InlineData(nameof(TaskPromptInput.BaseBranch))]
    [InlineData(nameof(TaskPromptInput.WorktreePath))]
    public void Render_MissingRequiredProjectField_Throws(string fieldName)
    {
        var input = CreateInput();
        var invalid = fieldName switch
        {
            nameof(TaskPromptInput.ProjectName) => input with { ProjectName = "" },
            nameof(TaskPromptInput.RepositoryPath) => input with { RepositoryPath = "  " },
            nameof(TaskPromptInput.BaseBranch) => input with { BaseBranch = "" },
            nameof(TaskPromptInput.WorktreePath) => input with { WorktreePath = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown field.")
        };

        var exception = Assert.Throws<ArgumentException>(
            () => TaskPromptRenderer.Render(invalid));

        Assert.Equal("input", exception.ParamName);
        Assert.Contains(fieldName, exception.Message);
    }

    [Fact]
    public void Render_AttemptTwoWithoutFeedback_SaysNoOutputWasRecorded()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "reviewer requested changes"));

        Assert.Contains("Previous failure reason: reviewer requested changes", prompt);
        Assert.Contains("Previous feedback: (none recorded)", prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void Render_AttemptTwoWithWhitespaceOnlyFeedback_SaysNoOutputWasRecorded(string? feedback)
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: feedback));

        Assert.Contains("Previous feedback: (none recorded)", prompt);
        Assert.DoesNotContain("[truncated:", prompt);
    }

    [Fact]
    public void Render_AttemptOne_OmitsThePreviousAttemptSection()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(
            previousFailureReason: "stale reason",
            previousFeedback: "stale feedback"));

        Assert.DoesNotContain("## Previous attempt", prompt);
        Assert.DoesNotContain("stale reason", prompt);
        Assert.DoesNotContain("stale feedback", prompt);
    }

    [Fact]
    public void Render_AlwaysIncludesHardConstraints()
    {
        var prompts = new[]
        {
            TaskPromptRenderer.Render(CreateInput()),
            TaskPromptRenderer.Render(CreateInput(
                attempt: 2,
                previousFailureReason: "verify failed",
                previousFeedback: "boom")),
            TaskPromptRenderer.Render(CreateInput(verifyCommand: null))
        };

        string[] constraints =
        [
            "## Hard constraints",
            $"- Work only inside the worktree: {WorktreePath}. Do not read or write files outside it.",
            "- Never push, merge, rebase shared branches, tag or change repository settings.",
            "- Never commit secrets, .env files, tokens or credentials.",
            "- Do not run destructive commands.",
            "- Do not run the full project verify command yourself; the supervisor runs the official verify after the run. Run only targeted tests for the files you changed.",
            "- Never kill testhosts or any process outside your own worktree. Never run a global process kill; the supervisor sweeps only this worktree before verify.",
            "- Commit your work with a conventional commit message.",
            "- End with a short summary: what changed, files touched, tests run, and anything left open."
        ];

        foreach (var prompt in prompts)
        {
            foreach (var constraint in constraints)
            {
                Assert.Contains(constraint, prompt);
            }
        }
    }

    [Fact]
    public void Render_SameInputTwice_IsByteIdentical()
    {
        var input = CreateInput(
            attempt: 2,
            previousFailureReason: "verify command exited 1",
            previousFeedback: new string('x', 5000));

        var first = Encoding.UTF8.GetBytes(TaskPromptRenderer.Render(input));
        var second = Encoding.UTF8.GetBytes(TaskPromptRenderer.Render(input));

        Assert.True(first.SequenceEqual(second));
    }

    [Fact]
    public void Render_AttemptLessThanOne_Throws()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => TaskPromptRenderer.Render(CreateInput(attempt: 0)));

        Assert.Equal("input", exception.ParamName);
    }

    [Fact]
    public void Render_CzechOutputLanguage_CarriesTheCzechDirective()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(outputLanguage: "cs"));

        Assert.Contains("## Output language", prompt);
        Assert.Contains("in Czech (čeština)", prompt);
        Assert.Contains("task title", prompt);
        Assert.Contains("description", prompt);
        Assert.Contains("acceptance criteria", prompt);
        Assert.Contains("run summary", prompt);
        Assert.Contains("Write code, identifiers, log lines, commands and file paths unchanged.", prompt);
        Assert.DoesNotContain("in English.", prompt);
        // The directive never touches the structured task contract around it.
        Assert.Contains("## Task", prompt);
        Assert.Contains("## Acceptance criteria", prompt);
        Assert.Contains("## Verify command", prompt);
    }

    [Fact]
    public void Render_EnglishOutputLanguage_CarriesTheEnglishDirective()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(outputLanguage: "en"));

        Assert.Contains("## Output language", prompt);
        Assert.Contains("in English.", prompt);
        Assert.DoesNotContain("in Czech", prompt);
    }

    [Fact]
    public void Render_WithoutOutputLanguage_KeepsThePromptUnchanged()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(outputLanguage: null));

        Assert.DoesNotContain("## Output language", prompt);
    }

    [Fact]
    public void Render_DesignTaskNamesTheDesignLabAndReplacesTheVerifyInstruction()
    {
        var prompt = TaskPromptRenderer.Render(CreateInput(
            designLab: new DesignLabPrompt(
                "5e52d6d5ee7f40968cd403be40a16eb8",
                "src/AgentAtrium.Web/Components/DesignLab/Study5e52d6d5",
                "blazor-static",
                3)));

        Assert.Contains("## Design Lab", prompt);
        Assert.Contains("src/AgentAtrium.Web/Components/DesignLab/Study5e52d6d5/", prompt);
        Assert.Contains("5e52d6d5ee7f40968cd403be40a16eb8", prompt);
        Assert.Contains("at most 3", prompt);
        Assert.Contains("manifest.json", prompt);
        Assert.Contains("Mandatory manifest", prompt);
        Assert.Contains("Design Lab finish checklist", prompt);
        Assert.Contains("VerifyFailed", prompt);
        Assert.Contains("test -f src/AgentAtrium.Web/Components/DesignLab/Study5e52d6d5/manifest.json", prompt);
        Assert.Contains("does not list every variant", prompt);
        Assert.Contains("Do not change production pages", prompt);
        Assert.Contains("## Rendering", prompt);
        Assert.Contains("do not run the verify command", prompt);
        Assert.DoesNotContain("Run this command in the worktree before you report done", prompt);
        Assert.DoesNotContain("If a verify command is configured, run it and make it pass.", prompt);
    }

    private static TaskPromptInput CreateInput(
        int attempt = 1,
        string? previousFailureReason = null,
        string? previousFeedback = null,
        string? verifyCommand = VerifyCommand,
        string? outputLanguage = null,
        DesignLabPrompt? designLab = null) =>
        new()
        {
            ProjectName = "AgentAtrium",
            RepositoryPath = "D:/dev/AgentAtrium",
            BaseBranch = "dev",
            WorktreePath = WorktreePath,
            EvidencePath = WorktreePath + "/.agentatrium/evidence",
            TaskTitle = "M2.9 - task prompt renderer",
            TaskDescription = "Render a deterministic prompt for one supervisor task run.",
            AcceptanceCriteria =
                "- [ ] The output is stable for identical input.\n" +
                "- [ ] Attempts after the first include the previous feedback.",
            VerifyCommand = verifyCommand,
            Attempt = attempt,
            PreviousFailureReason = previousFailureReason,
            PreviousFeedback = previousFeedback,
            OutputLanguage = outputLanguage,
            DesignLab = designLab
        };

    private static string Normalize(string text) => text.Replace("\r\n", "\n");
}
