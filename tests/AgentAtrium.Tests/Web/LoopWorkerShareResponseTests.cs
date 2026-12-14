using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The loop status exposes the builder-share plan so a human can see which project holds a slot and
/// which project is waiting for one, instead of only an aggregate active count.
/// </summary>
public sealed class LoopWorkerShareResponseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid ProjectId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid WaitingId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid DrainingId = Guid.Parse("00000000-0000-0000-0000-000000000003");

    [Fact]
    public void From_ProjectsThePlatformHealthAndWorkerBuildEvidence()
    {
        var snapshot = new SupervisorState(TimeProvider.System).Snapshot();
        var workerId = Guid.Parse("00000000-0000-0000-0000-000000000010");
        var view = new LoopStatusView(
            ProjectId,
            "alpha",
            ReviewMode.Human,
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            "Three failures.",
            Now,
            null,
            Now,
            ProjectLoopActors.Human,
            Now,
            ReadyCount: 1,
            ActiveRunCount: 0,
            ActiveTask: null,
            ProjectCapacity: 1,
            RoleCapacities: [],
            Worker: snapshot,
            PlatformHealth: new ProjectPlatformHealthView(
                nameof(LoopMaintenanceDisposition.NeedsAttention),
                LoopStopReason.RepeatedFailure.ToString(),
                "A human must repair it.",
                [
                    new ProjectWorkerHealthView(
                        workerId,
                        "erik-pc",
                        nameof(WorkerHealthState.Stale),
                        "default",
                        "abc1234",
                        Now,
                        TimeSpan.FromSeconds(100),
                        "new1234",
                        nameof(WorkerBuildState.Stale),
                        nameof(WorkerBuildDriftReason.CommitMismatch))
                ],
                ClaimsBlocked: true));

        var response = LoopStatusResponse.From(view);

        Assert.NotNull(response.PlatformHealth);
        Assert.Equal(nameof(LoopMaintenanceDisposition.NeedsAttention), response.PlatformHealth!.State);
        Assert.True(response.PlatformHealth.NeedsAttention);
        Assert.True(response.PlatformHealth.ClaimsBlocked);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), response.PlatformHealth.AttentionReason);
        var worker = Assert.Single(response.PlatformHealth.Workers);
        Assert.Equal(workerId, worker.WorkerId);
        Assert.Equal("abc1234", worker.BuildCommit);
        Assert.Equal("new1234", worker.ExpectedBuildCommit);
        Assert.Equal(nameof(WorkerBuildState.Stale), worker.BuildState);
        Assert.Equal(nameof(WorkerBuildDriftReason.CommitMismatch), worker.BuildDriftReason);
        Assert.True(worker.IsStaleWorker);
        Assert.Equal(100, worker.HeartbeatAge!.Value.TotalSeconds);
        Assert.Equal(nameof(WorkerHealthState.Stale), worker.Health);
    }

    [Theory]
    [InlineData(nameof(LoopMaintenanceDisposition.AwaitingWork), nameof(LoopStopReason.QueueEmpty))]
    [InlineData(nameof(LoopMaintenanceDisposition.Paused), nameof(LoopStopReason.PausedByHuman))]
    [InlineData(nameof(LoopMaintenanceDisposition.Paused), nameof(LoopStopReason.PausedForDeploy))]
    [InlineData(nameof(LoopMaintenanceDisposition.StoppedByHuman), nameof(LoopStopReason.StoppedByHuman))]
    public void From_DoesNotProjectAnAttentionReasonForIdlePausedOrHumanStoppedLoops(
        string state,
        string internalReason)
    {
        var snapshot = new SupervisorState(TimeProvider.System).Snapshot();
        var view = new LoopStatusView(
            ProjectId,
            "alpha",
            ReviewMode.Human,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            null,
            Now,
            null,
            Now,
            ProjectLoopActors.Human,
            Now,
            ReadyCount: 0,
            ActiveRunCount: 0,
            ActiveTask: null,
            ProjectCapacity: 1,
            RoleCapacities: [],
            Worker: snapshot,
            PlatformHealth: new ProjectPlatformHealthView(
                state,
                internalReason,
                "A normal idle or paused state.",
                []));

        var response = LoopStatusResponse.From(view);

        Assert.NotNull(response.PlatformHealth);
        Assert.False(response.PlatformHealth!.NeedsAttention);
        Assert.Null(response.PlatformHealth.AttentionReason);
    }

    [Fact]
    public void From_ProjectsThePerProjectShareAndWaitingFlag()
    {
        var snapshot = new SupervisorSnapshot(
            true,
            "worker-1",
            "running",
            Now,
            null,
            ActiveTaskIds: [],
            Capacity: 2,
            ProjectLoads:
            [
                new SupervisorProjectShare(ProjectId, Slots: 1, Active: 1),
                new SupervisorProjectShare(WaitingId, Slots: 1, Active: 0),
                new SupervisorProjectShare(DrainingId, Slots: 0, Active: 1, Eligible: false)
            ]);

        var view = new LoopStatusView(
            ProjectId,
            "alpha",
            ReviewMode.Human,
            LoopStatus.Running,
            null,
            null,
            Now,
            null,
            Now,
            ProjectLoopActors.Human,
            Now,
            ReadyCount: 0,
            ActiveRunCount: 0,
            ActiveTask: null,
            ProjectCapacity: 1,
            RoleCapacities: [],
            Worker: snapshot);

        var response = LoopStatusResponse.From(view);

        Assert.Equal(3, response.Worker.ProjectShares.Count);

        var active = response.Worker.ProjectShares.Single(share => share.ProjectId == ProjectId);
        Assert.Equal(1, active.Slots);
        Assert.Equal(1, active.Active);
        Assert.True(active.Eligible);
        Assert.False(active.Waiting);

        var waiting = response.Worker.ProjectShares.Single(share => share.ProjectId == WaitingId);
        Assert.Equal(1, waiting.Slots);
        Assert.Equal(0, waiting.Active);
        Assert.True(waiting.Eligible);
        Assert.True(waiting.Waiting);

        // A paused project whose long run still holds a slot is visible as ineligible evidence;
        // that is why an eligible project can report a smaller share than the total capacity.
        var draining = response.Worker.ProjectShares.Single(share => share.ProjectId == DrainingId);
        Assert.Equal(0, draining.Slots);
        Assert.Equal(1, draining.Active);
        Assert.False(draining.Eligible);
        Assert.False(draining.Waiting);
    }

    [Fact]
    public void From_FlagsAProjectFinishingAboveItsCurrentShare()
    {
        var snapshot = new SupervisorSnapshot(
            true,
            "worker-1",
            "running",
            Now,
            null,
            ActiveTaskIds: [],
            Capacity: 2,
            ProjectLoads:
            [
                new SupervisorProjectShare(ProjectId, Slots: 1, Active: 2),
                new SupervisorProjectShare(WaitingId, Slots: 1, Active: 0)
            ]);

        var view = new LoopStatusView(
            ProjectId,
            "alpha",
            ReviewMode.Human,
            LoopStatus.Running,
            null,
            null,
            Now,
            null,
            Now,
            ProjectLoopActors.Human,
            Now,
            ReadyCount: 0,
            ActiveRunCount: 0,
            ActiveTask: null,
            ProjectCapacity: 1,
            RoleCapacities: [],
            Worker: snapshot);

        var response = LoopStatusResponse.From(view);

        var overShare = response.Worker.ProjectShares.Single(share => share.ProjectId == ProjectId);
        Assert.True(overShare.OverShare);
        Assert.False(overShare.Waiting);

        var waiting = response.Worker.ProjectShares.Single(share => share.ProjectId == WaitingId);
        Assert.False(waiting.OverShare);
        Assert.True(waiting.Waiting);
    }

    [Fact]
    public void From_CarriesTheResolvedProjectNameFromTheStatusShares()
    {
        var snapshot = new SupervisorSnapshot(
            true,
            "worker-1",
            "running",
            Now,
            null,
            ActiveTaskIds: [],
            Capacity: 2,
            ProjectLoads:
            [
                new SupervisorProjectShare(ProjectId, Slots: 1, Active: 1),
                new SupervisorProjectShare(WaitingId, Slots: 1, Active: 0)
            ]);

        var view = new LoopStatusView(
            ProjectId,
            "alpha",
            ReviewMode.Human,
            LoopStatus.Running,
            null,
            null,
            Now,
            null,
            Now,
            ProjectLoopActors.Human,
            Now,
            ReadyCount: 0,
            ActiveRunCount: 0,
            ActiveTask: null,
            ProjectCapacity: 1,
            RoleCapacities: [],
            Worker: snapshot,
            ProjectShares:
            [
                new ProjectShareView(ProjectId, "alpha", Slots: 1, Active: 1, Waiting: false, Eligible: true, IsCurrentProject: true),
                new ProjectShareView(WaitingId, "voice-pilot", Slots: 1, Active: 0, Waiting: true, Eligible: true, IsCurrentProject: false)
            ]);

        var response = LoopStatusResponse.From(view);

        // The API carries the same names the panel renders, so a payload consumer can explain why
        // a project is waiting instead of showing bare ids.
        Assert.Equal("alpha", response.Worker.ProjectShares.Single(share => share.ProjectId == ProjectId).ProjectName);
        var waiting = response.Worker.ProjectShares.Single(share => share.ProjectId == WaitingId);
        Assert.Equal("voice-pilot", waiting.ProjectName);
        Assert.True(waiting.Waiting);
    }
}
