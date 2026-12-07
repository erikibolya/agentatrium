using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Deterministic unit tests for the cross-project fair-share policy. The policy is a pure function
/// of the ordered project ids and the pool capacity, so these tests pin the exact slot allocation
/// and the exact next project without a database or a clock.
/// </summary>
public sealed class SupervisorFairShareTests
{
    private static readonly Guid Oldest = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Middle = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Newest = Guid.Parse("00000000-0000-0000-0000-000000000003");

    [Fact]
    public void Allocate_TwoProjectsAndCapacityTwo_GivesEveryProjectOneSlot()
    {
        var shares = SupervisorFairShare.Allocate([Oldest, Newest], capacity: 2);

        Assert.Equal([Oldest, Newest], shares.Select(share => share.ProjectId));
        Assert.All(shares, share => Assert.Equal(1, share.Slots));
    }

    [Fact]
    public void Allocate_CapacityThreeAndTwoProjects_GivesTheOldestTheSpareSlot()
    {
        var shares = SupervisorFairShare.Allocate([Oldest, Newest], capacity: 3);

        Assert.Equal(2, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Newest).Slots);
    }

    [Fact]
    public void Allocate_CapacityThreeAndThreeProjects_GivesEveryProjectOneSlot()
    {
        var shares = SupervisorFairShare.Allocate([Oldest, Middle, Newest], capacity: 3);

        Assert.All(shares, share => Assert.Equal(1, share.Slots));
    }

    [Fact]
    public void Allocate_CapacitySmallerThanProjectCount_LeavesTheNewestWaiting()
    {
        var shares = SupervisorFairShare.Allocate([Oldest, Middle, Newest], capacity: 2);

        Assert.Equal(1, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Middle).Slots);
        Assert.Equal(0, shares.Single(share => share.ProjectId == Newest).Slots);
    }

    [Fact]
    public void ChooseNext_WithNoInFlight_StartsTheOldestProject()
    {
        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Newest],
            new Dictionary<Guid, int>(),
            capacity: 2);

        Assert.Equal(Oldest, next);
    }

    [Fact]
    public void ChooseNext_WhenTheOldestHoldsItsShare_PicksTheWaitingProject()
    {
        // This is the regression: with capacity 2 the first project must not receive both slots
        // while the second project has none.
        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Newest],
            new Dictionary<Guid, int> { [Oldest] = 1 },
            capacity: 2);

        Assert.Equal(Newest, next);
    }

    [Fact]
    public void ChooseNext_WhenThePoolIsFull_ReturnsNull()
    {
        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Newest],
            new Dictionary<Guid, int> { [Oldest] = 1, [Newest] = 1 },
            capacity: 2);

        Assert.Null(next);
    }

    [Fact]
    public void ChooseNext_ForALoneProject_UsesEverySpareSlot()
    {
        var inFlight = new Dictionary<Guid, int>();
        var chosen = new List<Guid?>();

        for (var slot = 0; slot < 3; slot++)
        {
            var next = SupervisorFairShare.ChooseNext([Oldest], inFlight, capacity: 3);
            chosen.Add(next);
            if (next is { } projectId)
            {
                inFlight[projectId] = inFlight.GetValueOrDefault(projectId) + 1;
            }
        }

        Assert.All(chosen, projectId => Assert.Equal(Oldest, projectId));
        Assert.Equal(3, inFlight[Oldest]);
    }

    [Fact]
    public void ChooseNext_WhenAProjectIsNoLongerEligible_GivesTheSpareToTheReadyProject()
    {
        // The newest project still holds one pipeline but is no longer eligible (it was paused or
        // found no work). The oldest project may use the freed spare slot.
        var next = SupervisorFairShare.ChooseNext(
            [Oldest],
            new Dictionary<Guid, int> { [Oldest] = 1, [Newest] = 1 },
            capacity: 3);

        Assert.Equal(Oldest, next);
    }

    [Fact]
    public void Allocate_WithNoEligibleProject_ReturnsAnEmptyPlan()
    {
        Assert.Empty(SupervisorFairShare.Allocate([], capacity: 2));
    }
}
