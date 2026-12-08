using AgentAtrium.Core.Metrics;

namespace AgentAtrium.Tests.Metrics;

public sealed class HiringRecommendationTests
{
    private static readonly HiringThresholds Thresholds = new(
        MinCompletedTasks: 8,
        LookbackDays: 28,
        SustainedWindowDays: 7,
        UtilizationThresholdPercent: 85,
        QueueWaitThresholdMinutes: 20,
        ExtraAgents: 1);

    [Fact]
    public void NoWork_SaysNoHireNeededAndNeverPrompts()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 0, runs: 0, backlog: 0),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Equal("No hire needed", recommendation.Headline);
        Assert.False(recommendation.CanHire);
        Assert.Contains("No completed work", recommendation.Explanation);
        Assert.Equal(0m, recommendation.ExtraCostPerPeriod);
    }

    [Fact]
    public void LowSample_SaysNotEnoughDataInsteadOfGuessing()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 3, runs: 5, backlog: 4, utilization: 99, averageWaitMinutes: 90, overloadedDays: 10),
            Thresholds);

        Assert.Equal(HiringOutcome.NotEnoughData, recommendation.Outcome);
        Assert.Equal("Not enough data", recommendation.Headline);
        Assert.False(recommendation.CanHire);
        Assert.Contains("minimum sample is 8", recommendation.Explanation);
        Assert.Contains("NotEnoughData", recommendation.Outcome.ToString());
    }

    [Fact]
    public void SufficientCapacity_SaysNoHireNeeded()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 40, runs: 50, backlog: 2, utilization: 42, averageWaitMinutes: 4, overloadedDays: 1),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Equal("No hire needed", recommendation.Headline);
        Assert.False(recommendation.CanHire);
        Assert.Contains("Capacity is sufficient", recommendation.Explanation);
        Assert.Contains("42", recommendation.Explanation);
    }

    [Fact]
    public void OverloadThatIsNotSustained_SaysNoHireNeeded()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 30, runs: 40, backlog: 10, utilization: 96, averageWaitMinutes: 80, overloadedDays: 3),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Contains("sustained window is 7", recommendation.Explanation);
    }

    [Fact]
    public void SustainedOverload_RecommendsAHireWithSpeedupCostAndBreakEven()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 30,
                runs: 45,
                backlog: 20,
                utilization: 96,
                averageWaitMinutes: 55,
                overloadedDays: 9,
                averageCost: 1.25m,
                projectBudget: 200m,
                projectSpent: 10m),
            Thresholds with { AgentCostPerPeriodUsd = 10m, ValuePerCompletedTaskUsd = 5m });

        Assert.Equal(HiringOutcome.Hire, recommendation.Outcome);
        Assert.True(recommendation.CanHire);
        Assert.Equal("Hire recommended", recommendation.StatusLabel);
        Assert.Contains("Hire 1 more Programmer", recommendation.Headline);
        Assert.Equal(1, recommendation.ExtraAgents);
        Assert.True(recommendation.ProjectedThroughputPerPeriod > recommendation.CurrentThroughputPerPeriod);
        Assert.True(recommendation.ThroughputGainPercent > 0);
        Assert.NotNull(recommendation.ProjectedQueueDrainDays);
        Assert.NotNull(recommendation.CurrentQueueDrainDays);
        Assert.True(recommendation.ProjectedQueueDrainDays < recommendation.CurrentQueueDrainDays);
        Assert.Equal(1.25m, recommendation.CostPerCompletedTask);
        Assert.True(recommendation.ExtraVariableCostPerPeriod > 0m);
        Assert.Equal(10m, recommendation.ExtraFixedCostPerPeriod);
        Assert.True(recommendation.ExtraCostPerPeriod > 0m);
        Assert.True(recommendation.BreakEvenConfigured);
        Assert.NotNull(recommendation.BreakEvenExtraTasksPerPeriod);
        Assert.True(recommendation.BreakEvenExtraTasksPerPeriod > 0);
        Assert.True(recommendation.WithinProjectBudget);
        Assert.Contains("linear capacity scaling", recommendation.Assumptions);
        Assert.Contains("persisted run cost", recommendation.Assumptions);
        Assert.Contains("break-even = fixed added spend", recommendation.Assumptions);
        Assert.Contains("Capacity wait", recommendation.Assumptions);
    }

    [Fact]
    public void ZeroAtCapacityWaitsWithHighAverageWait_DoesNotRecommendAHire()
    {
        // The role is idle (low utilization) and no run ever waited for a free agent. A large
        // average wait here is retry backoff, not capacity evidence, so a hire would be false.
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 30,
                runs: 45,
                backlog: 8,
                utilization: 3.9,
                averageWaitMinutes: 90,
                capacityWaitMinutes: 0,
                capacityWaitRuns: 0,
                overloadedDays: 0),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Equal("No hire needed", recommendation.Headline);
        Assert.False(recommendation.CanHire);
        Assert.Contains("average capacity wait is 0 min", recommendation.Explanation);
        Assert.Contains("Retry backoff is excluded", recommendation.Explanation);
    }

    [Fact]
    public void HireWithoutAValueAssumption_SaysBreakEvenIsNotModelled()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 30,
                runs: 45,
                backlog: 20,
                utilization: 96,
                averageWaitMinutes: 55,
                overloadedDays: 9,
                averageCost: 1.25m),
            Thresholds);

        Assert.Equal(HiringOutcome.Hire, recommendation.Outcome);
        Assert.False(recommendation.BreakEvenConfigured);
        Assert.Null(recommendation.BreakEvenExtraTasksPerPeriod);
        Assert.Contains("Not modelled", recommendation.BreakEvenLabel);
        Assert.Contains("not modelled", recommendation.Explanation);
    }

    [Fact]
    public void ConfiguredEconomics_ComputesARealBreakEvenAndPayback()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 30,
                runs: 45,
                backlog: 20,
                utilization: 96,
                averageWaitMinutes: 55,
                overloadedDays: 9,
                averageCost: 1.25m),
            Thresholds with { AgentCostPerPeriodUsd = 10m, ValuePerCompletedTaskUsd = 5m });

        // Fixed cost 10 / net value per task (5 - 1.25 = 3.75) = 2.67 extra tasks per period.
        Assert.Equal((double)(10m / 3.75m), recommendation.BreakEvenExtraTasksPerPeriod!.Value, 3);
        Assert.NotNull(recommendation.BreakEvenPaybackPeriods);
        Assert.True(recommendation.BreakEvenReached);
        Assert.Contains("covered by the projected gain", recommendation.BreakEvenLabel);
    }

    [Fact]
    public void SustainedOverloadWithoutSpareDemand_SaysNoHireNeeded()
    {
        // A busy role with no queue has no unsatisfied observed demand. Adding an agent cannot
        // raise completed throughput in the projection, so a hire card with a $0 benefit would be
        // a default hire prompt. The dashboard must say no hire is needed on this evidence.
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 10,
                runs: 10,
                backlog: 0,
                utilization: 99,
                averageWaitMinutes: 40,
                overloadedDays: 8,
                averageCost: 1m,
                projectBudget: 1000m,
                projectSpent: 0m),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Equal("No hire needed", recommendation.Headline);
        Assert.False(recommendation.CanHire);
        Assert.Contains("would not increase completed throughput", recommendation.Explanation);
        Assert.Equal(0m, recommendation.ExtraCostPerPeriod);
    }

    [Fact]
    public void NoCompletedTasks_ReportsNoCostPerCompletedTask()
    {
        // Runs exist but nothing completed in the window. A cost-per-run number under a
        // "Cost / completed" label would be wrong, so the figure is absent and the assumptions say
        // why instead of inventing a per-completion cost.
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 0, runs: 4, backlog: 0, averageCost: null),
            Thresholds);

        Assert.Equal(HiringOutcome.NotEnoughData, recommendation.Outcome);
        Assert.Null(recommendation.CostPerCompletedTask);
        Assert.Contains("no observed per-completion cost", recommendation.Assumptions);
    }

    [Fact]
    public void RoleWithoutAnyAgent_WithRealWork_IsAHire()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(completed: 12, runs: 12, backlog: 5, agentCount: 0, utilization: null, averageWaitMinutes: 0, overloadedDays: 0),
            Thresholds);

        Assert.Equal(HiringOutcome.Hire, recommendation.Outcome);
        Assert.Contains("no agent", recommendation.Explanation);
        Assert.True(recommendation.ProjectedThroughputPerPeriod > recommendation.CurrentThroughputPerPeriod);
        Assert.True(recommendation.ThroughputGainPercent > 0);
    }

    [Fact]
    public void AgentRemovedAfterTheWorkWithNoBacklog_SaysNoHireNeeded()
    {
        // Regression: agents were removed after completing the lookback work, so the role now has
        // zero agents but no queued task. Demand is already satisfied, the projection gains 0 %
        // throughput and a hire would cost money for nothing. The agentless path must not bypass
        // the benefit guard (review finding on HiringProjection.cs).
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 12,
                runs: 12,
                backlog: 0,
                agentCount: 0,
                utilization: null,
                averageWaitMinutes: 0,
                overloadedDays: 0,
                averageCost: 1m),
            Thresholds);

        Assert.Equal(HiringOutcome.NoHire, recommendation.Outcome);
        Assert.Equal("No hire needed", recommendation.Headline);
        Assert.Equal("No hire needed", recommendation.StatusLabel);
        Assert.False(recommendation.CanHire);
        Assert.Equal(0d, recommendation.ThroughputGainPercent);
        Assert.Equal(0m, recommendation.ExtraCostPerPeriod);
        Assert.Equal(0m, recommendation.ExtraFixedCostPerPeriod);
        Assert.Contains("no agent", recommendation.Explanation);
        Assert.Contains("no queued task", recommendation.Explanation);
        Assert.Contains("past work, not unsatisfied demand", recommendation.Explanation);
    }

    [Fact]
    public void AgentlessRoleWithQueueAndNoCompletions_IsAHireWithRestoredCapacity()
    {
        // With no agent there is no baseline agent to scale from. The projection must treat the
        // added agents as the only capacity (bounded by demand), not scale from a phantom agent.
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 0,
                runs: 0,
                backlog: 6,
                agentCount: 0,
                utilization: null,
                averageWaitMinutes: 0,
                overloadedDays: 0,
                averageCost: null),
            Thresholds with { MinCompletedTasks = 0 });

        Assert.Equal(HiringOutcome.Hire, recommendation.Outcome);
        Assert.True(recommendation.ProjectedThroughputPerPeriod > 0);
        Assert.True(recommendation.ThroughputGainPercent > 0);
        Assert.Contains("no agent", recommendation.Explanation);
    }

    [Fact]
    public void ProjectBudgetOverrun_IsFlagged()
    {
        var recommendation = HiringRecommendationCalculator.Evaluate(
            Evidence(
                completed: 30,
                runs: 45,
                backlog: 20,
                utilization: 96,
                averageWaitMinutes: 55,
                overloadedDays: 9,
                averageCost: 5m,
                projectBudget: 12m,
                projectSpent: 10m),
            Thresholds);

        Assert.Equal(HiringOutcome.Hire, recommendation.Outcome);
        Assert.False(recommendation.WithinProjectBudget);
        Assert.Contains("exceed the project budget", recommendation.Explanation);
    }

    private static RoleHiringEvidence Evidence(
        int completed,
        int runs,
        int backlog,
        double? utilization = 20,
        double averageWaitMinutes = 1,
        int overloadedDays = 0,
        decimal? averageCost = 0.5m,
        int agentCount = 1,
        decimal? projectBudget = 100m,
        decimal projectSpent = 0m,
        double? capacityWaitMinutes = null,
        int capacityWaitRuns = 0) =>
        new(
            Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"),
            "Programmer",
            agentCount,
            completed,
            runs,
            backlog,
            utilization,
            TimeSpan.FromMinutes(averageWaitMinutes),
            TimeSpan.FromMinutes(averageWaitMinutes),
            overloadedDays,
            ObservedDays: 28,
            averageCost,
            CostInLookback: (averageCost ?? 0m) * completed,
            Lookback: TimeSpan.FromDays(28),
            Period: TimeSpan.FromDays(7),
            CurrentPeriodCost: (averageCost ?? 0m) * Math.Max(1, completed / 4m),
            projectBudget,
            projectSpent,
            TimeSpan.FromMinutes(capacityWaitMinutes ?? averageWaitMinutes),
            capacityWaitRuns);
}
