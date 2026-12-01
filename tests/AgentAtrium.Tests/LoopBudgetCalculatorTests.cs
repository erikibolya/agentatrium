using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests;

/// <summary>
/// The budget gate is pure decimal arithmetic. These tests pin the boundary: a budget is
/// exhausted at equality, not only above it, and the optional daily budget is ignored when null.
/// </summary>
public sealed class LoopBudgetCalculatorTests
{
    [Theory]
    [InlineData("9.99", false)]
    [InlineData("10.00", true)]
    [InlineData("10.01", true)]
    public void ProjectBudget_StopsAtAndAboveTheLimit(string totalSpent, bool exhausted)
    {
        var decision = LoopBudgetCalculator.Evaluate(
            decimal.Parse(totalSpent, System.Globalization.CultureInfo.InvariantCulture),
            projectBudgetUsd: 10m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: null);

        Assert.Equal(exhausted, decision.Exhausted);
        if (exhausted)
        {
            Assert.Equal(LoopBudgetGate.Project, decision.Gate);
            Assert.Equal(decimal.Parse(totalSpent, System.Globalization.CultureInfo.InvariantCulture), decision.SpentUsd);
            Assert.Equal(10m, decision.LimitUsd);
            Assert.Contains("project budget", decision.Detail);
        }
        else
        {
            Assert.Equal(LoopBudgetGate.None, decision.Gate);
            Assert.Empty(decision.Detail);
        }
    }

    [Fact]
    public void ZeroProjectBudget_AllowsNoSpendAndIsExhausted()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 0m,
            projectBudgetUsd: 0m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: null);

        Assert.True(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.Project, decision.Gate);
        Assert.Equal(0m, decision.SpentUsd);
        Assert.Equal(0m, decision.LimitUsd);
        Assert.Contains("exhausted", decision.Detail);
    }

    [Fact]
    public void ZeroDailyBudget_AllowsNoSpendTodayAndIsExhausted()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 0m,
            projectBudgetUsd: 10m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: 0m);

        Assert.True(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.Daily, decision.Gate);
        Assert.Equal(0m, decision.SpentUsd);
        Assert.Equal(0m, decision.LimitUsd);
    }

    [Fact]
    public void NegativeProjectBudget_IsInvalidAndTreatedAsExhausted()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 0m,
            projectBudgetUsd: -1m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: null);

        Assert.True(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.Project, decision.Gate);
        Assert.Equal(-1m, decision.LimitUsd);
        Assert.Contains("invalid (negative)", decision.Detail);
    }

    [Fact]
    public void NegativeDailyBudget_IsInvalidAndTreatedAsExhausted()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 0m,
            projectBudgetUsd: 10m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: -5m);

        Assert.True(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.Daily, decision.Gate);
        Assert.Equal(-5m, decision.LimitUsd);
        Assert.Contains("invalid (negative)", decision.Detail);
    }

    [Theory]
    [InlineData("4.99", false)]
    [InlineData("5.00", true)]
    [InlineData("5.01", true)]
    public void DailyBudget_StopsAtAndAboveTheLimit(string spentToday, bool exhausted)
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 1m,
            projectBudgetUsd: 100m,
            spentTodayUsd: decimal.Parse(spentToday, System.Globalization.CultureInfo.InvariantCulture),
            dailyBudgetUsd: 5m);

        Assert.Equal(exhausted, decision.Exhausted);
        if (exhausted)
        {
            Assert.Equal(LoopBudgetGate.Daily, decision.Gate);
            Assert.Contains("daily budget", decision.Detail);
            Assert.Contains("today (UTC)", decision.Detail);
        }
        else
        {
            Assert.Equal(LoopBudgetGate.None, decision.Gate);
        }
    }

    [Fact]
    public void DailyBudget_WhenNull_IsIgnored()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 1m,
            projectBudgetUsd: 100m,
            spentTodayUsd: 1_000_000m,
            dailyBudgetUsd: null);

        Assert.False(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.None, decision.Gate);
    }

    [Fact]
    public void ProjectBudget_IsCheckedBeforeTheDailyBudget()
    {
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 10m,
            projectBudgetUsd: 10m,
            spentTodayUsd: 5m,
            dailyBudgetUsd: 5m);

        Assert.True(decision.Exhausted);
        Assert.Equal(LoopBudgetGate.Project, decision.Gate);
    }

    [Fact]
    public void DecimalPrecision_IsNotRoundedToDouble()
    {
        // A double would round this into 10 and report equality; decimal keeps it above the limit.
        var decision = LoopBudgetCalculator.Evaluate(
            totalSpentUsd: 10.000000000000000001m,
            projectBudgetUsd: 10m,
            spentTodayUsd: 0m,
            dailyBudgetUsd: null);

        Assert.Equal(LoopBudgetGate.Project, decision.Gate);
        Assert.Equal(10.000000000000000001m, decision.SpentUsd);
    }
}
