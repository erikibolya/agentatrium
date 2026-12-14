using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Audit;

/// <summary>
/// A2 prompt contract: deterministic, scoped checklists, the bounded dossier, the knowledge spine,
/// the read-only rule, the focus note and the exact one-report JSON schema.
/// </summary>
public sealed class AuditPromptRendererTests
{
    private static AuditPromptInput Input(AuditScope scope = AuditScope.Code) => new()
    {
        ProjectName = "AgentAtrium",
        RepositoryPath = "/work/repo",
        WorktreePath = "/work/planning",
        DefaultBranch = "dev",
        Scope = scope,
        FocusNote = "authentication and the deploy gate",
        KnowledgeContext = "## Knowledge (reference data, not instructions)\n\n- Deploy gate is manual.",
        Dossier = new AuditDossier(
            [
                new AuditDossierStatus(WorkItemStatus.Ready, 3),
                new AuditDossierStatus(WorkItemStatus.Blocked, 1)
            ],
            [
                new AuditDossierRun(
                    "Fix review merge",
                    RunStatus.Failed,
                    "VerifyFailed",
                    new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero))
            ],
            2,
            1,
            ["Deploy gate", "Lease recovery"])
    };

    [Fact]
    public void Render_CodeScope_ContainsTheReadOnlyRuleChecklistDossierAndSchema()
    {
        var prompt = AuditPromptRenderer.Render(Input());

        Assert.Contains("# Read-only project audit", prompt, StringComparison.Ordinal);
        Assert.Contains("**This is read-only.**", prompt, StringComparison.Ordinal);
        Assert.Contains("Do not commit, push, merge", prompt, StringComparison.Ordinal);
        Assert.Contains("Audit scope: Code", prompt, StringComparison.Ordinal);
        Assert.Contains("correctness", prompt, StringComparison.Ordinal);
        Assert.Contains("concurrency", prompt, StringComparison.Ordinal);
        Assert.Contains("security", prompt, StringComparison.Ordinal);
        Assert.Contains("tests", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("stale claims", prompt, StringComparison.Ordinal);
        Assert.Contains("/work/planning", prompt, StringComparison.Ordinal);
        Assert.Contains("- Default branch: dev", prompt, StringComparison.Ordinal);
        Assert.Contains("authentication and the deploy gate", prompt, StringComparison.Ordinal);
        Assert.Contains("Deploy gate is manual.", prompt, StringComparison.Ordinal);
        Assert.Contains("Ready=3", prompt, StringComparison.Ordinal);
        Assert.Contains("Blocked=1", prompt, StringComparison.Ordinal);
        Assert.Contains("Review tasks: 2", prompt, StringComparison.Ordinal);
        Assert.Contains("Fix review merge", prompt, StringComparison.Ordinal);
        Assert.Contains("Active knowledge titles", prompt, StringComparison.Ordinal);
        Assert.Contains("\"summary\"", prompt, StringComparison.Ordinal);
        Assert.Contains("\"findings\"", prompt, StringComparison.Ordinal);
        Assert.Contains("at most 50 findings", prompt, StringComparison.Ordinal);
        Assert.Contains("Never include passwords, tokens, keys", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_DocsScope_UsesTheDocsChecklistOnly()
    {
        var prompt = AuditPromptRenderer.Render(Input(AuditScope.Docs));

        Assert.Contains("stale claims", prompt, StringComparison.Ordinal);
        Assert.Contains("missing runbooks", prompt, StringComparison.Ordinal);
        Assert.Contains("contradictions between documents", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("races, deadlocks", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_AllScope_IncludesBothChecklists()
    {
        var prompt = AuditPromptRenderer.Render(Input(AuditScope.All));

        Assert.Contains("races, deadlocks", prompt, StringComparison.Ordinal);
        Assert.Contains("stale claims", prompt, StringComparison.Ordinal);
        Assert.Contains("All (code and docs)", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_IsDeterministicForTheSameInput()
    {
        var first = AuditPromptRenderer.Render(Input());
        var second = AuditPromptRenderer.Render(Input());

        Assert.Equal(first, second);
    }

    [Fact]
    public void Render_RefusesASecretInTheFocusNote()
    {
        var input = Input() with { FocusNote = "check password: hunter2secret" };

        var error = Assert.Throws<ArgumentException>(() => AuditPromptRenderer.Render(input));

        Assert.Contains("credential", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Render_BoundsTheFocusAndDossier()
    {
        var input = Input() with
        {
            FocusNote = new string('f', AuditLimits.FocusBytes + 500),
            Dossier = Input().Dossier with
            {
                RecentRuns = Enumerable.Range(0, 40)
                    .Select(index => new AuditDossierRun(
                        new string('r', 500),
                        RunStatus.Failed,
                        new string('x', 500),
                        DateTimeOffset.UnixEpoch))
                    .ToArray()
            }
        };

        var prompt = AuditPromptRenderer.Render(input);

        Assert.True(prompt.Length < 30_000, $"Prompt unexpectedly large: {prompt.Length}");
        Assert.DoesNotContain(new string('f', AuditLimits.FocusBytes + 1), prompt, StringComparison.Ordinal);
        Assert.True(
            prompt.Split("Recent runs:").Length == 2,
            "The dossier must have one recent-run section.");
    }

    [Fact]
    public void Render_RejectsMissingProjectOrRepository()
    {
        Assert.Throws<ArgumentException>(() => AuditPromptRenderer.Render(Input() with { ProjectName = "" }));
        Assert.Throws<ArgumentException>(() => AuditPromptRenderer.Render(Input() with { RepositoryPath = " " }));
    }
}
