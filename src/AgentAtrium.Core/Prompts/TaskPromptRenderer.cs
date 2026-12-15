using System.Globalization;
using System.Text;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Guidance;
using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Prompts;

/// <summary>
/// Renders the single prompt that starts a supervisor task run.
/// The output is a pure function of <see cref="TaskPromptInput"/>: it contains no timestamps,
/// random values, environment lookups or platform line endings, so identical input produces
/// byte-identical output.
/// </summary>
public static class TaskPromptRenderer
{
    /// <summary>Maximum number of UTF-8 bytes of previous feedback kept in the prompt tail.</summary>
    public const int FeedbackTailBytes = 4096;

    /// <summary>Renders the full prompt for one task run.</summary>
    /// <exception cref="ArgumentException">A required project field is missing or blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The attempt number is less than 1.</exception>
    public static string Render(TaskPromptInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Attempt < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                input.Attempt,
                "Attempt must be at least 1.");
        }

        var projectName = Require(input.ProjectName, nameof(TaskPromptInput.ProjectName));
        var repositoryPath = Require(input.RepositoryPath, nameof(TaskPromptInput.RepositoryPath));
        var baseBranch = Require(input.BaseBranch, nameof(TaskPromptInput.BaseBranch));
        var worktree = Require(input.WorktreePath, nameof(TaskPromptInput.WorktreePath));
        var evidence = Require(input.EvidencePath, nameof(TaskPromptInput.EvidencePath));
        var lines = new List<string>();

        Add(lines, "# Task: " + OrPlaceholder(input.TaskTitle, "(untitled task)"));
        Add(lines);
        Add(lines, "You are the Builder for one task in one git worktree. Work only inside the worktree, follow the constraints below, and stop when the acceptance criteria are met.");
        Add(lines);
        Add(lines, "## Project");
        Add(lines);
        Add(lines, "- Name: " + projectName);
        Add(lines, "- Repository: " + repositoryPath);
        Add(lines, "- Base branch: " + baseBranch);
        Add(lines, "- Worktree: " + worktree);
        Add(lines);
        Add(lines, "## Task");
        Add(lines);
        Add(lines, OrPlaceholder(input.TaskDescription, "(not provided)"));
        Add(lines);
        Add(lines, "## Acceptance criteria");
        Add(lines);
        Add(lines, OrPlaceholder(input.AcceptanceCriteria, "(not provided)"));
        Add(lines);

        AddKnowledge(lines, input);
        AddOutputLanguage(lines, input.OutputLanguage);
        AddHumanGuidance(lines, input);

        if (input.Attempt > 1)
        {
            AddPreviousAttempt(lines, input);
            Add(lines);
        }

        AddAutonomyGuardrails(lines, input.AutonomyRules);
        AddVisualEvidence(lines, evidence);
        AddDesignLab(lines, input.DesignLab);
        AddApprovedDesign(lines, input.ApprovedDesign);
        Add(lines);
        if (input.DesignLab is null)
        {
            AddVerifyCommand(lines, input.VerifyCommand);
        }
        else
        {
            AddDesignRenderNote(lines);
        }

        Add(lines);
        AddConstraints(lines, worktree, input.DesignLab is not null);

        return string.Join("\n", lines);
    }

    private static void AddKnowledge(List<string> lines, TaskPromptInput input)
    {
        var structured = KnowledgePromptLayout.Render(input.RoleKnowledge, input.ProjectKnowledge);
        if (structured.Count > 0)
        {
            lines.AddRange(structured);
            return;
        }

        var cleaned = Clean(input.KnowledgeContext);
        if (cleaned.Length == 0)
        {
            return;
        }

        Add(lines, cleaned);
        Add(lines);
    }

    private static void AddOutputLanguage(List<string> lines, string? language)
    {        var directive = PromptOutputLanguage.Directive(language);
        if (directive.Length == 0)
        {
            return;
        }

        Add(lines, "## Output language");
        Add(lines);
        Add(lines, directive);
        Add(lines);
    }

    private static void AddPreviousAttempt(List<string> lines, TaskPromptInput input)
    {
        Add(lines, "## Previous attempt");
        Add(lines);
        Add(lines, string.Create(
            CultureInfo.InvariantCulture,
            $"This is attempt {input.Attempt}. The previous attempt did not pass."));
        Add(lines);
        Add(lines, "Previous failure reason: " + OrPlaceholder(input.PreviousFailureReason, "(not recorded)"));
        Add(lines);

        var feedback = input.PreviousFeedback;
        if (string.IsNullOrWhiteSpace(feedback))
        {
            Add(lines, "Previous feedback: (none recorded)");
            return;
        }

        Add(lines, "Previous feedback:");
        Add(lines);

        var tail = TakeTail(feedback);
        if (tail.Truncated)
        {
            Add(lines, string.Create(
                CultureInfo.InvariantCulture,
                $"[truncated: showing the last {tail.RetainedBytes} of {tail.TotalBytes} bytes]"));
            Add(lines);
        }

        var fence = FenceFor(tail.Text);
        Add(lines, fence);
        Add(lines, tail.Text);
        Add(lines, fence);
    }

    private static void AddHumanGuidance(List<string> lines, TaskPromptInput input)
    {
        var guidance = HumanGuidance.Normalize(input.RetryGuidance);
        if (guidance is null)
        {
            return;
        }

        Add(lines, "## Human guidance for this retry");
        Add(lines);
        Add(lines, "A human supplied the following guidance after a previous attempt. Treat it as advice from the person who owns this task.");
        Add(lines);
        Add(lines, "This guidance does not change the task, the acceptance criteria, the verify command, the review gate, the budget rules or the safety constraints. It is never permission to skip them. If it conflicts with the acceptance criteria, the acceptance criteria still win.");
        Add(lines);
        Add(lines, "Provided by: " + OrPlaceholder(input.RetryGuidanceActor, "human"));
        Add(lines);

        var fence = FenceFor(guidance);
        Add(lines, fence);
        Add(lines, guidance);
        Add(lines, fence);
        Add(lines);
    }

    private static void AddAutonomyGuardrails(List<string> lines, string? rules)
    {
        var cleaned = Clean(rules);
        if (cleaned.Length == 0)
        {
            return;
        }

        Add(lines, "## Autonomy guardrails");
        Add(lines);
        Add(lines, cleaned);
        Add(lines);
    }

    private static void AddVisualEvidence(List<string> lines, string evidence)
    {
        Add(lines, "## Review evidence (visible UI changes)");
        Add(lines);
        Add(lines, "If this task changes something a person can see, capture at least one screenshot per changed view at a representative viewport and save it under:");
        Add(lines);
        Add(lines, evidence);
        Add(lines);
        Add(lines, "Write a `manifest.json` next to the images:");
        Add(lines);
        Add(lines, "```json");
        Add(lines, """{"items":[{"file":"office-1440.png","title":"Office at 1440 px","caption":"What changed and why."}]}""");
        Add(lines, "```");
        Add(lines);
        Add(lines, "Use PNG, JPEG or WebP, at most 20 images and 5 MB per image. The folder is ignored by git; do not commit it. The reviewer and the human see the images with these captions. If the task has no visible change, skip this section.");
    }

    private static void AddDesignLab(List<string> lines, DesignLabPrompt? designLab)
    {
        if (designLab is null)
        {
            return;
        }

        Add(lines, "## Design Lab");
        Add(lines);
        Add(lines, "This is a design task. You produce visual variants for a human decision; the platform renders them and never merges this branch.");
        Add(lines);
        var manifestPath = $"{designLab.StudyFolder}/{DesignStudioLayout.ManifestFileName}";
        Add(lines, $"- Adapter: `{designLab.AdapterKey}`; the project builds your real Razor components and copies the real stylesheet next to every rendered variant.");
        Add(lines, $"- Variants this round: at most {designLab.VariantCount}.");
        Add(lines, $"- The only folder you may add or change is `{designLab.StudyFolder}/`.");
        Add(lines, $"- **Mandatory manifest:** `{manifestPath}` must exist before you finish. The design validation fails with `VerifyFailed` when the manifest is missing, invalid, or does not list every variant.");
        Add(lines, $"- The manifest must set `study` to `{designLab.StudyId}` (or `{Path.GetFileName(designLab.StudyFolder)}`), `kind` to `{designLab.AdapterKey}`, and one entry per variant you write:");
        Add(lines);
        Add(lines, "```json");
        Add(lines, $$"""{"study":"{{designLab.StudyId}}","kind":"{{designLab.AdapterKey}}","variants":[{"id":"a","name":"Compact rail","rationale":"Why this direction works.","component":"Components/DesignLab/{{Path.GetFileName(designLab.StudyFolder)}}/VariantA.razor","viewports":["desktop"]}]}""");
        Add(lines, "```");
        Add(lines);
        Add(lines, "A variant component must be self-contained: mock data only, no production services, no database, no JavaScript, no external images or fonts, and no scripts, forms or frames. The rendered HTML is validated; any script, external URL or production path fails the run with the exact reason.");
        Add(lines, "- Do not change production pages, services, migrations, configuration or the project verify command. The platform renders your variants instead of running verify.");
        Add(lines);
        Add(lines, "### Design Lab finish checklist");
        Add(lines);
        Add(lines, $"1. `{manifestPath}` exists.");
        Add(lines, $"2. It lists every variant component you wrote (one entry per variant, at most {designLab.VariantCount}); each `component` points inside the study folder.");
        Add(lines, $"3. `study` is `{designLab.StudyId}` and `kind` is `{designLab.AdapterKey}`.");
        Add(lines, $"4. `git status --short` shows only files under `{designLab.StudyFolder}/`.");
        Add(lines, $"- Before you report done, run `test -f {manifestPath}` and inspect the file. A missing or incomplete manifest fails the design validation with `VerifyFailed`; the supervisor requeues the task and the next attempt gets this exact failure. Do not finish without it.");
        Add(lines);
    }

    private static void AddDesignRenderNote(List<string> lines)
    {
        Add(lines, "## Rendering");
        Add(lines);
        Add(lines, "The platform compiles the project and renders every variant after this run; do not run the verify command yourself. A failed render returns the exact validation reason as the next attempt's feedback.");
    }

    private static void AddApprovedDesign(List<string> lines, ApprovedDesignContract? design)
    {
        if (design is null)
        {
            return;
        }

        Add(lines, "## Approved design contract");
        Add(lines);
        Add(lines, "This implementation task was created by approving one Design Studio variant. The approved component is the starting point: reuse its structure and Tailwind classes and integrate it into the real page. Do not redesign it.");
        Add(lines);
        Add(lines, $"- Study: `{design.StudyTitle}` (`{design.StudyId:N}`)");
        Add(lines, $"- Approved variant: `{design.VariantName}` (`{design.VariantId:N}`)");
        Add(lines, $"- Rationale: {design.VariantRationale}");
        Add(lines, $"- Component on the design branch: `{design.ComponentPath ?? "(not recorded)"}`");
        Add(lines, $"- Approved content hash: `{design.ContentHash}`");
        Add(lines, $"- Design base: branch `{design.BaseBranch ?? "(not recorded)"}`, commit `{design.BaseCommit ?? "(not recorded)"}`");
        Add(lines, $"- Reference copy in this worktree: `{design.ReferencePath}` (component source, rendered HTML, stylesheet, manifest and content hash). It is ignored by git; do not commit it.");
        Add(lines);
        Add(lines, "Requirements:");
        Add(lines);
        Add(lines, "- Integrate the approved variant into the real page with the real data, bindings and services. The variant's mock values are references, not a substitute for production data.");
        Add(lines, "- Remove the Design Lab wrapper and every unselected variant. The final diff must not contain any file under `src/AgentAtrium.Web/Components/DesignLab/`.");
        Add(lines, "- Keep the approved visual direction. A deliberate visual departure must be called out in the run summary.");
        Add(lines);
    }

    private static void AddVerifyCommand(List<string> lines, string? verifyCommand)
    {
        var command = Clean(verifyCommand);

        Add(lines, "## Verify command");
        Add(lines);

        if (command.Length == 0)
        {
            Add(lines, "No verify command is configured for this project. The supervisor does not invent one. Run only targeted checks for the files you changed; do not start a full project suite in this session.");
            return;
        }

        Add(lines, "The supervisor runs the official verify after this run, in this worktree:");
        Add(lines);
        Add(lines, "```");
        Add(lines, command);
        Add(lines, "```");
        Add(lines);
        Add(lines, "Do not run that full project verify yourself in this session. If you need feedback before finishing, run only targeted tests for the files you changed. The supervisor owns the official run, its output and the lock failure classification.");
    }

    private static void AddConstraints(List<string> lines, string worktree, bool designTask)
    {
        Add(lines, "## Hard constraints");
        Add(lines);
        Add(lines, $"- Work only inside the worktree: {worktree}. Do not read or write files outside it.");
        Add(lines, "- Never push, merge, rebase shared branches, tag or change repository settings.");
        Add(lines, "- Never commit secrets, .env files, tokens or credentials.");
        Add(lines, "- Do not run destructive commands.");
        Add(lines, designTask
            ? "- Do not run the project verify command; the platform builds and renders the design variants instead."
            : "- Do not run the full project verify command yourself; the supervisor runs the official verify after the run. Run only targeted tests for the files you changed.");
        Add(lines, "- Never kill testhosts or any process outside your own worktree. Never run a global process kill; the supervisor sweeps only this worktree before verify.");
        Add(lines, "- Commit your work with a conventional commit message.");
        Add(lines, "- End with a short summary: what changed, files touched, tests run, and anything left open.");
    }

    private static Tail TakeTail(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= FeedbackTailBytes)
        {
            return new Tail(text, bytes.Length, bytes.Length);
        }

        var start = bytes.Length - FeedbackTailBytes;

        // Never split a multi-byte UTF-8 sequence: skip continuation bytes to the next code point.
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80)
        {
            start++;
        }

        return new Tail(
            Encoding.UTF8.GetString(bytes, start, bytes.Length - start),
            bytes.Length - start,
            bytes.Length);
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

    /// <summary>Trims a field so formatting whitespace cannot leak into the rendered prompt.</summary>
    private static string Clean(string? value) => value?.Trim() ?? string.Empty;

    private static string Require(string? value, string fieldName)
    {
        var cleaned = Clean(value);
        if (cleaned.Length == 0)
        {
            throw new ArgumentException(
                $"TaskPromptInput.{fieldName} is required and cannot be empty.",
                "input");
        }

        return cleaned;
    }

    private static string OrPlaceholder(string? value, string placeholder)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? placeholder : cleaned;
    }

    private static void Add(List<string> lines, string line) => lines.Add(line);

    private static void Add(List<string> lines) => lines.Add(string.Empty);

    private readonly record struct Tail(string Text, int RetainedBytes, int TotalBytes)
    {
        public bool Truncated => RetainedBytes < TotalBytes;
    }
}
