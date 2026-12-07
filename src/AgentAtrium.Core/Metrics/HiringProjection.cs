using System.Globalization;

namespace AgentAtrium.Core.Metrics;

/// <summary>The three honest answers a hiring projection may give.</summary>
public enum HiringOutcome
{
    /// <summary>Sustained demand is above capacity; adding agents is justified.</summary>
    Hire,

    /// <summary>There is work but capacity is sufficient (or the role is idle).</summary>
    NoHire,

    /// <summary>The role has too little completed work to support a decision.</summary>
    NotEnoughData
}

/// <summary>Configurable evidence thresholds. Persisted in <c>MetricsSettings</c>.</summary>
public sealed record HiringThresholds(
    int MinCompletedTasks,
    int LookbackDays,
    int SustainedWindowDays,
    int UtilizationThresholdPercent,
    int QueueWaitThresholdMinutes,
    int ExtraAgents,
    decimal AgentCostPerPeriodUsd = 0m,
    decimal ValuePerCompletedTaskUsd = 0m)
{
    public static HiringThresholds Default { get; } = new(
        MinCompletedTasks: 8,
        LookbackDays: 28,
        SustainedWindowDays: 7,
        UtilizationThresholdPercent: 85,
        QueueWaitThresholdMinutes: 20,
        ExtraAgents: 1);

    /// <summary>The sustained window cannot exceed the lookback, so a short lookback is honest.</summary>
    public int EffectiveSustainedDays => Math.Min(Math.Max(1, SustainedWindowDays), Math.Max(1, LookbackDays));

    /// <summary>
    /// Break-even needs an economic assumption. Without a task value the dashboard says the
    /// break-even is not modelled instead of inventing one.
    /// </summary>
    public bool HasValueAssumption => ValuePerCompletedTaskUsd > 0m;
}

/// <summary>
/// Persisted evidence for one role over the hiring lookback window. Every field is derived from
/// task rows, run rows, run events and agent rows; nothing is synthetic.
/// </summary>
public sealed record RoleHiringEvidence(
    Guid RoleId,
    string RoleName,
    int AgentCount,
    int CompletedTasks,
    int Runs,
    int CurrentBacklog,
    double? UtilizationPercent,
    TimeSpan AverageQueueWait,
    TimeSpan MaxQueueWait,
    int OverloadedDays,
    int ObservedDays,
    decimal? AverageCostPerCompletedTask,
    decimal CostInLookback,
    TimeSpan Lookback,
    TimeSpan Period,
    decimal CurrentPeriodCost,
    decimal? ProjectBudgetUsd,
    decimal ProjectSpentToDateUsd,
    TimeSpan AverageCapacityWait = default,
    int CapacityWaitRuns = 0);

/// <summary>
/// One role's recommendation. The projection is deliberately conservative: it scales capacity
/// linearly but caps the projected throughput at the observed demand (completed + current backlog),
/// and it only ever appears when sustained evidence passes every configured threshold. Capacity
/// evidence is the wait that happened while the role was fully occupied, never retry backoff.
/// </summary>
public sealed record HiringRecommendation(
    Guid RoleId,
    string RoleName,
    HiringOutcome Outcome,
    string Headline,
    string Explanation,
    string Confidence,
    string Assumptions,
    int ExtraAgents,
    int AgentCount,
    int SampleSize,
    int OverloadedDays,
    int SustainedWindowDays,
    double CurrentThroughputPerPeriod,
    double ProjectedThroughputPerPeriod,
    double ThroughputGainPercent,
    double? CurrentQueueDrainDays,
    double? ProjectedQueueDrainDays,
    decimal? CostPerCompletedTask,
    decimal ExtraVariableCostPerPeriod,
    decimal ExtraFixedCostPerPeriod,
    decimal ExtraCostPerPeriod,
    decimal ProjectedPeriodCost,
    double? BreakEvenExtraTasksPerPeriod,
    double? BreakEvenPaybackPeriods,
    bool BreakEvenConfigured,
    bool BreakEvenReached,
    bool WithinProjectBudget)
{
    public bool CanHire => Outcome == HiringOutcome.Hire;

    public string StatusLabel => Outcome switch
    {
        HiringOutcome.Hire => "Hire recommended",
        HiringOutcome.NotEnoughData => "Not enough data",
        _ => "No hire needed"
    };

    public string ThroughputLabel => string.Create(
        CultureInfo.InvariantCulture,
        $"{CurrentThroughputPerPeriod:0.##} → {ProjectedThroughputPerPeriod:0.##} / period ({ThroughputGainPercent:+0.#;-0.#;0}%)");

    public string QueueDrainLabel
    {
        get
        {
            if (CurrentQueueDrainDays is null && ProjectedQueueDrainDays is null)
            {
                return "No backlog to drain";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{FormatDays(CurrentQueueDrainDays)} → {FormatDays(ProjectedQueueDrainDays)}");
        }
    }

    /// <summary>
    /// Human break-even line. It distinguishes "not modelled" from "not achievable" so the card
    /// never presents a made-up number.
    /// </summary>
    public string BreakEvenLabel
    {
        get
        {
            if (!BreakEvenConfigured)
            {
                return "Not modelled — set a task value and per-agent cost in settings";
            }

            if (BreakEvenExtraTasksPerPeriod is null)
            {
                return "Not achievable — the configured task value does not cover the observed variable cost";
            }

            if (BreakEvenExtraTasksPerPeriod <= 0)
            {
                return "0 extra tasks / period — no fixed per-agent cost to recover";
            }

            var tasks = string.Create(
                CultureInfo.InvariantCulture,
                $"{BreakEvenExtraTasksPerPeriod:0.##} extra task(s) / period");

            if (BreakEvenPaybackPeriods is { } payback)
            {
                tasks += string.Create(CultureInfo.InvariantCulture, $" · payback {payback:0.#} period(s)");
            }

            return BreakEvenReached
                ? $"{tasks} — covered by the projected gain"
                : $"{tasks} — not covered by the projected gain";
        }
    }

    private static string FormatDays(double? days) =>
        days is null ? "—" : string.Create(CultureInfo.InvariantCulture, $"{days:0.#} d");
}

/// <summary>Pure hiring decision. The same inputs always produce the same recommendation.</summary>
public static class HiringRecommendationCalculator
{
    public static HiringRecommendation Evaluate(RoleHiringEvidence evidence, HiringThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(thresholds);

        var thresholdsCopy = thresholds with { ExtraAgents = Math.Max(1, thresholds.ExtraAgents) };
        var assumptions = BuildAssumptions(evidence, thresholdsCopy);
        var lookbackDays = Math.Max(1d, evidence.Lookback.TotalDays);
        var agentCount = Math.Max(0, evidence.AgentCount);
        var utilization = evidence.UtilizationPercent;

        if (evidence.CompletedTasks == 0 && evidence.Runs == 0 && evidence.CurrentBacklog == 0)
        {
            return Base(
                evidence,
                thresholdsCopy,
                HiringOutcome.NoHire,
                "No hire needed",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"No completed work, runs or queued tasks for {evidence.RoleName} in the last {lookbackDays:0} days. An idle role is not a hiring signal."),
                "High",
                assumptions);
        }

        if (evidence.CompletedTasks < thresholdsCopy.MinCompletedTasks)
        {
            return Base(
                evidence,
                thresholdsCopy,
                HiringOutcome.NotEnoughData,
                "Not enough data",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{evidence.RoleName} completed {evidence.CompletedTasks} task(s) in the last {lookbackDays:0} days; the configured minimum sample is {thresholdsCopy.MinCompletedTasks}. Wait for more finished work before deciding to hire."),
                "Low",
                assumptions);
        }

        if (agentCount == 0)
        {
            // A role with no agent is only a capacity gap when work is still waiting. Past
            // completions from agents that were since removed are history, not demand: with an
            // empty queue there is nothing for a new agent to pick up, and the projection would
            // show a $0/0 % benefit. That is exactly the default hire prompt this dashboard must
            // never show, so the agentless path also goes through the benefit guard below.
            if (evidence.CurrentBacklog <= 0)
            {
                return Base(
                    evidence,
                    thresholdsCopy,
                    HiringOutcome.NoHire,
                    "No hire needed",
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{evidence.RoleName} has no agent in this project and no queued task. Its {evidence.CompletedTasks} completed task(s) in the last {lookbackDays:0} days are past work, not unsatisfied demand, so there is no capacity gap to fill. Revisit when a sustained queue forms."),
                    "High",
                    assumptions);
            }

            // Queued work with nobody to run it is unambiguous capacity evidence, not a
            // queue-timing guess, so it does not need the utilization series.
            return Hire(
                evidence,
                thresholdsCopy,
                utilization,
                assumptions,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The role has {evidence.CurrentBacklog} queued task(s) but no agent in this project; adding an agent restores capacity that does not exist today."));
        }

        var utilisationOver = utilization is { } percent &&
                              percent >= thresholdsCopy.UtilizationThresholdPercent;
        // The trigger uses capacity wait only. Average queue wait includes retry backoff (a task
        // can sit between attempts with every agent free), which is not evidence of a capacity
        // problem and must never by itself recommend a hire.
        var capacityWaitOver = evidence.AverageCapacityWait.TotalMinutes >= thresholdsCopy.QueueWaitThresholdMinutes;
        var sustainedDays = thresholdsCopy.EffectiveSustainedDays;
        var sustained = evidence.OverloadedDays >= sustainedDays;

        if (!sustained || (!utilisationOver && !capacityWaitOver))
        {
            var reason = utilization is null
                ? "the role has no measurable utilization"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"utilization is {utilization:0.#}% (threshold {thresholdsCopy.UtilizationThresholdPercent}%)");

            var capacityReason = string.Create(
                CultureInfo.InvariantCulture,
                $"average capacity wait is {evidence.AverageCapacityWait.TotalMinutes:0.#} min (threshold {thresholdsCopy.QueueWaitThresholdMinutes} min) across {evidence.CapacityWaitRuns} run(s) that waited for a free agent");

            return Base(
                evidence,
                thresholdsCopy,
                HiringOutcome.NoHire,
                "No hire needed",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Capacity is sufficient: {reason} and {capacityReason}. {evidence.OverloadedDays} of the last {evidence.ObservedDays} observed days were over a threshold; the sustained window is {sustainedDays} day(s). Retry backoff is excluded from capacity wait."),
                "High",
                assumptions);
        }

        return Hire(
            evidence,
            thresholdsCopy,
            utilization,
            assumptions,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{evidence.RoleName} ran at {utilization:0.#}% utilization with an average capacity wait of {evidence.AverageCapacityWait.TotalMinutes:0.#} min across {evidence.CapacityWaitRuns} saturated run(s), and {evidence.OverloadedDays} of {evidence.ObservedDays} days were over a threshold. The overload is sustained across the {sustainedDays}-day window."));
    }

    private static HiringRecommendation Hire(
        RoleHiringEvidence evidence,
        HiringThresholds thresholds,
        double? utilization,
        string assumptions,
        string explanation)
    {
        var lookbackDays = Math.Max(1d, evidence.Lookback.TotalDays);
        var periodDays = Math.Max(1d / 24d, evidence.Period.TotalDays);
        var extra = thresholds.ExtraAgents;

        var currentThroughput = evidence.CompletedTasks * periodDays / lookbackDays;
        var demandThroughput = (evidence.CompletedTasks + evidence.CurrentBacklog) * periodDays / lookbackDays;
        // An agentless role has no capacity today, so the added agents are the only capacity and
        // the projection is bounded by demand alone. Scaling from `max(1, 0)` would invent a
        // phantom baseline agent and hide the gain this hire would actually unlock.
        var capacityScaled = evidence.AgentCount > 0
            ? currentThroughput * (evidence.AgentCount + extra) / evidence.AgentCount
            : demandThroughput;
        var projectedThroughput = Math.Max(
            currentThroughput,
            Math.Min(demandThroughput, capacityScaled));

        var gain = Math.Max(0d, projectedThroughput - currentThroughput);
        var gainPercent = currentThroughput <= 0
            ? 100d
            : gain / currentThroughput * 100d;

        // A hire must have a measurable benefit, whether the role has agents or none at all.
        // When observed demand is already satisfied and the backlog is zero, extra capacity
        // cannot raise completed throughput; recommending a hire would be a default hire prompt
        // with a $0 benefit. The role can still look busy, so the explanation names the
        // utilization and asks for more evidence instead.
        if (gain <= 0.0001d)
        {
            return Base(
                evidence,
                thresholds,
                HiringOutcome.NoHire,
                "No hire needed",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Capacity matches observed demand: the role completed {evidence.CompletedTasks} task(s) with a current backlog of {evidence.CurrentBacklog} over the last {lookbackDays:0} days. Adding {extra} agent(s) would not increase completed throughput at this demand ({demandThroughput:0.##} per period), so the dashboard does not suggest a hire. Revisit when sustained queue depth or task arrivals rise."),
                "High",
                assumptions);
        }

        var currentRatePerDay = currentThroughput / periodDays;
        var projectedRatePerDay = projectedThroughput / periodDays;
        double? drainNow = evidence.CurrentBacklog > 0 && currentRatePerDay > 0
            ? evidence.CurrentBacklog / currentRatePerDay
            : null;
        double? drainAfter = evidence.CurrentBacklog > 0 && projectedRatePerDay > 0
            ? evidence.CurrentBacklog / projectedRatePerDay
            : null;

        // Cost is split so the card can explain itself: the extra completions carry the observed
        // variable run cost, and the extra agents carry the configured fixed cost per period.
        // A hire always has completed tasks (the minimum sample gates it), so the observed cost
        // is defined here; the nullable field only protects the no-sample cards.
        var observedCostPerCompleted = evidence.AverageCostPerCompletedTask ?? 0m;
        var extraVariableCost = (decimal)gain * observedCostPerCompleted;
        var extraFixedCost = extra * thresholds.AgentCostPerPeriodUsd;
        var extraCost = extraVariableCost + extraFixedCost;
        var projectedCost = evidence.CurrentPeriodCost + extraCost;

        // A real break-even: fixed added spend ÷ (value per completed task − observed variable
        // cost per completed task). No value assumption means no break-even claim.
        double? breakEvenTasks = null;
        double? breakEvenPayback = null;
        var breakEvenConfigured = thresholds.HasValueAssumption;
        if (breakEvenConfigured)
        {
            var netValuePerTask = thresholds.ValuePerCompletedTaskUsd - observedCostPerCompleted;
            if (netValuePerTask > 0m)
            {
                breakEvenTasks = extraFixedCost <= 0m
                    ? 0d
                    : (double)(extraFixedCost / netValuePerTask);
                if (breakEvenTasks is { } tasks && gain > 0.0001d)
                {
                    breakEvenPayback = tasks / gain;
                }
                else if (breakEvenTasks == 0d)
                {
                    breakEvenPayback = 0d;
                }
            }
        }

        var breakEvenReached = breakEvenTasks is { } required && gain >= required;

        // Spend to date already contains the current period, so only the extra period cost is
        // added; adding projectedPeriodCost too would double-count the current period.
        var withinBudget = evidence.ProjectBudgetUsd is not { } budget ||
                           evidence.ProjectSpentToDateUsd + extraCost <= budget;

        var confidence = evidence.CompletedTasks >= thresholds.MinCompletedTasks * 2 &&
                         evidence.OverloadedDays >= thresholds.EffectiveSustainedDays + 2 &&
                         utilization is { } percent &&
                         percent >= thresholds.UtilizationThresholdPercent + 10
            ? "High"
            : "Medium";

        var headline = string.Create(
            CultureInfo.InvariantCulture,
            $"Hire {extra} more {evidence.RoleName} agent(s)");

        var detail = string.Create(
            CultureInfo.InvariantCulture,
            $"{explanation} Adding {extra} agent(s) ({evidence.AgentCount} → {evidence.AgentCount + extra}) is projected to complete {projectedThroughput:0.##} tasks per period instead of {currentThroughput:0.##} (+{gainPercent:0.#}%), and to drain the current {evidence.CurrentBacklog}-task queue in {FormatDays(drainAfter)} instead of {FormatDays(drainNow)}. The added throughput carries ${extraVariableCost:0.00} variable run cost and ${extraFixedCost:0.00} fixed agent cost per period, ${extraCost:0.00} in total at the observed ${observedCostPerCompleted:0.00} per completed task. Break-even: {BreakEvenText(breakEvenTasks, breakEvenReached, thresholds)}.");

        if (!withinBudget)
        {
            detail += " Warning: the projected period cost would exceed the project budget.";
        }

        return new HiringRecommendation(
            evidence.RoleId,
            evidence.RoleName,
            HiringOutcome.Hire,
            headline,
            detail,
            confidence,
            assumptions,
            extra,
            evidence.AgentCount,
            evidence.CompletedTasks,
            evidence.OverloadedDays,
            thresholds.EffectiveSustainedDays,
            currentThroughput,
            projectedThroughput,
            gainPercent,
            drainNow,
            drainAfter,
            evidence.AverageCostPerCompletedTask,
            extraVariableCost,
            extraFixedCost,
            extraCost,
            projectedCost,
            breakEvenTasks,
            breakEvenPayback,
            breakEvenConfigured,
            breakEvenReached,
            withinBudget);
    }

    private static string BreakEvenText(double? tasks, bool reached, HiringThresholds thresholds)
    {
        if (!thresholds.HasValueAssumption)
        {
            return "not modelled (set a task value and per-agent cost in settings)";
        }

        if (tasks is null)
        {
            return "not achievable at the configured task value";
        }

        var label = string.Create(CultureInfo.InvariantCulture, $"{tasks:0.##} extra task(s)/period");
        return reached ? $"{label}, covered by the projected gain" : $"{label}, not yet covered";
    }

    private static HiringRecommendation Base(
        RoleHiringEvidence evidence,
        HiringThresholds thresholds,
        HiringOutcome outcome,
        string headline,
        string explanation,
        string confidence,
        string assumptions)
    {
        var lookbackDays = Math.Max(1d, evidence.Lookback.TotalDays);
        var periodDays = Math.Max(1d / 24d, evidence.Period.TotalDays);
        var currentThroughput = evidence.CompletedTasks * periodDays / lookbackDays;

        return new HiringRecommendation(
            evidence.RoleId,
            evidence.RoleName,
            outcome,
            headline,
            explanation,
            confidence,
            assumptions,
            thresholds.ExtraAgents,
            evidence.AgentCount,
            evidence.CompletedTasks,
            evidence.OverloadedDays,
            thresholds.EffectiveSustainedDays,
            currentThroughput,
            currentThroughput,
            0d,
            null,
            null,
            evidence.AverageCostPerCompletedTask,
            0m,
            0m,
            0m,
            evidence.CurrentPeriodCost,
            null,
            null,
            thresholds.HasValueAssumption,
            false,
            evidence.ProjectBudgetUsd is not { } budget ||
            evidence.ProjectSpentToDateUsd + evidence.CurrentPeriodCost <= budget);
    }

    private static string BuildAssumptions(RoleHiringEvidence evidence, HiringThresholds thresholds)
    {
        var observedCost = evidence.AverageCostPerCompletedTask is { } average
            ? $"the observed average ${average:0.00} per completed task from persisted run cost"
            : "no observed per-completion cost yet because the role has no completed task in the window";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Assumes linear capacity scaling: {evidence.AgentCount} agent(s) completing {evidence.CompletedTasks} task(s) can scale to {evidence.AgentCount + thresholds.ExtraAgents} agents at the same task mix, capped by observed demand (completed + current backlog). Cost uses {observedCost} plus a configured ${thresholds.AgentCostPerPeriodUsd:0.00} fixed cost per extra agent per period; break-even = fixed added spend ÷ (${thresholds.ValuePerCompletedTaskUsd:0.00} value per completed task − observed variable cost), so it is only claimed when a task value is configured. Utilization is run time divided by agent capacity over the observed (elapsed) part of the window, so an open run stops at the current time. Capacity wait is the part of Ready-to-run-start wait during which every agent of the role was busy; retry backoff and merely sitting in the queue while agents were free are excluded. Lookback {Math.Max(1d, evidence.Lookback.TotalDays):0} days; thresholds: {thresholds.MinCompletedTasks} completed tasks, {thresholds.UtilizationThresholdPercent}% utilization, {thresholds.QueueWaitThresholdMinutes} min capacity wait, sustained over {thresholds.EffectiveSustainedDays} day(s).");
    }

    private static string FormatDays(double? days) =>
        days is null ? "—" : string.Create(CultureInfo.InvariantCulture, $"{days:0.#} d");
}
