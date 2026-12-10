namespace AgentAtrium.Core.Reviews;

/// <summary>What the deterministic review-feedback policy does with a reject/error attempt.</summary>
public enum ReviewFeedbackAction
{
    /// <summary>The feedback changed (or is still under the retry limits); return to Ready.</summary>
    Retry,

    /// <summary>The reviewer is stuck or the feedback is clearly multi-blocker; split the task.</summary>
    Split,

    /// <summary>The hard agent budget is spent and the feedback has not stalled; block.</summary>
    Block
}

/// <summary>The configured bounds of the automatic reviewer retry policy.</summary>
public sealed record ReviewFeedbackLimits(
    int SameSignatureLimit,
    int MaxDistinctAttempts,
    int MultipleBlockerLimit)
{
    /// <summary>The safe defaults documented for <c>Supervisor:ReviewFeedback...</c>.</summary>
    public static ReviewFeedbackLimits Default { get; } = new(1, 4, 2);
}

/// <summary>One deterministic policy decision, with the recomputed counters kept as evidence.</summary>
public sealed record ReviewFeedbackDecision(
    ReviewFeedbackAction Action,
    string Reason,
    string? Signature,
    int SameSignatureRepeat,
    int DistinctSignatures,
    int IndependentBlockers)
{
    public bool Retry => Action == ReviewFeedbackAction.Retry;

    public bool Split => Action == ReviewFeedbackAction.Split;

    public bool Block => Action == ReviewFeedbackAction.Block;
}

/// <summary>
/// The pure retry rule for reviewer reject/error outcomes. It never inspects a clock, an id or a
/// model response: the caller supplies the signature counters and the hard agent-budget state.
/// </summary>
/// <remarks>
/// <para>
/// The order is deliberate:
/// </para>
/// <list type="number">
/// <item><description>
/// Multiple independent blocker findings are split immediately; one builder attempt cannot answer
/// several independent requirements safely.
/// </description></item>
/// <item><description>
/// A repeated signature beyond <see cref="ReviewFeedbackLimits.SameSignatureLimit"/> is a stall and
/// goes to the split path instead of a blind requeue. A limit of 0 means the first occurrence of a
/// signature already stalls; a negative limit disables the guard.
/// </description></item>
/// <item><description>
/// Too many distinct signatures is also a bounded split: the reviewer keeps finding new work, so
/// the task is larger than one agent attempt loop. A non-positive limit disables this cap.
/// </description></item>
/// <item><description>
/// Only a changed signature under the configured limits reaches the hard agent budget rule. A
/// changed signature with no budget left blocks, exactly as before.
/// </description></item>
/// </list>
/// </remarks>
public static class ReviewFeedbackPolicy
{
    public const string ReasonNewFeedback = "new_feedback";
    public const string ReasonSameSignature = "same_signature";
    public const string ReasonDistinctLimit = "distinct_signature_limit";
    public const string ReasonMultipleBlockers = "multiple_blockers";
    public const string ReasonAgentBudget = "agent_budget";

    public static ReviewFeedbackDecision Decide(
        string? signature,
        int sameSignatureRepeat,
        int distinctSignatures,
        int independentBlockers,
        bool agentBudgetExhausted,
        ReviewFeedbackLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var repeat = Math.Max(1, sameSignatureRepeat);
        var distinct = Math.Max(1, distinctSignatures);
        var blockers = Math.Max(0, independentBlockers);

        if (limits.MultipleBlockerLimit > 0 && blockers >= limits.MultipleBlockerLimit)
        {
            return new ReviewFeedbackDecision(
                ReviewFeedbackAction.Split,
                ReasonMultipleBlockers,
                signature,
                repeat,
                distinct,
                blockers);
        }

        if (limits.SameSignatureLimit >= 0 && repeat > limits.SameSignatureLimit)
        {
            return new ReviewFeedbackDecision(
                ReviewFeedbackAction.Split,
                ReasonSameSignature,
                signature,
                repeat,
                distinct,
                blockers);
        }

        if (limits.MaxDistinctAttempts > 0 && distinct > limits.MaxDistinctAttempts)
        {
            return new ReviewFeedbackDecision(
                ReviewFeedbackAction.Split,
                ReasonDistinctLimit,
                signature,
                repeat,
                distinct,
                blockers);
        }

        return agentBudgetExhausted
            ? new ReviewFeedbackDecision(
                ReviewFeedbackAction.Block,
                ReasonAgentBudget,
                signature,
                repeat,
                distinct,
                blockers)
            : new ReviewFeedbackDecision(
                ReviewFeedbackAction.Retry,
                ReasonNewFeedback,
                signature,
                repeat,
                distinct,
                blockers);
    }
}
