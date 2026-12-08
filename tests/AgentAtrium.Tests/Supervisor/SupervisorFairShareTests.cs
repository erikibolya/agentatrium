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
    private static readonly Guid Paused = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private static readonly Guid Fourth = Guid.Parse("00000000-0000-0000-0000-000000000004");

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
        var newest = shares.Single(share => share.ProjectId == Newest);
        Assert.Equal(0, newest.Slots);
        Assert.True(newest.Waiting, "A zero-slot ready project is still waiting for a slot.");
    }

    [Fact]
    public void Allocate_CapacitySmallerThanProjectCount_RotatesTheGuaranteedSlot()
    {
        // The next scheduling decision starts at the middle project, so a project that waited in
        // the previous pass is not permanently starved by the oldest-first order.
        var shares = SupervisorFairShare.Allocate(
            [Oldest, Middle, Newest],
            capacity: 2,
            rotationOffset: 1);

        Assert.Equal(0, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Middle).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Newest).Slots);
        Assert.True(shares.Single(share => share.ProjectId == Oldest).Waiting);
    }

    [Fact]
    public void Allocate_RotationOffsetMovesTheSpareSlot()
    {
        var shares = SupervisorFairShare.Allocate(
            [Oldest, Newest],
            capacity: 3,
            rotationOffset: 1);

        Assert.Equal(1, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(2, shares.Single(share => share.ProjectId == Newest).Slots);
    }

    [Fact]
    public void Allocate_NormalisesANegativeOrOverflowingRotationOffset()
    {
        var negative = SupervisorFairShare.Allocate(
            [Oldest, Middle, Newest],
            capacity: 2,
            rotationOffset: -1);
        var overflowing = SupervisorFairShare.Allocate(
            [Oldest, Middle, Newest],
            capacity: 2,
            rotationOffset: 2);

        Assert.Equal(1, negative.Single(share => share.ProjectId == Newest).Slots);
        Assert.Equal(
            negative.Select(share => share.Slots),
            overflowing.Select(share => share.Slots));
    }

    [Fact]
    public void ChooseNext_WithRotation_ServesTheProjectThatWaited()
    {
        var inFlight = new Dictionary<Guid, int>();

        var first = SupervisorFairShare.ChooseNext([Oldest, Middle, Newest], inFlight, 2, rotationOffset: 1);
        Assert.Equal(Middle, first);
        inFlight[first!.Value] = 1;

        var second = SupervisorFairShare.ChooseNext([Oldest, Middle, Newest], inFlight, 2, rotationOffset: 1);
        Assert.Equal(Newest, second);
        inFlight[second!.Value] = 1;

        Assert.Null(SupervisorFairShare.ChooseNext([Oldest, Middle, Newest], inFlight, 2, rotationOffset: 1));
    }

    [Fact]
    public void ChooseNext_BreaksAnEqualDeficitByRotationPositionNotCallerOrder()
    {
        // Capacity 2, three projects, and the middle project already holds a slot. The rotation
        // starts at the newest project (offset 2), so it is ahead of the oldest in rotation order
        // even though the oldest comes first in the caller's list. Both have a one-slot deficit;
        // the rotation position must decide, so the newest project gets the freed slot.
        var inFlight = new Dictionary<Guid, int> { [Middle] = 1 };

        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Middle, Newest],
            inFlight,
            capacity: 2,
            rotationOffset: 2);

        Assert.Equal(Newest, next);
    }

    [Fact]
    public void ChooseNext_WhenTheMiddleProjectFinishesFirst_ServesTheNewestWaitingProject()
    {
        // Initial plan at offset 0 serves the two oldest projects, so the newest one is waiting and
        // the worker points the next rotation at it (index 2). When the middle project finishes
        // first, the freed slot must go to the newest project; the middle project must not take it
        // straight back just because it is older.
        var before = SupervisorFairShare.Allocate([Oldest, Middle, Newest], capacity: 2);
        var waitingIndex = before
            .Select((share, index) => (share, index))
            .Single(row => row.share.ProjectId == Newest && row.share.Slots == 0)
            .index;
        Assert.Equal(2, waitingIndex);

        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Middle, Newest],
            new Dictionary<Guid, int> { [Oldest] = 1 },
            capacity: 2,
            rotationOffset: waitingIndex);

        Assert.Equal(Newest, next);
    }

    [Fact]
    public void NextRotation_PointsJustAfterTheProjectThatWasServed()
    {
        // The worker filled a plan that served the two oldest projects (offset 0, capacity 2), so
        // the next decision starts at the third project instead of at the window head again.
        Assert.Equal(
            2,
            SupervisorFairShare.NextRotation([Oldest, Middle, Newest], Middle));

        // A window can wrap: the project after the newest one is the oldest.
        Assert.Equal(
            0,
            SupervisorFairShare.NextRotation([Oldest, Middle, Newest], Newest));
    }

    [Fact]
    public void NextRotation_WhenNothingWasServed_KeepsTheNextProjectInLine()
    {
        // The pool was already full, so the decision served nothing; the project that is next in
        // line must stay next in line instead of the cursor moving on without serving it.
        Assert.Equal(
            2,
            SupervisorFairShare.NextRotation([Oldest, Middle, Newest], lastServedProject: null, rotationOffset: 2));
        Assert.Equal(
            0,
            SupervisorFairShare.NextRotation([Oldest, Middle, Newest], lastServedProject: null, rotationOffset: 3));
    }

    [Fact]
    public void NextRotation_WithAnEmptyPlan_ReturnsTheOldestPosition()
    {
        Assert.Equal(0, SupervisorFairShare.NextRotation([], Oldest, rotationOffset: 2));
    }

    [Fact]
    public void WithMoreReadyProjectsThanSlots_EveryWaitingProjectReceivesItsTurn()
    {
        // The starvation regression: capacity 2 with four ready projects. At every decision only
        // one project can be served, and the window that contains the served project also contains
        // a project that is still waiting. A cursor that stays at the window head re-serves the
        // same two projects forever (the old behaviour produced A=6, B=1, C=6, D=0 over 120
        // completions), so the cursor must step past the project that was actually served.
        var projects = new[] { Oldest, Middle, Newest, Fourth };
        var inFlight = new Dictionary<Guid, int>();
        var running = new Queue<Guid>();
        var served = projects.ToDictionary(projectId => projectId, _ => 0);
        var rotation = 0;
        const int capacity = 2;

        // One scheduling decision: fill every free builder slot, then advance the rotation past the
        // project that received the last slot, exactly like SupervisorWorker does.
        void Decide()
        {
            Guid? lastServed = null;
            while (inFlight.Values.Sum() < capacity)
            {
                var next = SupervisorFairShare.ChooseNext(projects, inFlight, capacity, rotation);
                if (next is not { } projectId)
                {
                    break;
                }

                inFlight[projectId] = inFlight.GetValueOrDefault(projectId) + 1;
                running.Enqueue(projectId);
                served[projectId]++;
                lastServed = projectId;
            }

            rotation = SupervisorFairShare.NextRotation(projects, lastServed, rotation);
        }

        Decide();
        Assert.Equal(capacity, inFlight.Values.Sum());

        // One completion per decision, oldest pipeline first. The finished project is ready again
        // (RanTask), so nothing is excluded and all four keep competing for the two slots.
        for (var start = capacity; start < 24; start++)
        {
            var finished = running.Dequeue();
            inFlight[finished]--;
            Decide();
            Assert.Equal(capacity, inFlight.Values.Sum());
        }

        Assert.All(
            projects,
            projectId => Assert.True(
                served[projectId] > 0,
                $"Project {projectId} never received a builder slot while others renewed theirs."));
        Assert.InRange(served.Values.Max() - served.Values.Min(), 0, 1);
    }

    [Fact]
    public void NextRotation_AfterTheMiddleProjectFinishesFirst_ServesTheNewestWaitingProject()
    {
        // Capacity 2 with three projects: the first plan serves the two oldest and the rotation
        // moves just past the middle project, which is exactly the newest project that waited.
        var rotation = SupervisorFairShare.NextRotation([Oldest, Middle, Newest], Middle);
        Assert.Equal(2, rotation);

        var next = SupervisorFairShare.ChooseNext(
            [Oldest, Middle, Newest],
            new Dictionary<Guid, int> { [Oldest] = 1 },
            capacity: 2,
            rotationOffset: rotation);

        Assert.Equal(Newest, next);
    }

    [Fact]
    public void Allocate_WithAPausedProjectHoldingASlot_ReservesThatSlotBeforeTheSplit()
    {
        // The paused project's long run still uses one of the three pool slots. The two ready
        // projects must split the remaining two, not the full capacity.
        var shares = SupervisorFairShare.Allocate(
            [Oldest, Newest],
            capacity: 3,
            new Dictionary<Guid, int> { [Paused] = 1 });

        Assert.Equal(1, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Newest).Slots);

        var paused = shares.Single(share => share.ProjectId == Paused);
        Assert.False(paused.Eligible);
        Assert.Equal(0, paused.Slots);
        Assert.Equal(1, paused.Active);
        Assert.False(paused.Waiting);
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
    public void ChooseNext_WhenOneProjectAlreadyHoldsEverySlot_ReleasesTheNextFreedSlotToTheWaitingProject()
    {
        // The voice-pilot regression: the oldest project had filled both slots before the second
        // project became ready. The policy cannot kill an in-flight run, but it must not let the
        // monopolist take the slot back when one run ends; the waiting project receives it.
        var inFlight = new Dictionary<Guid, int> { [Oldest] = 2 };

        Assert.Null(SupervisorFairShare.ChooseNext([Oldest, Newest], inFlight, capacity: 2));

        var overShare = SupervisorFairShare
            .Allocate([Oldest, Newest], capacity: 2, inFlight)
            .Select(share => share with { Active = inFlight.GetValueOrDefault(share.ProjectId) })
            .ToArray();
        Assert.Equal(1, overShare.Single(share => share.ProjectId == Oldest).Slots);
        Assert.True(overShare.Single(share => share.ProjectId == Oldest).OverShare);
        Assert.False(overShare.Single(share => share.ProjectId == Newest).OverShare);

        inFlight[Oldest] = 1;
        Assert.Equal(Newest, SupervisorFairShare.ChooseNext([Oldest, Newest], inFlight, capacity: 2));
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
    public void ChooseNext_WithAPausedProjectHoldingASlot_DoesNotStarveTheNewerProject()
    {
        // Capacity 3, one slot held by a paused project's long run. The remaining two slots are
        // the eligible budget: alpha and beta each get one, so alpha cannot take both.
        var inFlight = new Dictionary<Guid, int> { [Paused] = 1 };

        var first = SupervisorFairShare.ChooseNext([Oldest, Newest], inFlight, capacity: 3);
        Assert.Equal(Oldest, first);
        inFlight[first!.Value] = 1;

        var second = SupervisorFairShare.ChooseNext([Oldest, Newest], inFlight, capacity: 3);
        Assert.Equal(Newest, second);
        inFlight[second!.Value] = 1;

        var third = SupervisorFairShare.ChooseNext([Oldest, Newest], inFlight, capacity: 3);
        Assert.Null(third);
    }

    [Fact]
    public void Allocate_WithNoEligibleProject_ReturnsAnEmptyPlan()
    {
        Assert.Empty(SupervisorFairShare.Allocate([], capacity: 2));
    }

    [Fact]
    public void Allocate_WithProjectCaps_NeverGivesAProjectMoreSlotsThanItsOwnAgents()
    {
        // The real profile: Atrium has 6 agents and voice-pilot 5, while the old global pool was
        // 16 because a stopped project's 5 agents were counted. The eligible projects may claim 11
        // slots, never the 16 the phantom roster suggested.
        var projectCapacities = new Dictionary<Guid, int>
        {
            [Oldest] = 6,
            [Newest] = 5
        };

        var shares = SupervisorFairShare.Allocate(
            [Oldest, Newest],
            capacity: 16,
            projectCapacities: projectCapacities);

        Assert.Equal(6, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(5, shares.Single(share => share.ProjectId == Newest).Slots);
        Assert.Equal(11, shares.Sum(share => share.Slots));
    }

    [Fact]
    public void Allocate_WithProjectCaps_LeavesUnclaimableSlotsUnused()
    {
        var shares = SupervisorFairShare.Allocate(
            [Oldest, Newest],
            capacity: 5,
            projectCapacities: new Dictionary<Guid, int>
            {
                [Oldest] = 1,
                [Newest] = 1
            });

        Assert.All(shares, share => Assert.Equal(1, share.Slots));
        Assert.Equal(2, shares.Sum(share => share.Slots));
    }

    [Fact]
    public void Allocate_WithProjectCaps_RedistributesASpareSlotToAProjectWithHeadroom()
    {
        // The newest project can claim only one slot, so the older project's six agents still get
        // the spare capacity instead of the pool leaving it unused behind an even split.
        var shares = SupervisorFairShare.Allocate(
            [Oldest, Newest],
            capacity: 5,
            projectCapacities: new Dictionary<Guid, int>
            {
                [Oldest] = 6,
                [Newest] = 1
            });

        Assert.Equal(4, shares.Single(share => share.ProjectId == Oldest).Slots);
        Assert.Equal(1, shares.Single(share => share.ProjectId == Newest).Slots);
        Assert.Equal(5, shares.Sum(share => share.Slots));
    }

    [Fact]
    public void ChooseNext_WithProjectCaps_FillsEveryUsableAgentAndThenStops()
    {
        var inFlight = new Dictionary<Guid, int>();
        var projectCapacities = new Dictionary<Guid, int>
        {
            [Oldest] = 2,
            [Newest] = 1
        };

        var chosen = new List<Guid?>();
        for (var slot = 0; slot < 4; slot++)
        {
            var next = SupervisorFairShare.ChooseNext(
                [Oldest, Newest],
                inFlight,
                capacity: 3,
                projectCapacities: projectCapacities);
            chosen.Add(next);
            if (next is { } projectId)
            {
                inFlight[projectId] = inFlight.GetValueOrDefault(projectId) + 1;
            }
        }

        Assert.Equal(2, chosen.Count(projectId => projectId == Oldest));
        Assert.Equal(1, chosen.Count(projectId => projectId == Newest));
        Assert.Null(chosen[3]);
    }

    [Fact]
    public void ChooseNext_WithProjectCaps_DoesNotOverclaimAProjectAlreadyAtItsOwnCapacity()
    {
        var inFlight = new Dictionary<Guid, int>
        {
            [Oldest] = 1,
            [Newest] = 1
        };

        Assert.Null(SupervisorFairShare.ChooseNext(
            [Oldest, Newest],
            inFlight,
            capacity: 3,
            projectCapacities: new Dictionary<Guid, int>
            {
                [Oldest] = 1,
                [Newest] = 1
            }));
    }
}
