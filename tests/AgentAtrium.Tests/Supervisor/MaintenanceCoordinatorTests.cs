using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The deployment drain contract: it pauses every running loop, blocks claims, waits for active
/// runs and reviewer sessions, reports a timeout honestly, and is resumed by a new app process.
/// </summary>
[Collection(DatabaseCollectionA.Name)]
public sealed class MaintenanceCoordinatorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "maintenance-worker";

    [Fact]
    public async Task DrainWaitsForAnActiveRunAndAReviewerSessionAndBecomesReadyOnlyWhenBothAreGone()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var activeRunId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var review = await AddReviewTaskAsync(graph.Project.Id);
        // A live reviewer owns a durable attempt for the completed run. The drain pauses the
        // project loop, so this attempt (not merely the Review row) is what proves the session is
        // still running after the pause.
        await AddReviewAttemptAsync(review.TaskId, review.RunId);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(1, started.ActiveRunCount);
        Assert.Equal(1, started.ReviewerSessionCount);
        Assert.True(started.ClaimsBlocked);
        Assert.True(gate.ClaimsBlocked);
        Assert.Contains(activeRunId, started.ActiveRuns.Select(run => run.RunId));
        Assert.Contains(review.TaskId, started.ReviewerSessions.Select(row => row.TaskId));
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(graph.Project.Id));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var wait = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);

        // Still active: the drain must not declare itself ready.
        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);

        await SetRunStatusAsync(activeRunId, RunStatus.Succeeded);
        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);

        // The reviewer session is the last live work; writing its verdict and closing the durable
        // attempt ends the gate.
        await AddReviewVerdictAsync(review.RunId);
        await CompleteReviewAttemptAsync(review.RunId, ReviewAttemptStatus.Completed);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ActiveRunCount);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Empty(ready.RemainingWork);
        Assert.Equal(MaintenanceDrainState.Ready, await PersistedStateAsync());
        Assert.True(gate.ClaimsBlocked, "A ready drain must keep claims blocked until the deploy ends.");
    }

    [Fact]
    public async Task StoppedOrPausedLoopsWithAResidualReviewDoNotHoldTheDrain()
    {
        // S22: a Review row is durable work, not a live reviewer session. No scheduler advances a
        // stopped or paused loop, so waiting for that row would keep the deploy denied until the
        // full timeout even though the next app process resumes the review.
        var stopped = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        await AddReviewTaskAsync(stopped.Project.Id);
        await SetLoopStatusAsync(
            stopped.Project.Id,
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            "Stopped by human.");

        var paused = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        await AddReviewTaskAsync(paused.Project.Id);
        await SetLoopStatusAsync(
            paused.Project.Id,
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            "Paused by human.");

        // A crashed reviewer leaves an attempt behind, but its lease has expired: no live owner.
        var crashed = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        var crashedReview = await AddReviewTaskAsync(crashed.Project.Id);
        await AddReviewAttemptAsync(
            crashedReview.TaskId,
            crashedReview.RunId,
            ReviewAttemptStatus.Prompted,
            DateTimeOffset.UtcNow.AddMinutes(-1));
        await SetLoopStatusAsync(
            crashed.Project.Id,
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            "Paused by human.");

        var coordinator = CreateCoordinator(out _);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(0, started.ReviewerSessionCount);
        Assert.Empty(started.ReviewerSessions);
        Assert.Empty(started.RemainingWork);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Empty(ready.RemainingWork);
        Assert.Equal(MaintenanceDrainState.Ready, await PersistedStateAsync());
        Assert.Equal(LoopStatus.Stopped, await PersistedLoopStatusAsync(stopped.Project.Id));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(paused.Project.Id));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(crashed.Project.Id));
    }

    [Fact]
    public async Task ARunningLoopWithAnActionableReviewKeepsTheDrainDraining()
    {
        // A loop that is still Running can pick the review up (a second app process has its own
        // maintenance gate; a concurrent start during the drain is re-paused by the next drain
        // request). The review must keep the row Draining, not report a false Ready.
        var running = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        var review = await AddReviewTaskAsync(running.Project.Id);
        var coordinator = CreateCoordinator(out _);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(running.Project.Id));

        // Simulate a concurrent start after the loop was paused for the deploy.
        await SetLoopStatusAsync(running.Project.Id, LoopStatus.Running, null, null);

        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(1, status.ReviewerSessionCount);
        Assert.Contains(review.TaskId, status.ReviewerSessions.Select(row => row.TaskId));
        Assert.Contains(
            status.RemainingWork,
            line => line.Contains(review.RunId.ToString(), StringComparison.Ordinal));

        // Once the loop is stopped again no scheduler can advance the review, so it stops
        // holding the drain.
        await SetLoopStatusAsync(
            running.Project.Id,
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            "Stopped during the drain.");
        var ready = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task ALiveReviewAttemptKeepsTheDrainDrainingAfterTheLoopIsPaused()
    {
        // The drain pauses every Running loop. A reviewer that was already in flight keeps its
        // durable attempt with a live lease, so the review is still live work across the pause.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        var review = await AddReviewTaskAsync(graph.Project.Id);
        await AddReviewAttemptAsync(review.TaskId, review.RunId);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(1, started.ReviewerSessionCount);
        Assert.Contains(review.TaskId, started.ReviewerSessions.Select(row => row.TaskId));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var wait = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);

        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        // The reviewer session ends: the verdict is written and the attempt is closed.
        await AddReviewVerdictAsync(review.RunId);
        await CompleteReviewAttemptAsync(review.RunId, ReviewAttemptStatus.Completed);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Empty(ready.RemainingWork);
        Assert.True(gate.ClaimsBlocked, "A ready drain keeps claims blocked until the deploy ends.");
    }

    [Fact]
    public async Task AHumanDecidedOrBlockedReviewDoesNotHoldTheDrain()
    {
        // Only a review a scheduler can still advance is live work. A decision row means the
        // reviewer gate is already done (the human/autonomous decision is counted under its own
        // durable claim), and a Blocked row is not in the review lane at all.
        var decided = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        var decidedReview = await AddReviewTaskAsync(decided.Project.Id);
        await AddDecisionAsync(decidedReview.RunId);

        var blocked = await SeedRunningProjectAsync(WorkItemStatus.Blocked);
        await AddRunAsync(blocked, blocked.Task.Id, RunStatus.Succeeded);

        var coordinator = CreateCoordinator(out _);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(0, started.ReviewerSessionCount);
        Assert.Empty(started.ReviewerSessions);
        Assert.Empty(started.RemainingWork);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task TimeoutIsDeniedHonestlyAndAbortResumesThePausedLoop()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 1));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var status = await coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.TimedOut), status.State);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Contains(status.RemainingWork, line => line.Contains(runId.ToString(), StringComparison.Ordinal));
        Assert.Contains("timed out", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(graph.Project.Id));
        Assert.True(gate.ClaimsBlocked, "A timeout is not a ready signal; claims stay blocked.");

        var aborted = await coordinator.AbortAsync("ci-deploy", timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Aborted), aborted.State);
        Assert.Equal(1, aborted.ActiveRunCount); // the report stays honest about the live run
        Assert.False(aborted.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.True(aborted.ResumedAt is not null);
        Assert.Equal(MaintenanceDrainState.Aborted, await PersistedStateAsync());
    }

    [Fact]
    public async Task ResumeReportsOnlyLiveDeployPausedProjectsAndKeepsTheInitialSnapshotAsHistory()
    {
        // A4: PausedProjectIds used to be a one-time snapshot returned forever, so a loop that had
        // been resumed still read as paused. The report now reads the live loops; the drain row's
        // initial set stays available as history.
        var deploy = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var human = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        await SetLoopPausedByHumanAsync(human.Project.Id);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.True(started.ClaimsBlocked);
        Assert.Equal([deploy.Project.Id], started.PausedProjectIds);
        Assert.Equal([deploy.Project.Id], started.InitialPausedProjectIds);
        Assert.DoesNotContain(human.Project.Id, started.PausedProjectIds);

        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.True(ready.ClaimsBlocked, "A Ready drain keeps claims blocked until the deploy ends.");
        Assert.Equal([deploy.Project.Id], ready.PausedProjectIds);

        var resumed = await coordinator.ResumeAsync("ci-deploy");

        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.False(resumed.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Empty(resumed.PausedProjectIds);
        Assert.Equal([deploy.Project.Id], resumed.InitialPausedProjectIds);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(deploy.Project.Id));
        Assert.Null(await PersistedLoopReasonAsync(deploy.Project.Id));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(human.Project.Id));
        Assert.Equal(LoopStopReason.PausedByHuman, await PersistedLoopReasonAsync(human.Project.Id));
    }

    [Fact]
    public async Task AbortReportsNoLiveDeployPausedProjectsAfterItRestoresEveryLoop()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal([graph.Project.Id], started.PausedProjectIds);

        var aborted = await coordinator.AbortAsync("ci-deploy");

        Assert.Equal(nameof(MaintenanceDrainState.Aborted), aborted.State);
        Assert.False(aborted.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Empty(aborted.PausedProjectIds);
        Assert.Equal([graph.Project.Id], aborted.InitialPausedProjectIds);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Null(await PersistedLoopReasonAsync(graph.Project.Id));
    }

    [Fact]
    public async Task DrainPausesWithoutClaimingAndResumeLetsTheLoopClaimAgain()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out var gate);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task))
        };

        var drain = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(TimeoutSeconds: 30));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), drain.State);

        var loop = CreateSupervisorLoop(gate, source);
        var blocked = await loop.ExecuteOnceAsync(graph.Project.Id);
        Assert.Equal(LoopOutcomeKind.Idle, blocked.Kind);
        Assert.Equal(0, source.Calls);
        Assert.Equal(0, await CountRunsAsync(graph.Project.Id));

        var aborted = await coordinator.AbortAsync("test", CancellationToken.None);
        Assert.Equal(nameof(MaintenanceDrainState.Aborted), aborted.State);

        var ran = await loop.ExecuteOnceAsync(graph.Project.Id);
        Assert.Equal(LoopOutcomeKind.RanTask, ran.Kind);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task ANewProcessResumesTheLoopsButDoesNotTouchAHumanPause()
    {
        var deployGraph = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var humanGraph = await SeedRunningProjectAsync(WorkItemStatus.Backlog);
        var first = CreateCoordinator(new MaintenanceGate(), "instance-before-restart", out var firstGate);

        var started = await first.BeginDrainAsync(new MaintenanceDrainRequest(TimeoutSeconds: 30));
        var ready = await first.WaitForDrainAsync(started.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(deployGraph.Project.Id));
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(deployGraph.Project.Id));

        // A human pause is independent of the deploy and must survive the restart.
        await SetLoopPausedByHumanAsync(humanGraph.Project.Id);

        // The new container has a different instance identity and a fresh (open) gate.
        var secondGate = new MaintenanceGate();
        var second = CreateCoordinator(secondGate, "instance-after-restart", out _);

        var resumed = await second.RecoverAfterRestartAsync(CancellationToken.None);

        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.Equal("startup", resumed.ResumedBy);
        Assert.False(secondGate.ClaimsBlocked);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(deployGraph.Project.Id));
        Assert.Null(await PersistedLoopReasonAsync(deployGraph.Project.Id));
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(humanGraph.Project.Id));
        Assert.Equal(LoopStopReason.PausedByHuman, await PersistedLoopReasonAsync(humanGraph.Project.Id));
        Assert.True(firstGate.ClaimsBlocked, "The old process gate is not part of the new process report.");
    }

    [Fact]
    public async Task DrainWaitsForAClaimedPipelineBeforeItsRunRowExists()
    {
        // The supervisor registers a claim before the executor inserts the Run row. The drain must
        // see that in-memory claim instead of reporting Ready in the gap and letting the restart
        // kill an agent turn that is about to start.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var pool = new SupervisorRunCoordinator(new SupervisorState(TimeProvider.System));
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out _,
            pool);

        var registration = pool.Register(TestClaim.For(graph.Task, WorkerId));

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(1, started.ActiveRunCount);
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains("pending claim", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, await CountRunsAsync(graph.Project.Id));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var wait = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);

        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);

        // The executor finishes (or the claim aborts) and unregisters; only then is the drain ready.
        pool.Complete(registration);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ActiveRunCount);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task ADrainActorLongerThanTheLoopRowLimitIsTruncatedInsteadOfFailing()
    {
        // ProjectLoopStore rejects actors longer than 32 characters. The drain must normalize to
        // the same limit before it writes the loop row, otherwise a long CI label throws after the
        // drain row exists and leaves claims blocked with a half-started drain.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out _);

        var drain = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: new string('a', 80),
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), drain.State);
        Assert.Equal(ProjectLoopStore.MaxActorLength, drain.Actor!.Length);
        Assert.Equal(ProjectLoopStore.MaxActorLength, (await PersistedDrainActorAsync()).Length);
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(graph.Project.Id));
    }

    [Fact]
    public async Task AFailedDrainWriteReopensTheClaimGateInsteadOfLeavingClaimsBlockedForever()
    {
        // If the durable write fails there is no drain row to report. The status endpoint would
        // say Idle while every claim stayed blocked, and the CI cleanup treats Idle as "nothing to
        // release". The gate this call closed must therefore be reopened before the exception.
        var gate = new MaintenanceGate();
        var coordinator = CreateCoordinator(
            new ThrowingDbContextFactory(),
            gate,
            "maintenance-test-instance");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
                Actor: "ci-deploy",
                TimeoutSeconds: 30)));

        Assert.False(gate.ClaimsBlocked, "No drain row exists, so claims must not stay blocked.");
    }

    [Fact]
    public async Task StatusWithoutAnyDrainReportsIdleAndTheLiveCounts()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out _);

        var status = await coordinator.GetStatusAsync();

        Assert.Equal("Idle", status.State);
        Assert.Null(status.DrainId);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Equal(0, status.ReviewerSessionCount);
        Assert.False(status.ClaimsBlocked);
        Assert.True(status.IsIdle);
        Assert.False(status.IsBlocked);
        Assert.NotEmpty(status.RemainingWork);
    }

    [Fact]
    public async Task AClosedGateWithoutADrainRowReportsBlockedInsteadOfIdle()
    {
        // A9: the gate can be closed before the drain row exists, or be left behind by an earlier
        // process. No claim can succeed in that window, so reporting Idle while claimsBlocked=true
        // is a lie; the status must expose a distinct blocked state.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        var coordinator = CreateCoordinator(gate, "maintenance-test-instance", out var returnedGate);
        Assert.Same(gate, returnedGate);

        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceStatusState.Blocked), status.State);
        Assert.True(status.ClaimsBlocked);
        Assert.True(status.IsBlocked);
        Assert.False(status.IsIdle);
        Assert.Null(status.DrainId);
        // The counts stay the honest app-wide read, not zeroed by the projection.
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Equal(runId, Assert.Single(status.ActiveRuns).RunId);
        Assert.NotEmpty(status.RemainingWork);
        Assert.Contains("no deployment drain row", status.Message, StringComparison.OrdinalIgnoreCase);

        // Reading the status is a projection: it must not silently reopen the gate or change claims.
        Assert.True(gate.ClaimsBlocked);

        // The documented recovery path works for a stranded gate: resume reopens claims, and with
        // no drain row the honest report is the normal open Idle state.
        var resumed = await coordinator.ResumeAsync("operator");

        Assert.Equal(nameof(MaintenanceStatusState.Idle), resumed.State);
        Assert.True(resumed.IsIdle);
        Assert.False(resumed.IsBlocked);
        Assert.False(resumed.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);

        var after = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceStatusState.Idle), after.State);
        Assert.False(after.ClaimsBlocked);
    }

    [Fact]
    public async Task EveryDrainLifecycleStateKeepsClaimsBlockedConsistent()
    {
        // Draining/Ready/TimedOut keep claims closed and must never read as Idle; Resumed/Aborted
        // reopen the gate and must not read as Blocked. Idle is reserved for the open no-drain state.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out var gate);

        var draining = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), draining.State);
        Assert.True(draining.ClaimsBlocked);
        Assert.False(draining.IsIdle);
        Assert.False(draining.IsBlocked);

        var aborted = await coordinator.AbortAsync("ci-deploy");
        Assert.Equal(nameof(MaintenanceDrainState.Aborted), aborted.State);
        Assert.False(aborted.ClaimsBlocked);
        Assert.False(aborted.IsIdle);
        Assert.False(aborted.IsBlocked);
        Assert.False(gate.ClaimsBlocked);

        // With the run finished, a second, independent drain reaches Ready and keeps claims closed.
        await SetRunStatusAsync(runId, RunStatus.Succeeded);
        var second = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), second.State);
        Assert.NotEqual(aborted.DrainId, second.DrainId);
        Assert.True(second.ClaimsBlocked);

        var ready = await coordinator.WaitForDrainAsync(second.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.True(ready.ClaimsBlocked);
        Assert.False(ready.IsIdle);
        Assert.False(ready.IsBlocked);

        var resumed = await coordinator.ResumeAsync("ci-deploy");
        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.False(resumed.ClaimsBlocked);
        Assert.False(resumed.IsIdle);
        Assert.False(resumed.IsBlocked);
        Assert.False(gate.ClaimsBlocked);
    }

    [Fact]
    public async Task AFinishedDrainWithAClosedGateReportsBlockedAndKeepsTheDrainMetadata()
    {
        // A drain resumed or aborted by another process marks the durable row finished, but this
        // process's gate can stay closed. The row must not turn a blocked app into an apparently
        // open one; the report is Blocked while the drain metadata stays available.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);

        var resumed = await coordinator.ResumeAsync("ci-deploy");
        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.False(gate.ClaimsBlocked);

        // Simulate a stranded gate: the row says the deploy ended, the gate still blocks claims.
        gate.BlockClaims();

        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceStatusState.Blocked), status.State);
        Assert.True(status.ClaimsBlocked);
        Assert.True(status.IsBlocked);
        Assert.False(status.IsIdle);
        Assert.False(status.IsResumed);
        Assert.Equal(resumed.DrainId, status.DrainId);
        Assert.Equal("ci-deploy", status.Actor);
        Assert.Contains("claim gate is still closed", status.Message, StringComparison.OrdinalIgnoreCase);

        // The release path still reopens the stranded gate; the finished row keeps its state.
        var released = await coordinator.ResumeAsync("operator");
        Assert.Equal(nameof(MaintenanceDrainState.Resumed), released.State);
        Assert.False(released.ClaimsBlocked);
        Assert.False(released.IsBlocked);
        Assert.False(gate.ClaimsBlocked);
    }

    [Fact]
    public async Task ACancelledWaiterLeavesADrainingRowThatALaterStatusReadReapsToReady()
    {
        // A proxy timeout or a cancelled curl leaves WaitForDrainAsync before its only transition.
        // The status poll the deploy docs recommend must finish the drain instead of leaving the
        // row, the claim gate and every paused loop stranded.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);

        using var cancelWaiter = new CancellationTokenSource();
        var waiter = coordinator.WaitForDrainAsync(started.DrainId!.Value, cancelWaiter.Token);
        await Task.Delay(150);
        cancelWaiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());
        Assert.True(gate.ClaimsBlocked);

        // The live run ends with no waiter left; the next status read owns the transition.
        await SetRunStatusAsync(runId, RunStatus.Succeeded);
        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.Ready), status.State);
        Assert.Equal(0, status.ActiveRunCount);
        Assert.Equal(0, status.ReviewerSessionCount);
        Assert.Empty(status.RemainingWork);
        Assert.True(status.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.Ready, await PersistedStateAsync());
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(graph.Project.Id));

        // Idempotent: another poll keeps the same durable outcome and does not reopen the gate.
        var again = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Ready), again.State);
        Assert.True(again.ClaimsBlocked);

        // The reaped Ready row is not a dead end: a resume releases the gate and the loops.
        var resumed = await coordinator.ResumeAsync("ci-deploy");
        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.False(resumed.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(graph.Project.Id));
    }

    [Fact]
    public async Task AConcurrentWaiterAndStatusPollReapTheDrainOnceWithoutDeadlock()
    {
        // WaitForDrainAsync uses the same reconcile helper while holding the coordinator mutex.
        // A status poll arriving at the same time must not re-enter that mutex or record a second
        // transition; both callers must agree on the one durable Ready row.
        await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out var gate);
        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiter = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);
        var status = await coordinator.GetStatusAsync(timeout.Token);
        var waited = await waiter.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), status.State);
        Assert.Equal(nameof(MaintenanceDrainState.Ready), waited.State);
        Assert.True(status.ClaimsBlocked);
        Assert.True(waited.ClaimsBlocked);
        Assert.True(gate.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.Ready, await PersistedStateAsync());
    }

    [Fact]
    public async Task AStatusReadTimesOutADrainWhoseDeadlinePassedWithNoWaiter()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out var gate,
            time: time);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.True(gate.ClaimsBlocked);

        // The waiter is gone (wait:false or a cancelled request); only the deadline is left.
        time.Advance(TimeSpan.FromSeconds(31));
        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.TimedOut), status.State);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Contains(status.RemainingWork, line => line.Contains(runId.ToString(), StringComparison.Ordinal));
        Assert.Contains("timed out", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(status.ClaimsBlocked);
        Assert.True(gate.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.TimedOut, await PersistedStateAsync());
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Equal(LoopStopReason.PausedForDeploy, await PersistedLoopReasonAsync(graph.Project.Id));
    }

    [Fact]
    public async Task AStatusReadKeepsADrainDrainingWhileALiveRunRemains()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Contains(status.RemainingWork, line => line.Contains(runId.ToString(), StringComparison.Ordinal));
        Assert.True(status.ClaimsBlocked);
        Assert.True(gate.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));
    }

    [Fact]
    public async Task AStatusReadKeepsADrainDrainingWhileAReviewDecisionClaimIsLive()
    {
        // An approve writes its decision row before it prunes the worktree. The claim is held
        // through the merge and prune, so the drain must count the task instead of reporting Ready
        // while a restart could kill the shared-checkout mutation.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Review);
        // PostgreSQL keeps microseconds, so keep the expected value at whole seconds.
        var claimUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        claimUntil = claimUntil.AddTicks(-(claimUntil.Ticks % TimeSpan.TicksPerSecond));
        await SetDecisionClaimAsync(graph.Task.Id, Guid.CreateVersion7(), claimUntil);
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(0, started.ActiveRunCount);
        Assert.Equal(0, started.ReviewerSessionCount);
        Assert.Equal(1, started.DecisionClaimCount);
        Assert.Equal(0, started.WorkerCommandCount);
        Assert.False(started.HasDrainedWork);
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains("review decision", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains(graph.Task.Title, StringComparison.Ordinal) &&
                    line.Contains(graph.Task.Id.ToString(), StringComparison.Ordinal) &&
                    line.Contains(claimUntil.ToString("O"), StringComparison.Ordinal));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var wait = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);

        // The claim is live: the drain must not declare itself ready.
        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        // The decision/prune released the claim; only then is the drain ready.
        await SetDecisionClaimAsync(graph.Task.Id, null, null);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.DecisionClaimCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
        Assert.True(gate.ClaimsBlocked, "A ready drain keeps claims blocked until the deploy ends.");
    }

    [Fact]
    public async Task AStatusReadKeepsADrainDrainingWhileAWorkerCommandHasALiveLease()
    {
        // A worker command mutates a checkout on the worker. A live pending expiry or running
        // lease means a restart can duplicate the command, so the app-wide drain must wait for it.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var worker = await AddWorkerAsync("drain-command-worker");
        var runningId = await AddWorkerCommandAsync(
            worker.Id,
            WorkerCommandStatus.Running,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            leaseUntil: DateTimeOffset.UtcNow.AddMinutes(5),
            kind: "git.merge");
        var pendingId = await AddWorkerCommandAsync(
            worker.Id,
            WorkerCommandStatus.Pending,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(5),
            leaseUntil: null,
            kind: "git.remove");
        var coordinator = CreateCoordinator(out var gate);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(2, started.WorkerCommandCount);
        Assert.Equal(0, started.ActiveRunCount);
        Assert.False(started.HasDrainedWork);
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains(runningId.ToString(), StringComparison.Ordinal) &&
                    line.Contains("git.merge", StringComparison.Ordinal) &&
                    line.Contains(worker.Name, StringComparison.Ordinal) &&
                    line.Contains("lease expires", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            started.RemainingWork,
            line => line.Contains(pendingId.ToString(), StringComparison.Ordinal) &&
                    line.Contains("git.remove", StringComparison.Ordinal) &&
                    line.Contains(worker.Name, StringComparison.Ordinal) &&
                    line.Contains("expires", StringComparison.OrdinalIgnoreCase));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var wait = coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token);

        await Task.Delay(250, timeout.Token);
        Assert.False(wait.IsCompleted);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        await SetWorkerCommandStatusAsync(runningId, WorkerCommandStatus.Completed);
        await SetWorkerCommandStatusAsync(pendingId, WorkerCommandStatus.Completed);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.WorkerCommandCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
        Assert.True(gate.ClaimsBlocked, "A ready drain keeps claims blocked until the deploy ends.");
    }

    [Fact]
    public async Task AStatusReadIgnoresExpiredDecisionClaimsAndWorkerCommands()
    {
        // A crashed decision or a worker that vanished leaves an expired claim/command behind.
        // The drain must not wait for work that can no longer execute.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Review);
        await SetDecisionClaimAsync(
            graph.Task.Id,
            Guid.CreateVersion7(),
            DateTimeOffset.UtcNow.AddMinutes(-1));
        var worker = await AddWorkerAsync("expired-command-worker");
        await AddWorkerCommandAsync(
            worker.Id,
            WorkerCommandStatus.Pending,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            leaseUntil: null,
            kind: "git.merge");
        await AddWorkerCommandAsync(
            worker.Id,
            WorkerCommandStatus.Running,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            leaseUntil: DateTimeOffset.UtcNow.AddMinutes(-1),
            kind: "git.resetToCommit");
        var coordinator = CreateCoordinator(out _);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), started.State);
        Assert.Equal(0, started.DecisionClaimCount);
        Assert.Equal(0, started.WorkerCommandCount);
        Assert.True(started.HasDrainedWork);
        Assert.Empty(started.RemainingWork);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.DecisionClaimCount);
        Assert.Equal(0, ready.WorkerCommandCount);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task ARepeatedDrainReopensAReadyRowWhenNewLiveWorkAppeared()
    {
        // The claim gate does not cover every API that can enqueue a worker command. Work that
        // appears after a Ready row must not let a repeated drain reuse that Ready answer.
        await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out _);

        var first = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        var firstReady = await coordinator.WaitForDrainAsync(first.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), firstReady.State);

        var worker = await AddWorkerAsync("reopened-drain-worker");
        var commandId = await AddWorkerCommandAsync(
            worker.Id,
            WorkerCommandStatus.Running,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            leaseUntil: DateTimeOffset.UtcNow.AddMinutes(5),
            kind: "git.merge");

        var reopened = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), reopened.State);
        Assert.NotEqual(first.DrainId, reopened.DrainId);
        Assert.Equal(1, reopened.WorkerCommandCount);
        Assert.False(reopened.HasDrainedWork);
        Assert.Contains(
            reopened.RemainingWork,
            line => line.Contains(commandId.ToString(), StringComparison.Ordinal));
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        await SetWorkerCommandStatusAsync(commandId, WorkerCommandStatus.Completed);
        var ready = await coordinator.WaitForDrainAsync(reopened.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.WorkerCommandCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task ARetriedDrainRenewsAStrandedDeadlineInsteadOfTimingOutImmediately()
    {
        // A3: a cancelled or abandoned waiter leaves a Draining row behind. Once its deadline
        // expires, a retried drain used to join that row and WaitForDrainAsync immediately wrote
        // TimedOut, denying the deploy even though the retried request had its own budget.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var start = RoundToSecond(DateTimeOffset.UtcNow);
        var time = new ManualTimeProvider(start);
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out var gate,
            time: time);

        var stranded = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 1));
        Assert.Equal(nameof(MaintenanceDrainState.Draining), stranded.State);
        Assert.Equal(start.AddSeconds(1), stranded.DeadlineAt);

        // The waiter is cancelled (or a proxy times out): the row stays Draining with no owner.
        using (var cancelWaiter = new CancellationTokenSource())
        {
            var waiter = coordinator.WaitForDrainAsync(stranded.DrainId!.Value, cancelWaiter.Token);
            await Task.Delay(100);
            cancelWaiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        }

        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));

        // The stranded deadline expires while the run is still live.
        time.Advance(TimeSpan.FromSeconds(2));

        var retried = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-retry",
            TimeoutSeconds: 30,
            Reason: "retry after a cancelled drain"));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), retried.State);
        Assert.Equal(stranded.DrainId, retried.DrainId);
        Assert.Equal(start.AddSeconds(32), retried.DeadlineAt);
        Assert.Equal("ci-retry", retried.Actor);
        Assert.Contains("retry after a cancelled drain", retried.Message, StringComparison.Ordinal);
        Assert.Contains("renewed", retried.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, retried.ActiveRunCount);
        Assert.True(retried.ClaimsBlocked);
        Assert.True(gate.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        // The retry must not write TimedOut from the old deadline on its first read.
        var status = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(stranded.DrainId, status.DrainId);
        Assert.Equal(start.AddSeconds(32), status.DeadlineAt);
        Assert.Equal(runId, Assert.Single(status.ActiveRuns).RunId);

        // The run finishes inside the renewed budget; the retried drain is usable and becomes Ready.
        await SetRunStatusAsync(runId, RunStatus.Succeeded);
        var ready = await coordinator.WaitForDrainAsync(retried.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ActiveRunCount);
        Assert.Empty(ready.RemainingWork);
    }

    [Fact]
    public async Task AJoinedDrainWithLiveWorkRenewsItsDeadlineAndAbortStillResumesTheLoops()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var start = RoundToSecond(DateTimeOffset.UtcNow);
        var time = new ManualTimeProvider(start);
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out var gate,
            time: time);

        var first = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 1));
        Assert.Equal(start.AddSeconds(1), first.DeadlineAt);

        // A second deploy request joins the still-live drain halfway through its short budget.
        time.Advance(TimeSpan.FromMilliseconds(500));
        var joined = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy-retry",
            TimeoutSeconds: 30,
            Reason: "redeploy retry"));

        Assert.Equal(first.DrainId, joined.DrainId);
        Assert.Equal(nameof(MaintenanceDrainState.Draining), joined.State);
        Assert.Equal(start.AddSeconds(30.5), joined.DeadlineAt);
        Assert.Equal("ci-deploy-retry", joined.Actor);
        Assert.Contains("renewed", joined.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, joined.ActiveRunCount);
        Assert.Equal(LoopStatus.Paused, await PersistedLoopStatusAsync(graph.Project.Id));

        // The original deadline passes; the joined drain still owns its renewed budget.
        time.Advance(TimeSpan.FromSeconds(1));
        var status = await coordinator.GetStatusAsync();

        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(first.DrainId, status.DrainId);
        Assert.Equal(start.AddSeconds(30.5), status.DeadlineAt);
        Assert.Equal(runId, Assert.Single(status.ActiveRuns).RunId);

        // Abort still works on the renewed row and releases the gate and the paused loop.
        var aborted = await coordinator.AbortAsync("ci-deploy-retry");

        Assert.Equal(nameof(MaintenanceDrainState.Aborted), aborted.State);
        Assert.False(aborted.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(graph.Project.Id));
        Assert.Null(await PersistedLoopReasonAsync(graph.Project.Id));
        Assert.Equal(1, aborted.ActiveRunCount);
    }

    [Fact]
    public async Task AJoinedDrainNeverShortensALongerExistingBudget()
    {
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);
        var start = RoundToSecond(DateTimeOffset.UtcNow);
        var time = new ManualTimeProvider(start);
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out _,
            time: time);

        var first = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        Assert.Equal(start.AddSeconds(30), first.DeadlineAt);

        time.Advance(TimeSpan.FromSeconds(1));
        var joined = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy-retry",
            TimeoutSeconds: 10));

        Assert.Equal(first.DrainId, joined.DrainId);
        Assert.Equal(nameof(MaintenanceDrainState.Draining), joined.State);
        Assert.Equal(start.AddSeconds(30), joined.DeadlineAt);
    }

    [Fact]
    public async Task AReadyDrainDoesNotDenyAFreshAttemptWhenLiveWorkAppeared()
    {
        // A Ready row is only reusable while the live counts stay zero. A run inserted after Ready
        // (or a worker command from an API path outside the claim gate) must open a fresh Draining
        // row with its own budget instead of returning the old Ready answer.
        var graph = await SeedRunningProjectAsync(WorkItemStatus.Running);
        var start = RoundToSecond(DateTimeOffset.UtcNow);
        var time = new ManualTimeProvider(start);
        var coordinator = CreateCoordinator(
            new MaintenanceGate(),
            "maintenance-test-instance",
            out var gate,
            time: time);

        var first = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 1));
        var firstReady = await coordinator.WaitForDrainAsync(first.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), firstReady.State);

        // Work appears after Ready was recorded; the same drain must not report Ready for it.
        var runId = await AddRunAsync(graph, graph.Task.Id, RunStatus.Running);

        var fresh = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-retry",
            TimeoutSeconds: 30));

        Assert.Equal(nameof(MaintenanceDrainState.Draining), fresh.State);
        Assert.NotEqual(first.DrainId, fresh.DrainId);
        Assert.Equal(start.AddSeconds(30), fresh.DeadlineAt);
        Assert.Equal(1, fresh.ActiveRunCount);
        Assert.Equal(runId, Assert.Single(fresh.ActiveRuns).RunId);
        Assert.True(fresh.ClaimsBlocked);
        Assert.Equal(MaintenanceDrainState.Draining, await PersistedStateAsync());

        var status = await coordinator.GetStatusAsync();
        Assert.Equal(nameof(MaintenanceDrainState.Draining), status.State);
        Assert.Equal(fresh.DrainId, status.DrainId);

        await SetRunStatusAsync(runId, RunStatus.Succeeded);
        var ready = await coordinator.WaitForDrainAsync(fresh.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Empty(ready.RemainingWork);

        // Resume still releases the gate and resumes the loop after the fresh attempt.
        var resumed = await coordinator.ResumeAsync("ci-retry");
        Assert.Equal(nameof(MaintenanceDrainState.Resumed), resumed.State);
        Assert.False(resumed.ClaimsBlocked);
        Assert.False(gate.ClaimsBlocked);
        Assert.Equal(LoopStatus.Running, await PersistedLoopStatusAsync(graph.Project.Id));
    }

    [Fact]
    public async Task ADrainWithoutAnyLiveWorkBecomesReadyWithEveryCountZero()
    {
        await SeedRunningProjectAsync(WorkItemStatus.Ready);
        var coordinator = CreateCoordinator(out _);

        var started = await coordinator.BeginDrainAsync(new MaintenanceDrainRequest(
            Actor: "ci-deploy",
            TimeoutSeconds: 30));
        var ready = await coordinator.WaitForDrainAsync(started.DrainId!.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(nameof(MaintenanceDrainState.Ready), ready.State);
        Assert.Equal(0, ready.ActiveRunCount);
        Assert.Equal(0, ready.ReviewerSessionCount);
        Assert.Equal(0, ready.DecisionClaimCount);
        Assert.Equal(0, ready.WorkerCommandCount);
        Assert.True(ready.HasDrainedWork);
        Assert.Empty(ready.RemainingWork);
        Assert.Equal(MaintenanceDrainState.Ready, await PersistedStateAsync());
    }

    private SupervisorLoop CreateSupervisorLoop(MaintenanceGate gate, IWorkSource source)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var options = new SupervisorOptions { WorkerId = WorkerId };

        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            new DapperTaskQueue(factory, time),
            source,
            new RecordingRunExecutor(),
            new RecordingRunLifecycle(),
            new NoOpReviewGate(),
            new SupervisorState(time),
            Options.Create(options),
            time,
            NullLogger<SupervisorLoop>.Instance,
            coordinator: null,
            maintenanceGate: gate);
    }

    private MaintenanceCoordinator CreateCoordinator(out MaintenanceGate gate) =>
        CreateCoordinator(new MaintenanceGate(), "maintenance-test-instance", out gate);

    private MaintenanceCoordinator CreateCoordinator(
        MaintenanceGate gate,
        string instanceId,
        out MaintenanceGate returnedGate,
        SupervisorRunCoordinator? runPool = null,
        TimeProvider? time = null)
    {
        returnedGate = gate;
        return CreateCoordinator(Database.CreateFactory(), gate, instanceId, runPool, time);
    }

    private static MaintenanceCoordinator CreateCoordinator(
        IDbContextFactory<AtriumDbContext> factory,
        MaintenanceGate gate,
        string instanceId,
        SupervisorRunCoordinator? runPool = null,
        TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        return new MaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, time),
            new MaintenanceDrainStore(factory, time),
            gate,
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            new AtriumInstance(time, instanceId),
            Options.Create(new MaintenanceOptions
            {
                DrainTimeoutSeconds = 30,
                MaxDrainTimeoutSeconds = 60,
                PollMilliseconds = 25
            }),
            time,
            NullLogger<MaintenanceCoordinator>.Instance,
            runPool);
    }

    private async Task<TaskGraph> SeedRunningProjectAsync(WorkItemStatus taskStatus)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = taskStatus;
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = LoopStatus.Running,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            DeadlineAt = DateTimeOffset.UtcNow.AddHours(1),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<(Guid TaskId, Guid RunId)> AddReviewTaskAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = "review me",
            Description = "review",
            AcceptanceCriteria = "review",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            AgentAttempts = 1
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = (await db.Agents.SingleAsync(agent => agent.ProjectId == projectId)).Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return (task.Id, run.Id);
    }

    private async Task<Guid> AddReviewAttemptAsync(
        Guid taskId,
        Guid runId,
        ReviewAttemptStatus status = ReviewAttemptStatus.Prompted,
        DateTimeOffset? leaseExpiresAt = null)
    {
        await using var db = Database.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var attempt = new ReviewAttempt
        {
            RunId = runId,
            TaskId = taskId,
            Status = status,
            Attempt = 1,
            LeaseOwner = "maintenance-review-owner",
            LeaseExpiresAt = leaseExpiresAt ?? now.AddMinutes(5),
            CreatedAt = now.AddMinutes(-1),
            UpdatedAt = now.AddMinutes(-1)
        };
        db.ReviewAttempts.Add(attempt);
        await db.SaveChangesAsync();
        return attempt.Id;
    }

    private async Task CompleteReviewAttemptAsync(Guid runId, ReviewAttemptStatus status)
    {
        await using var db = Database.CreateDbContext();
        var attempt = await db.ReviewAttempts.SingleAsync(row =>
            row.RunId == runId &&
            (row.Status == ReviewAttemptStatus.Pending ||
             row.Status == ReviewAttemptStatus.Prompted));
        attempt.Status = status;
        attempt.CompletedAt = DateTimeOffset.UtcNow;
        attempt.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task<Guid> AddRunAsync(TaskGraph graph, Guid taskId, RunStatus status)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = taskId,
            AgentInstanceId = graph.Agent.Id,
            Status = status,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task SetRunStatusAsync(Guid runId, RunStatus status)
    {
        await using var db = Database.CreateDbContext();
        var run = await db.Runs.SingleAsync(row => row.Id == runId);
        run.Status = status;
        run.EndedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task SetDecisionClaimAsync(
        Guid taskId,
        Guid? claimToken,
        DateTimeOffset? claimUntil)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(row => row.Id == taskId);
        task.DecisionClaimToken = claimToken;
        task.DecisionClaimUntil = claimUntil;
        await db.SaveChangesAsync();
    }

    private async Task<WorkerNode> AddWorkerAsync(string name)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = name,
            TokenHash = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task<Guid> AddWorkerCommandAsync(
        Guid workerId,
        WorkerCommandStatus status,
        DateTimeOffset? expiresAt,
        DateTimeOffset? leaseUntil,
        string kind)
    {
        await using var db = Database.CreateDbContext();
        var command = new WorkerCommand
        {
            WorkerId = workerId,
            Kind = kind,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = status == WorkerCommandStatus.Running
                ? DateTimeOffset.UtcNow.AddMinutes(-1)
                : null,
            ExpiresAt = expiresAt,
            LeaseUntil = leaseUntil
        };
        db.WorkerCommands.Add(command);
        await db.SaveChangesAsync();
        return command.Id;
    }

    private async Task SetWorkerCommandStatusAsync(Guid commandId, WorkerCommandStatus status)
    {
        await using var db = Database.CreateDbContext();
        var command = await db.WorkerCommands.SingleAsync(row => row.Id == commandId);
        command.Status = status;
        command.CompletedAt = DateTimeOffset.UtcNow;
        command.LeaseUntil = null;
        await db.SaveChangesAsync();
    }

    private async Task AddReviewVerdictAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        db.Approvals.Add(new Approval
        {
            RunId = runId,
            Kind = ReviewSchema.ReviewKind,
            Status = ApprovalStatus.Pending,
            PayloadJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task AddDecisionAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        db.Approvals.Add(new Approval
        {
            RunId = runId,
            Kind = ReviewSchema.DecisionKind,
            Status = ApprovalStatus.Approved,
            PayloadJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            DecidedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task SetLoopStatusAsync(
        Guid projectId,
        LoopStatus status,
        LoopStopReason? reason,
        string? detail)
    {
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleAsync(row => row.ProjectId == projectId);
        loop.Status = status;
        loop.StopReason = reason;
        loop.StopDetail = detail;
        loop.UpdatedAt = DateTimeOffset.UtcNow;
        loop.UpdatedBy = ProjectLoopActors.Human;
        await db.SaveChangesAsync();
    }

    private async Task SetLoopPausedByHumanAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleAsync(row => row.ProjectId == projectId);
        loop.Status = LoopStatus.Paused;
        loop.StopReason = LoopStopReason.PausedByHuman;
        loop.StopDetail = "Paused by human.";
        loop.UpdatedAt = DateTimeOffset.UtcNow;
        loop.UpdatedBy = ProjectLoopActors.Human;
        await db.SaveChangesAsync();
    }

    private async Task<LoopStatus> PersistedLoopStatusAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return (await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == projectId)).Status;
    }

    private async Task<LoopStopReason?> PersistedLoopReasonAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return (await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == projectId)).StopReason;
    }

    /// <summary>PostgreSQL timestamps keep microseconds; whole seconds keep assertions exact.</summary>
    private static DateTimeOffset RoundToSecond(DateTimeOffset value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));

    private async Task<MaintenanceDrainState> PersistedStateAsync()
    {
        await using var db = Database.CreateDbContext();
        return (await db.MaintenanceDrains.AsNoTracking().OrderByDescending(row => row.StartedAt).FirstAsync()).State;
    }

    private async Task<string> PersistedDrainActorAsync()
    {
        await using var db = Database.CreateDbContext();
        return (await db.MaintenanceDrains.AsNoTracking().OrderByDescending(row => row.StartedAt).FirstAsync()).Actor;
    }

    private async Task<int> CountRunsAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Runs.CountAsync(run => run.Task.ProjectId == projectId);
    }

    /// <summary>A factory whose contexts cannot be created, to exercise a failed durable write.</summary>
    private sealed class ThrowingDbContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() =>
            throw new InvalidOperationException("The database is unavailable.");

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<AtriumDbContext>(
                new InvalidOperationException("The database is unavailable."));
    }
}
