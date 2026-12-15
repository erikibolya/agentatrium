using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Tests.Reviews;

/// <summary>
/// The reviewer feedback signature and retry policy are deterministic values: the same evidence
/// must hash the same way, unrelated findings must not move it, and the same counters must always
/// produce the same retry/split/block action.
/// </summary>
public sealed class ReviewFeedbackPolicyTests
{
    [Fact]
    public void Signature_IsStableAcrossFindingOrderAndIgnoresMinorAndNitFindings()
    {
        var first = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Reject,
            null,
            "The parser needs a guard.",
            [
                new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference"),
                new ReviewFinding("src/Parser.cs", 7, ReviewFindingSeverity.Major, "Missing test"),
                new ReviewFinding("README.md", 1, ReviewFindingSeverity.Nit, "Typo")
            ],
            null,
            "Add the guard and the test.");

        var reordered = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Reject,
            null,
            "  The   parser needs a guard. ",
            [
                new ReviewFinding("src/Parser.cs", 7, ReviewFindingSeverity.Major, "Missing test"),
                new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference"),
                new ReviewFinding("README.md", 1, ReviewFindingSeverity.Nit, "A different typo")
            ],
            null,
            "Add the guard and the test.");

        Assert.NotNull(first);
        Assert.Equal(ReviewFeedbackSignature.Length, first.Length);
        Assert.Equal(first, reordered);
    }

    [Fact]
    public void Signature_ChangesWhenABlockerMessageOrTheTypedErrorChanges()
    {
        var baseline = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Reject,
            null,
            "Same summary.",
            [new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Null dereference")],
            null,
            "Same feedback.");

        var changedFinding = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Reject,
            null,
            "Same summary.",
            [new ReviewFinding("src/Parser.cs", 42, ReviewFindingSeverity.Blocker, "Use-after-free")],
            null,
            "Same feedback.");

        var changedError = ReviewFeedbackSignature.Compute(
            ReviewVerdict.Error,
            "MalformedVerdict",
            "Same summary.",
            [],
            "The verdict was not JSON.",
            string.Empty);

        Assert.NotEqual(baseline, changedFinding);
        Assert.NotEqual(baseline, changedError);
    }

    [Fact]
    public void Decide_NewSignatureUnderTheLimitsRetries()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "new",
            sameSignatureRepeat: 1,
            distinctSignatures: 2,
            independentBlockers: 0,
            agentBudgetExhausted: false,
            ReviewFeedbackLimits.Default);

        Assert.True(decision.Retry);
        Assert.Equal(ReviewFeedbackPolicy.ReasonNewFeedback, decision.Reason);
    }

    [Fact]
    public void Decide_RepeatedSignatureBeyondTheLimitSplits()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "same",
            sameSignatureRepeat: 2,
            distinctSignatures: 1,
            independentBlockers: 0,
            agentBudgetExhausted: false,
            new ReviewFeedbackLimits(SameSignatureLimit: 1, MaxDistinctAttempts: 4, MultipleBlockerLimit: 0));

        Assert.True(decision.Split);
        Assert.Equal(ReviewFeedbackPolicy.ReasonSameSignature, decision.Reason);
    }

    [Fact]
    public void Decide_ChangedFeedbackWithNoAgentBudgetBlocks()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "new",
            sameSignatureRepeat: 1,
            distinctSignatures: 3,
            independentBlockers: 0,
            agentBudgetExhausted: true,
            ReviewFeedbackLimits.Default);

        Assert.True(decision.Block);
        Assert.Equal(ReviewFeedbackPolicy.ReasonAgentBudget, decision.Reason);
    }

    [Fact]
    public void Decide_MultipleIndependentBlockersSplitsBeforeAnyRetry()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "first",
            sameSignatureRepeat: 1,
            distinctSignatures: 1,
            independentBlockers: 2,
            agentBudgetExhausted: false,
            ReviewFeedbackLimits.Default);

        Assert.True(decision.Split);
        Assert.Equal(ReviewFeedbackPolicy.ReasonMultipleBlockers, decision.Reason);
    }

    [Fact]
    public void Decide_DistinctSignatureCapSplitsOversizedFeedbackChurn()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "fifth",
            sameSignatureRepeat: 1,
            distinctSignatures: 5,
            independentBlockers: 0,
            agentBudgetExhausted: false,
            new ReviewFeedbackLimits(SameSignatureLimit: 1, MaxDistinctAttempts: 4, MultipleBlockerLimit: 0));

        Assert.True(decision.Split);
        Assert.Equal(ReviewFeedbackPolicy.ReasonDistinctLimit, decision.Reason);
    }

    [Fact]
    public void Decide_ZeroSameSignatureLimitSplitsOnTheFirstOccurrence()
    {
        var decision = ReviewFeedbackPolicy.Decide(
            "first",
            sameSignatureRepeat: 1,
            distinctSignatures: 1,
            independentBlockers: 0,
            agentBudgetExhausted: false,
            new ReviewFeedbackLimits(SameSignatureLimit: 0, MaxDistinctAttempts: 4, MultipleBlockerLimit: 0));

        Assert.True(decision.Split);
        Assert.Equal(ReviewFeedbackPolicy.ReasonSameSignature, decision.Reason);
    }
}
