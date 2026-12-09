using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Domain;

/// <summary>
/// The temporary-boost policy is pure, so its invariants are asserted exactly: additive capacity,
/// the reserved reviewer lane, the physical worker cap, the per-project cap and fair share beside
/// another ready project.
/// </summary>
public sealed class TemporaryBoostPlannerTests
{
    [Fact]
    public void Plan_IsAdditiveAndNeverTouchesThePermanentRoster()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 2,
            permanentInProject: 2,
            totalPermanent: 2,
            workerLaneCapacity: 8));

        Assert.Equal(2, plan.GrantedAgents);
        Assert.Equal(2, plan.ExtraSlots);
        Assert.False(plan.Capped);
        Assert.Null(plan.Warning);
        Assert.Equal(2, plan.PermanentAgentsInProject);
        Assert.Equal(2, plan.TotalPermanentAgents);
        Assert.Equal(8, plan.WorkerLaneCapacity);
    }

    [Fact]
    public void Plan_ReservesTheReviewerLaneAndGrantsNothingWhenOnlyThatLaneIsLeft()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 1,
            permanentInProject: 1,
            totalPermanent: 1,
            workerLaneCapacity: 2));

        Assert.Equal(0, plan.GrantedAgents);
        Assert.Equal(1, plan.ReviewerReservedLanes);
        Assert.Equal(0, plan.WorkerAvailableSlots);
        Assert.True(plan.Capped);
        Assert.NotNull(plan.Warning);
    }

    [Fact]
    public void Plan_CapsAtTheWorkerLaneCapacityMinusPermanentAndReservedLanes()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 8,
            permanentInProject: 1,
            totalPermanent: 1,
            workerLaneCapacity: 3));

        Assert.Equal(1, plan.GrantedAgents);
        Assert.Equal(1, plan.WorkerAvailableSlots);
        Assert.Contains("Capped at 1 of 8", plan.Warning);
    }

    [Fact]
    public void Plan_CapsAtTheProjectTemporaryLimit()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 6,
            activeInProject: 3,
            permanentInProject: 0,
            totalPermanent: 0,
            workerLaneCapacity: 12,
            maxPerProject: 8));

        Assert.Equal(5, plan.GrantedAgents);
        Assert.Equal(5, plan.ProjectTemporaryRemaining);
        Assert.Contains("at most 8 temporary", plan.Warning);
    }

    [Fact]
    public void Plan_KeepsAFairShareForAnotherReadyProject()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 4,
            permanentInProject: 1,
            totalPermanent: 2,
            workerLaneCapacity: 6,
            otherReadyProjects: 1));

        // Five work lanes / two projects = 2 per project; one is already held by this project's
        // permanent agent, so the boost may add one without starving the other ready project.
        Assert.Equal(1, plan.GrantedAgents);
        Assert.Equal(1, plan.FairShareLimit);
        Assert.Contains("fair share", plan.Warning);
    }

    [Fact]
    public void Plan_SecondBoostCannotExceedTheProjectsFairShare()
    {
        // The project already runs two temporary agents and one permanent agent. With five work
        // lanes shared by two ready projects, its fair share is two lanes in total, so a second
        // boost must grant nothing instead of taking the other project's lane.
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 4,
            activeInProject: 2,
            permanentInProject: 1,
            totalPermanent: 1,
            activeGlobal: 2,
            workerLaneCapacity: 6,
            otherReadyProjects: 1));

        Assert.Equal(0, plan.FairShareLimit);
        Assert.Equal(0, plan.GrantedAgents);
        Assert.True(plan.Capped);
    }

    [Fact]
    public void Plan_DoesNotApplyFairShareWhenNoOtherProjectIsReady()
    {
        var plan = TemporaryBoostPlanner.Plan(Input(
            requested: 3,
            permanentInProject: 1,
            totalPermanent: 1,
            workerLaneCapacity: 8,
            otherReadyProjects: 0));

        Assert.Equal(3, plan.GrantedAgents);
        Assert.Null(plan.FairShareLimit);
    }

    [Fact]
    public void DistributeRoles_NeverExceedsTheGrantedTotalAndPreservesRequestOrder()
    {
        var requested = new[]
        {
            new TemporaryBoostRoleAllocation(Guid.NewGuid(), "Designer", 2),
            new TemporaryBoostRoleAllocation(Guid.NewGuid(), "Programmer", 3)
        };

        var distributed = TemporaryBoostPlanner.DistributeRoles(requested, 3);

        Assert.Equal(3, distributed.Sum(role => role.Agents));
        Assert.Equal(["Designer", "Programmer"], distributed.Select(role => role.RoleName));
        Assert.Equal([2, 1], distributed.Select(role => role.Agents));
    }

    [Fact]
    public void DistributeDemand_RoundRobinsAcrossTheWaitingRoles()
    {
        var demand = new[]
        {
            new TemporaryBoostRoleAllocation(Guid.NewGuid(), "Build", 3),
            new TemporaryBoostRoleAllocation(Guid.NewGuid(), "Design", 2)
        };

        var balanced = TemporaryBoostPlanner.DistributeDemand(demand, 3);
        Assert.Equal(3, balanced.Sum(role => role.Agents));
        Assert.Equal(["Build", "Design"], balanced.Select(role => role.RoleName));
        Assert.Equal([2, 1], balanced.Select(role => role.Agents));

        // The whole demand is staffed when the grant covers it; no role is inflated past its deficit.
        var full = TemporaryBoostPlanner.DistributeDemand(demand, 8);
        Assert.Equal(5, full.Sum(role => role.Agents));
        Assert.Equal([3, 2], full.Select(role => role.Agents));

        Assert.Empty(TemporaryBoostPlanner.DistributeDemand(demand, 0));
    }

    private static TemporaryBoostPlanningInput Input(
        int requested,
        int activeInProject = 0,
        int permanentInProject = 0,
        int totalPermanent = 0,
        int workerLaneCapacity = 8,
        int maxPerBoost = 8,
        int maxPerProject = 8,
        int otherReadyProjects = 0,
        int activeGlobal = 0,
        int reviewerReserved = 1) =>
        new(
            requested,
            maxPerBoost,
            maxPerProject,
            activeInProject,
            permanentInProject,
            totalPermanent,
            activeGlobal,
            workerLaneCapacity,
            reviewerReserved,
            otherReadyProjects);
}
