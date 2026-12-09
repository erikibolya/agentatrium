using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The supervisor's in-flight registry is keyed by the exact claim, not by the task id. A task can
/// be in flight twice during the lease-expiry window: the old pipeline is still alive while the
/// queue has already requeued and reclaimed the task as a new attempt. Completing the old claim
/// must never remove the newer one, because that would let a no-work tick write a premature
/// QueueEmpty stop while the newer pipeline still runs. A duplicate registration of the exact same
/// claim is idempotent and never double-counts.
/// </summary>
public sealed class SupervisorRunCoordinatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Complete_OlderAttempt_LeavesTheNewerClaimActive()
    {
        var state = new SupervisorState(TimeProvider.System);
        var coordinator = new SupervisorRunCoordinator(state);
        var task = NewTask();
        var oldRegistration = coordinator.Register(Claim(task, attempt: 1));
        var newRegistration = coordinator.Register(Claim(task, attempt: 2));

        Assert.Equal(2, coordinator.ActiveCount);
        Assert.Equal(1, state.Snapshot().ActiveCount);

        coordinator.Complete(oldRegistration);

        // The old attempt is gone, but the newer pipeline is still registered and still shown.
        Assert.Equal(1, coordinator.ActiveCount);
        Assert.True(coordinator.HasInFlight);
        Assert.Equal(task.Id, Assert.Single(coordinator.ActiveTaskIds));
        var snapshot = state.Snapshot();
        Assert.Equal(1, snapshot.ActiveCount);
        Assert.Equal(task.Id, Assert.Single(snapshot.ActiveTasks));
        Assert.Equal("running", snapshot.Status);

        coordinator.Complete(newRegistration);

        Assert.Equal(0, coordinator.ActiveCount);
        Assert.False(coordinator.HasInFlight);
        Assert.Empty(coordinator.ActiveTaskIds);
        Assert.Equal(0, state.Snapshot().ActiveCount);
        Assert.Equal("idle", state.Snapshot().Status);
    }

    [Fact]
    public void Complete_NewerAttempt_LeavesTheOlderClaimActive()
    {
        var state = new SupervisorState(TimeProvider.System);
        var coordinator = new SupervisorRunCoordinator(state);
        var task = NewTask();
        var oldRegistration = coordinator.Register(Claim(task, attempt: 1));
        var newRegistration = coordinator.Register(Claim(task, attempt: 2));

        coordinator.Complete(newRegistration);

        Assert.Equal(1, coordinator.ActiveCount);
        Assert.Equal(task.Id, Assert.Single(coordinator.ActiveTaskIds));
        Assert.Equal(1, state.Snapshot().ActiveCount);

        coordinator.Complete(oldRegistration);

        Assert.Equal(0, coordinator.ActiveCount);
        Assert.Equal(0, state.Snapshot().ActiveCount);
    }

    [Fact]
    public void Register_TheSameClaimTwice_DoesNotDoubleCount()
    {
        var state = new SupervisorState(TimeProvider.System);
        var coordinator = new SupervisorRunCoordinator(state);
        var task = NewTask();
        var claim = Claim(task, attempt: 1);

        var first = coordinator.Register(claim);
        var duplicate = coordinator.Register(claim);

        Assert.Equal(first, duplicate);
        Assert.Equal(1, coordinator.ActiveCount);
        Assert.Equal(1, state.Snapshot().ActiveCount);

        coordinator.Complete(first);

        // The claim was registered once, so one completion releases it. A second completion is a
        // no-op and cannot remove another claim by accident.
        Assert.Equal(0, coordinator.ActiveCount);
        coordinator.Complete(duplicate);
        Assert.Equal(0, coordinator.ActiveCount);
        Assert.Equal(0, state.Snapshot().ActiveCount);
    }

    [Fact]
    public void Complete_UnknownRegistration_DoesNotRemoveAnActiveClaim()
    {
        var state = new SupervisorState(TimeProvider.System);
        var coordinator = new SupervisorRunCoordinator(state);
        var task = NewTask();
        var registration = coordinator.Register(Claim(task, attempt: 1));

        // A stale completion from an attempt that was never registered must not match the active
        // claim just because it carries the same task id.
        coordinator.Complete(new SupervisorRunRegistration(task.Id, 99, "pool-worker"));

        Assert.Equal(1, coordinator.ActiveCount);
        Assert.True(coordinator.HasInFlight);
        Assert.Equal(task.Id, Assert.Single(coordinator.ActiveTaskIds));

        coordinator.Complete(registration);
        Assert.Equal(0, coordinator.ActiveCount);
    }

    private static TaskItem NewTask() => new()
    {
        Id = Guid.NewGuid(),
        Title = "coordinator test task"
    };

    private static TaskClaim Claim(TaskItem task, int attempt) =>
        new(task, attempt, "pool-worker", Now.AddMinutes(5));
}
