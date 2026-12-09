using System.Text.Json;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The pure auto-repair policy: the deterministic failure signature and the two limits. These tests
/// never touch PostgreSQL or git.
/// </summary>
public sealed class AutoRepairPolicyTests
{
    private static readonly DateTimeOffset BaseTime =
        new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SameErrorHeadConflictsAndVerify_ProduceTheSameSignature()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            "merge failed",
            Evidence("dev", "abc123"),
            Prefixes("C:\\worktrees\\run-a"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            "merge failed",
            Evidence("dev", "abc123"),
            Prefixes("D:\\agentatrium\\worktrees\\run-b"));

        Assert.Equal(first.Key, second.Key);
        Assert.Equal(["conflict.txt"], first.ConflictFiles);
        Assert.Equal(1, first.VerifyExitCode);
        Assert.Equal("Ours", first.Strategy);
        Assert.Equal("dev@abc123#reviewed", first.AttemptKey);
        Assert.Contains("the verify command exited with code 1", first.Summary);
    }

    [Fact]
    public void NewDefaultHead_ProducesADifferentSignature()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            Evidence("dev", "abc123"),
            Prefixes("C:\\worktrees\\run"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "def456",
            null,
            Evidence("dev", "def456"),
            Prefixes("C:\\worktrees\\run"));

        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public void NewConflictFile_ProducesADifferentSignature()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            Evidence("dev", "abc123", conflictFiles: ["conflict.txt"]),
            Prefixes("C:\\worktrees\\run"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            Evidence("dev", "abc123", conflictFiles: ["conflict.txt", "README.md"]),
            Prefixes("C:\\worktrees\\run"));

        Assert.NotEqual(first.Key, second.Key);
        Assert.Equal(["README.md", "conflict.txt"], second.ConflictFiles);
    }

    [Fact]
    public void NewVerifyError_ProducesADifferentSignature()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            Evidence("dev", "abc123", verifyError: "error CS1002: missing semicolon"),
            Prefixes("C:\\worktrees\\run"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            Evidence("dev", "abc123", verifyError: "error CS0103: unknown identifier"),
            Prefixes("C:\\worktrees\\run"));

        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public void ConflictEvidence_IsReadFromGitStdoutWhenStderrIsEmpty()
    {
        var payload = JsonSerializer.Serialize(new
        {
            gitStderr = string.Empty,
            gitStdout = """
                Auto-merging src/a.cs
                CONFLICT (content): Merge conflict in src/a.cs
                Automatic merge failed; fix conflicts and then commit the result.
                """,
            defaultBranch = "dev",
            attemptKey = "dev@abc123#reviewed"
        });

        var signature = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            [new AutoRepairEvidenceEvent("review.merge_failed", payload, BaseTime)],
            Prefixes("C:\\worktrees\\run"));

        Assert.Equal(["src/a.cs"], signature.ConflictFiles);
    }

    [Fact]
    public void FallbackError_IsUsedWhenNoEventEvidenceExists()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            "the integration verify failed at /tmp/build with error CS1002",
            events: [],
            Prefixes("/tmp/build"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            "the integration verify failed at /home/agent/build with error CS1002",
            events: [],
            Prefixes("/home/agent/build"));

        Assert.Equal(first.Key, second.Key);
        Assert.Contains("<worktree>", first.Summary);
        Assert.DoesNotContain("/tmp/build", first.Summary);
    }

    [Fact]
    public void WorktreePrefixesAndTimestamps_AreNormalizedOutOfTheSignature()
    {
        var first = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            [
                MergeFailed(
                    "C:\\worktrees\\run-a",
                    """
                    CONFLICT (content): Merge conflict in conflict.txt
                    at 2026-12-09T10:00:00Z
                    """),
                VerifyAttempt(1, "C:\\worktrees\\run-a\\candidate.cs(12,3): error CS1002", string.Empty)
            ],
            Prefixes("C:\\worktrees\\run-a"));

        var second = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc123",
            null,
            [
                MergeFailed(
                    "D:\\builds\\run-b",
                    """
                    CONFLICT (content): Merge conflict in conflict.txt
                    at 2026-12-09T11:42:13Z
                    """),
                VerifyAttempt(1, "D:\\builds\\run-b\\candidate.cs(12,3): error CS1002", string.Empty)
            ],
            Prefixes("D:\\builds\\run-b"));

        Assert.Equal(first.Key, second.Key);
        Assert.DoesNotContain("worktrees", string.Join(" | ", first.VerifyErrors), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnderTheSameKeyLimit_Repairs()
    {
        var decision = AutoRepairPolicy.Decide(
            sameKeyCount: 1,
            globalCount: 1,
            sameKeyLimit: 2,
            globalLimit: 8);

        Assert.True(decision.Repair);
        Assert.Equal(2, decision.SameKeyAttempt);
        Assert.Equal(2, decision.GlobalAttempt);
    }

    [Fact]
    public void AtTheSameKeyLimit_Blocks()
    {
        var decision = AutoRepairPolicy.Decide(
            sameKeyCount: 2,
            globalCount: 2,
            sameKeyLimit: 2,
            globalLimit: 8);

        Assert.False(decision.Repair);
        Assert.Contains("same failure repeated 2 time(s)", decision.Reason);
    }

    [Fact]
    public void OverTheSameKeyLimit_Blocks()
    {
        var decision = AutoRepairPolicy.Decide(
            sameKeyCount: 3,
            globalCount: 3,
            sameKeyLimit: 2,
            globalLimit: 8);

        Assert.False(decision.Repair);
    }

    [Fact]
    public void GlobalBackstop_Blocks()
    {
        var decision = AutoRepairPolicy.Decide(
            sameKeyCount: 0,
            globalCount: 8,
            sameKeyLimit: 2,
            globalLimit: 8);

        Assert.False(decision.Repair);
        Assert.Contains("repair backstop was reached", decision.Reason);
    }

    [Fact]
    public void ZeroLimits_DisableRepair()
    {
        Assert.False(AutoRepairPolicy.Decide(
            sameKeyCount: 0,
            globalCount: 0,
            sameKeyLimit: 0,
            globalLimit: 8).Repair);

        Assert.False(AutoRepairPolicy.Decide(
            sameKeyCount: 0,
            globalCount: 0,
            sameKeyLimit: 2,
            globalLimit: 0).Repair);
    }

    [Theory]
    [InlineData("AutoMergeFailed", true)]
    [InlineData("RepeatedMergeFailure", true)]
    [InlineData("DefaultBranchHeadUnavailable", false)]
    [InlineData("ReviewCheckoutNotReady", false)]
    [InlineData("ProtectedBranch", false)]
    [InlineData("ReviewerRoleMissing", false)]
    [InlineData("BudgetExhausted", false)]
    [InlineData("DirtyRepository", false)]
    public void OnlyMergeAndVerifyFailuresAreRepairable(string errorCode, bool expected)
    {
        Assert.Equal(expected, AutoRepairPolicy.IsRepairableErrorCode(errorCode));
    }

    [Fact]
    public void Guidance_IsBoundedAndNamesConflictsAndVerifyErrors()
    {
        var signature = AutoRepairPolicy.ComputeSignature(
            "AutoMergeFailed",
            "dev",
            "abc1234567890",
            null,
            Evidence("dev", "abc1234567890", verifyError: "error CS1002: missing semicolon"),
            Prefixes("C:\\worktrees\\run"));
        var decision = AutoRepairPolicy.Decide(0, 0, 2, 8);

        var guidance = AutoRepairPolicy.BuildGuidance(signature, decision);

        Assert.StartsWith(AutoRepairPolicy.GuidanceMarker, guidance);
        Assert.Contains("conflict.txt", guidance);
        Assert.Contains("error CS1002", guidance);
        Assert.Contains("Merge the current default branch", guidance);
        Assert.Contains("Do not discard either side", guidance);
        Assert.True(guidance.Length <= AutoRepairPolicy.GuidanceMaxChars);
    }

    [Fact]
    public void PayloadWithoutTheRepairKey_DoesNotCount()
    {
        var payload = JsonSerializer.Serialize(new { repairKey = "abc" });

        Assert.True(AutoRepairPolicy.PayloadHasRepairKey(payload, "abc"));
        Assert.False(AutoRepairPolicy.PayloadHasRepairKey(payload, "def"));
        Assert.False(AutoRepairPolicy.PayloadHasRepairKey("not-json", "abc"));
    }

    private static IReadOnlyList<AutoRepairEvidenceEvent> Evidence(
        string defaultBranch,
        string defaultHead,
        IReadOnlyList<string>? conflictFiles = null,
        string? verifyError = null)
    {
        var files = conflictFiles ?? ["conflict.txt"];
        var stderr = string.Join(
            '\n',
            files.Select(file => $"CONFLICT (content): Merge conflict in {file}"));
        var error = verifyError ?? "error CS1002: missing semicolon";

        return
        [
            MergeFailed("C:\\worktrees\\run", stderr, defaultBranch, defaultHead),
            VerifyAttempt(1, error, string.Empty)
        ];
    }

    private static AutoRepairEvidenceEvent MergeFailed(
        string worktree,
        string stderr,
        string defaultBranch = "dev",
        string defaultHead = "abc123") =>
        new(
            "review.merge_failed",
            JsonSerializer.Serialize(new
            {
                gitStderr = stderr,
                error = $"merge into {defaultBranch} at {defaultHead} failed in {worktree}",
                branch = "feat/task",
                defaultBranch,
                attemptKey = $"{defaultBranch}@{defaultHead}#reviewed"
            }),
            BaseTime);

    private static AutoRepairEvidenceEvent VerifyAttempt(
        int exitCode,
        string stdout,
        string stderr) =>
        new(
            "review.integration_attempt",
            JsonSerializer.Serialize(new
            {
                attempt = 1,
                outcome = "Merged",
                verifyExitCode = exitCode,
                verifyStdout = stdout,
                verifyStderr = stderr,
                strategy = "Ours",
                defaultBranch = "dev",
                attemptKey = "dev@abc123#reviewed"
            }),
            BaseTime.AddSeconds(1));

    private static string?[] Prefixes(params string[] values) => values;
}
