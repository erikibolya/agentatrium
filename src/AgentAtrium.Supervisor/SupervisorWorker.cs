using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Hosts the bounded supervisor pool: it ticks the loop when the poll interval elapses or when
/// <see cref="SupervisorSignal"/> is raised by a loop control action, and projects each outcome
/// into <see cref="SupervisorState"/>. There is no heartbeat-only path; a tick is a real loop
/// decision.
/// </summary>
/// <remarks>
/// <para>
/// A wake opens one <see cref="SupervisorLoop.ExecuteOnceAsync"/> pipeline per usable roster agent
/// of the projects running in that pass, read from the persisted roster on every wake. Each one
/// remains the single-claim unit: it claims exactly one task through <see cref="IWorkSource"/> and
/// executes it. The worker fills freed slots after a pipeline that ran a task and lets every other
/// in-flight pipeline finish before it returns. The claim gate in
/// <see cref="SupervisorRunCoordinator"/> ensures a QueueEmpty stop is never written while one of
/// those pipelines is in flight.
/// </para>
/// <para>
/// There is no global concurrency setting. Hiring an agent raises that project's capacity; the
/// queue enforces the per-role and per-agent limit atomically, and the worker's pool width is the
/// sum of the usable agents of the projects eligible in the pass. A stopped, paused or archived
/// project contributes no slots, and each project's share is capped by its own agents. The roster
/// is re-read before every refill and on a short interval while the pool is busy, so a hire, a
/// temporary boost expiry, a pause or a resume is usable inside the running pass without a process
/// restart.
/// </para>
/// <para>
/// Lease recovery is independent of the loop. It runs once before the first claim and then on the
/// <see cref="SupervisorOptions.RecoveryIntervalSeconds"/> timer, even while the durable loop is
/// Paused or Stopped, so an expired lease from a crashed worker is reclaimed without a human
/// restarting the loop. Its failure is isolated from the tick path: the worker logs it, reports it
/// in <see cref="SupervisorState"/> and retries on the next interval.
/// </para>
/// <para>
/// Agent-state reconciliation runs once at startup and on every tick. It clears a stale
/// <see cref="AgentState.Error"/> from an agent that has no active run; the blocked task keeps its
/// stop reason on the board. A reconciliation failure is logged and never stops the worker.
/// </para>
/// </remarks>
public sealed class SupervisorWorker(
    SupervisorLoop loop,
    SupervisorRecovery recovery,
    SupervisorKeepAlive keepAlive,
    SupervisorState state,
    SupervisorSignal signal,
    SupervisorEvents events,
    IDbContextFactory<AtriumDbContext> factory,
    AgentStateReconciler reconciler,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorWorker> logger,
    ISupervisorCapacity? capacity = null,
    MaintenanceGate? maintenanceGate = null,
    AttemptBudgetWatchdog? attemptWatchdog = null,
    IAutoBoostScheduler? autoBoost = null,
    IGoalStatusReconciler? goalStatus = null) : BackgroundService
{
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    /// <summary>
    /// The minimum number of pipelines one poll or signal may start. The real wake budget is the
    /// roster capacity plus the reviewer slot, so a large floor is never capped; this floor keeps a
    /// broken work source from spinning the host on an empty roster.
    /// </summary>
    public const int MaxTicksPerWake = 32;

    /// <summary>
    /// How often a busy pool re-reads the roster between pipeline completions. A hire wakes the
    /// host loop, but a pass that is already draining a backlog must notice it without waiting for
    /// the entire backlog, so the wait polls the roster on this short interval.
    /// </summary>
    public static readonly TimeSpan CapacityRefreshInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Set by the current pass when one of its pipelines fails. A failed pipeline leaves the
    /// status at "error"; the final projection must not replace it with a benign idle result.
    /// The worker runs one pass at a time, so a single field is enough.
    /// </summary>
    private bool _passHadFailure;

    /// <summary>
    /// Rotation cursor for the fair-share allocation: the position in the eligible project order
    /// that the next scheduling decision serves first. After each decision it is moved to the
    /// project just after the last one that received a slot, so the next freed slot goes to the next
    /// project in line. When more projects are ready than there are slots that pointer walks the
    /// waiting projects one completion at a time, so a window tail can never be starved by its own
    /// head. When every eligible project already holds a slot it keeps rotating the spare capacity.
    /// It is process state, not a persisted setting: a restart starts again at the oldest project,
    /// which is deterministic.
    /// </summary>
    private int _shareRotation;

    /// <summary>
    /// The last usable agent count read per project. It is process state refreshed on every
    /// scheduling decision and on the short interval while the pool is busy, so a hire, a temporary
    /// boost expiry, a pause or a resume is visible inside the running pass. A project missing from
    /// this map has no usable agent. <see cref="_hasProjectBreakdown"/> is false for a test double
    /// or a roster read that only exposes a global width; in that case the fixed global capacity is
    /// used unchanged.
    /// </summary>
    private IReadOnlyDictionary<Guid, int> _projectCapacities = new Dictionary<Guid, int>();
    private int _rosterTotal;
    private bool _hasProjectBreakdown;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = options.Value.WorkerId;
        state.MarkAlive(workerId);
        logger.LogInformation(
            "Supervisor {WorkerId} started; polling every {PollIntervalSeconds}s, pooling one pipeline per roster agent, recovering leases every {RecoveryIntervalSeconds}s and waking on control signals.",
            workerId,
            options.Value.PollIntervalSeconds,
            options.Value.RecoveryIntervalSeconds);

        // Validation rejects a non-positive value, but a direct Options.Create (tests, host-only
        // wiring) can bypass it. A PeriodicTimer needs a positive period, so clamp the same way
        // the poll interval already is.
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds));
        var recoveryInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.RecoveryIntervalSeconds));

        try
        {
            // Startup recovery happens before the first claim. A transient database failure is
            // logged and left to the periodic recovery timer instead of failing host startup.
            await RunStartupAsync(stoppingToken);

            // Both periodic timers stay armed across signal wake-ups. Re-arming a one-shot
            // timeout after every tick would let a manual clock advance between the tick and the
            // next wait, which makes the worker miss a poll for a whole interval.
            using var timer = new PeriodicTimer(pollInterval, time);
            using var recoveryTimer = new PeriodicTimer(recoveryInterval, time);
            var pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            var recoveryTask = recoveryTimer.WaitForNextTickAsync(stoppingToken).AsTask();

            while (!stoppingToken.IsCancellationRequested)
            {
                using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var wakeTask = signal.WaitAsync(wakeCts.Token);
                var completed = await Task.WhenAny(pollTask, recoveryTask, wakeTask);

                if (completed == pollTask)
                {
                    // The poll fired; release the signal waiter so the next iteration can register
                    // a fresh one instead of consuming a later signal through a stale wait.
                    wakeCts.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(wakeTask);
                    await pollTask;
                    pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                    await RunPoolAsync(stoppingToken);
                }
                else if (completed == recoveryTask)
                {
                    // Lease recovery does not depend on the loop status. The signal waiter is
                    // released exactly as on a poll, and the recovery timer is re-armed before the
                    // attempt so a slow database call does not shorten the next interval.
                    wakeCts.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(wakeTask);
                    await recoveryTask;
                    recoveryTask = recoveryTimer.WaitForNextTickAsync(stoppingToken).AsTask();
                    await RunRecoveryAsync(stoppingToken);
                }
                else
                {
                    // A control action woke us; both timers remain armed for the next interval.
                    await wakeTask;
                    await RunPoolAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next tick or recovery.
        }
        finally
        {
            state.MarkStopped();
            events.NotifyChanged();
            logger.LogInformation("Supervisor {WorkerId} stopped.", workerId);
        }
    }

    /// <summary>
    /// Runs one bounded pool pass: allocate the free slots across the running projects with the
    /// deterministic fair-share policy, start one pipeline per allocated project, wait for a
    /// pipeline to finish, then reallocates the freed slot. A project that reports no work releases
    /// its share to the others inside the same pass; a capacity change opens the new slot without
    /// cancelling the pipelines already in flight.
    /// </summary>
    /// <remarks>
    /// Each builder pipeline is bound to exactly one project (<see cref="SupervisorLoop.ExecuteOnceAsync(Guid, CancellationToken)"/>).
    /// The worker owns the project allocation, so two pipelines started together cannot both pick the
    /// same oldest project and leave another project waiting: the first allocation gives every
    /// eligible project one guaranteed slot, spare slots go to the largest deficit in rotation
    /// order, and the rotation advances past the last project served so the next completion serves
    /// the next project in line. With more ready projects than slots that pointer walks the waiting
    /// projects one at a time, so no project can renew its slot while another stays at zero. Slots
    /// still held by a project that is no longer eligible are reserved before
    /// the eligible projects are split, so a draining paused run cannot let the oldest ready
    /// project take every free slot while a newer ready project waits. A project that returns
    /// <see cref="LoopOutcomeKind.NoWork"/> or <see cref="LoopOutcomeKind.Idle"/> is excluded for
    /// the rest of the pass, which releases its share. A <see cref="LoopOutcomeKind.RanTask"/>
    /// clears the exclusions because a finished task can release dependent or same-scope work in
    /// another project. The started-pipeline budget (<c>max(32, capacity + 1)</c>) still bounds a
    /// pass, so an empty queue cannot spin the worker.
    /// </remarks>
    public async Task RunPoolOnceAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();
        _passHadFailure = false;

        // A deployment drain owns the loop state until the new process resumes. The pool pass must
        // not run reconciliation writes or restart a queue-empty loop during the drain, and it must
        // not claim either. Checked before the roster refresh so the drain path has no side effect.
        if (HaltForMaintenance())
        {
            return;
        }

        // Elastic capacity is decided before the roster is read: a role that became waitable since
        // the last wake receives its externalist now, so the same pass can claim its task. The
        // pass is idempotent and serialised by the service; a failure is already logged there.
        await ReconcileAutoBoostAsync(cancellationToken);
        await RefreshRosterAsync(cancellationToken);
        await PreparePoolPassAsync(cancellationToken);

        var coordinator = loop.Coordinator;
        var inFlight = new List<Pipeline>();
        var excluded = new HashSet<Guid>();
        var starts = 0;
        var mayStart = true;
        var last = LoopOutcome.Idle;

        while (true)
        {
            if (mayStart)
            {
                // Read the roster again before each refill. A hire can land between two
                // completions of one pass, and the pool must use the wider roster now rather
                // than at the end of a pass that may drain the entire backlog first.
                await RefreshRosterAsync(cancellationToken);

                var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
                    factory,
                    cancellationToken);
                var eligible = projectIds
                    .Where(projectId => !excluded.Contains(projectId))
                    .ToArray();

                var inFlightByProject = BuildBuilderCounts(inFlight);

                // The coordinator's lane width is the usable total for the projects that are
                // running now plus any run still draining for a project that just stopped. It is
                // not every roster row: a stopped project's agents cannot execute another project's
                // task.
                var usableCapacity = ResolveUsableCapacity(projectIds, inFlightByProject);
                coordinator.SetCapacity(usableCapacity);

                // The fair-share budget is the usable agents of the projects still eligible in this
                // pass, plus any lane held by a project that left the eligible set. A project that
                // returned no work releases its share to the others.
                var builderBudget = ResolveBuilderBudget(eligible, inFlightByProject);
                var projectCapacities = ProjectCapacitiesOrNull();
                var rotationOffset = _shareRotation;

                // The wake must be able to fill the whole usable roster even when it is larger than
                // the historical 32-pipeline bound. The extra slot is the reviewer lane.
                var wakeBudget = Math.Max(MaxTicksPerWake, builderBudget + 1);
                PublishSharePlan(
                    eligible,
                    inFlightByProject,
                    builderBudget,
                    rotationOffset,
                    projectCapacities);

                // Fill every free builder slot with the project that most needs it. The pool owns
                // this decision, so the order is deterministic even when several pipelines start
                // together. The last served project is remembered so the next decision starts just
                // after it and the freed slot goes to the next project in line.
                Guid? lastServed = null;
                while (starts < wakeBudget)
                {
                    var buildersInFlight = inFlight.Count(pipeline => pipeline.IsBuilder);
                    if (buildersInFlight >= builderBudget)
                    {
                        break;
                    }

                    var next = SupervisorFairShare.ChooseNext(
                        eligible,
                        BuildBuilderCounts(inFlight),
                        builderBudget,
                        rotationOffset,
                        projectCapacities);
                    if (next is not { } projectId)
                    {
                        break;
                    }

                    starts++;
                    lastServed = projectId;
                    inFlight.Add(new Pipeline(
                        RunProjectPipelineAsync(projectId, cancellationToken),
                        projectId,
                        IsBuilder: true));
                }

                // A full builder pool must not starve the reviewer. Add one extra pipeline only
                // when a due review exists and no reviewer pipeline is already running; the loop
                // still reserves the single reviewer slot, so a duplicate extra tick is a no-op.
                if (!inFlight.Any(pipeline => !pipeline.IsBuilder) && starts < wakeBudget)
                {
                    if (await FindProjectWithDueReviewAsync(cancellationToken) is { } reviewProjectId)
                    {
                        starts++;
                        inFlight.Add(new Pipeline(
                            RunReviewPipelineAsync(reviewProjectId, cancellationToken),
                            reviewProjectId,
                            IsBuilder: false));
                    }
                }

                // Publish again with the pipelines actually started so the status shows which
                // project is running and which still waits for a slot, then move the rotation just
                // past the project served last. The next completion therefore serves the next
                // project in line instead of handing the freed slot back to the one that finished,
                // and with more ready projects than slots the pointer walks them one by one.
                PublishSharePlan(
                    eligible,
                    BuildBuilderCounts(inFlight),
                    builderBudget,
                    rotationOffset,
                    projectCapacities);
                _shareRotation = SupervisorFairShare.NextRotation(eligible, lastServed, rotationOffset);
            }

            if (inFlight.Count == 0)
            {
                break;
            }

            var completion = Task.WhenAny(inFlight.Select(pipeline => pipeline.Task));
            if (await WaitForCompletionOrCapacityChangeAsync(completion, inFlight, cancellationToken))
            {
                // The roster grew while the pool was busy. Re-run the allocation so the waiting
                // project receives the new slot in this pass instead of waiting for the next wake.
                mayStart = true;
                continue;
            }

            var completed = await completion;
            var finished = inFlight.Single(pipeline => pipeline.Task == completed);
            inFlight.Remove(finished);
            var outcome = await completed;
            last = outcome;

            // The rotation was already pointed at the waiting project when the last plan was
            // published, so this completion only decides whether the project is eligible again.
            switch (outcome.Kind)
            {
                case LoopOutcomeKind.RanTask:
                    // A completion can release a dependency or the next same-scope task, so a
                    // project that looked idle earlier deserves a new probe.
                    excluded.Clear();
                    mayStart = true;
                    break;

                default:
                    // NoWork, Idle (paused/stopped) and Stopped (QueueEmpty, budget, ...) all mean
                    // this project should not receive another builder slot in this pass. Its share
                    // is released to the other projects and to the reviewer lane.
                    excluded.Add(finished.ProjectId);
                    mayStart = true;
                    break;
            }
        }

        // The state keeps every concurrent pipeline. Only the last one to finish may project the
        // final status, so a drained pool never shows a stale "running". A pipeline that failed
        // left the status at "error"; the pool must not overwrite that with the idle result.
        if (!coordinator.HasInFlight && !_passHadFailure)
        {
            state.SetStatus(StatusFor(last));
        }

        events.NotifyChanged();
    }

    /// <summary>
    /// Publishes the current per-project share plan to the status. The plan includes the project
    /// order, the slots it was granted and the pipelines already occupying them, so a human can see
    /// that a project is waiting because an older project holds the spare slot. The same rotation
    /// offset used for the next <see cref="SupervisorFairShare.ChooseNext"/> is passed in so the
    /// published plan and the actual choices always agree.
    /// </summary>
    private void PublishSharePlan(
        IReadOnlyList<Guid> eligibleProjects,
        IReadOnlyDictionary<Guid, int> inFlightByProject,
        int capacity,
        int rotationOffset,
        IReadOnlyDictionary<Guid, int>? projectCapacities)
    {
        // Pass the in-flight counts so the plan shows (a) the slots reserved by projects that are
        // no longer eligible and (b) the effective capacity left for the ready projects. The plan
        // therefore matches the decision ChooseNext makes in the same pass. The per-project caps
        // keep every row inside that project's own usable agents.
        var plan = SupervisorFairShare.Allocate(
                eligibleProjects,
                capacity,
                inFlightByProject,
                rotationOffset,
                projectCapacities)
            .Select(share => share with
            {
                Active = Math.Max(0, inFlightByProject.GetValueOrDefault(share.ProjectId))
            })
            .ToArray();

        state.SetProjectLoads(plan);
    }

    /// <summary>
    /// The per-project capacities the allocator must honour, or <c>null</c> for a capacity source
    /// that only exposes a global width (a test double or a roster read without projects). Without
    /// this, an allocator with no cap evidence keeps its historical even split.
    /// </summary>
    private IReadOnlyDictionary<Guid, int>? ProjectCapacitiesOrNull() =>
        _hasProjectBreakdown ? _projectCapacities : null;

    private static IReadOnlyDictionary<Guid, int> BuildBuilderCounts(IReadOnlyList<Pipeline> inFlight)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var pipeline in inFlight)
        {
            if (pipeline.IsBuilder)
            {
                counts[pipeline.ProjectId] = counts.GetValueOrDefault(pipeline.ProjectId) + 1;
            }
        }

        return counts;
    }

    /// <summary>
    /// The one-time work before the first claim of a pass: repair stale agent state and restart a
    /// loop that stopped only because its queue was empty. Both used to run inside every project
    /// tick; with one pipeline bound per project they run once per pass instead.
    /// </summary>
    private async Task PreparePoolPassAsync(CancellationToken cancellationToken)
    {
        // Block any exhausted Ready/stale Running row before a claim is attempted. The claim
        // predicate would skip it silently, which is exactly the "idle Atrium with an exhausted
        // task" failure; the watchdog turns it into a visible Needs Attention card first.
        await RunAttemptBudgetWatchdogAsync(cancellationToken);
        await RunReconcileAsync(cancellationToken);
        await RunGoalStatusReconcileAsync(cancellationToken);

        var restarted = await keepAlive.RestartAsync(cancellationToken);
        if (restarted > 0)
        {
            logger.LogInformation(
                "Supervisor {WorkerId} restarted {Count} stopped loop(s) because work appeared.",
                options.Value.WorkerId,
                restarted);
        }
    }

    /// <summary>
    /// Waits for one pipeline to finish, refreshing the roster while the pool is busy. Returns
    /// <see langword="true"/> when the capacity changed before the pipeline finished, so the
    /// caller refills the new slot in the same pass. The refresh runs on the injected clock, so a
    /// test advances time instead of sleeping. It does not consume <see cref="SupervisorSignal"/>:
    /// control actions stay for the host loop, which owns the wake.
    /// </summary>
    private async Task<bool> WaitForCompletionOrCapacityChangeAsync(
        Task completion,
        IReadOnlyList<Pipeline> inFlight,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        while (!completion.IsCompleted)
        {
            var delay = Task.Delay(CapacityRefreshInterval, time, linked.Token);
            var completed = await Task.WhenAny(completion, delay);
            if (completed == completion)
            {
                linked.Cancel();
                await SupervisorSignal.ObserveCancellationAsync(delay);
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            await delay;
            cancellationToken.ThrowIfCancellationRequested();

            var previous = loop.Coordinator.Capacity;
            await RefreshRosterAsync(cancellationToken);
            var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
                factory,
                cancellationToken);
            var usable = ResolveUsableCapacity(projectIds, BuildBuilderCounts(inFlight));
            if (usable != previous)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The first running project with a review the policy can advance now. Used to decide which
    /// project owns the reserved reviewer pipeline; the review lane is independent of the builder
    /// slots, so a review cannot be blocked forever by builders from another project.
    /// </summary>
    private async Task<Guid?> FindProjectWithDueReviewAsync(CancellationToken cancellationToken)
    {
        var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
            factory,
            cancellationToken);

        foreach (var projectId in projectIds)
        {
            if (await loop.HasDueReviewAsync(projectId, cancellationToken))
            {
                return projectId;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs one pool pass and converts a transient failure into an error report. Cancellation is
    /// the shutdown path and ends <see cref="ExecuteAsync"/>; any other exception is logged and
    /// retried on the next poll or signal so a database outage cannot kill the host.
    /// </summary>
    private async Task RunPoolAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunPoolOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Supervisor pool tick failed; retrying on the next poll or signal.");
            state.Tick();
            if (!loop.Coordinator.HasInFlight)
            {
                state.SetStatus("error");
            }

            events.NotifyChanged();
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when a deployment drain blocks claims. The caller must not
    /// reconcile, restart a stopped loop or claim work; the loop row stays Running for the next
    /// process. A drain that starts while pipelines are already in flight does not cancel them; the
    /// status keeps showing them until they finish.
    /// </summary>
    private bool HaltForMaintenance()
    {
        if (maintenanceGate?.ClaimsBlocked != true)
        {
            return false;
        }

        if (!loop.Coordinator.HasInFlight)
        {
            state.SetStatus("draining");
        }

        events.NotifyChanged();
        return true;
    }

    /// <summary>
    /// Runs the startup work that must happen before the first claim: lease recovery and agent-state
    /// reconciliation. Public so a test can drive the exact startup path without waiting on timers.
    /// </summary>
    public async Task RunStartupAsync(CancellationToken stoppingToken = default)
    {
        await RunRecoveryAsync(stoppingToken);
        await RunReconcileAsync(stoppingToken);
        await RunGoalStatusReconcileAsync(stoppingToken);
    }

    /// <summary>
    /// Runs one elastic-capacity pass. The scheduler implementation owns its own error handling and
    /// database lock; a host without an auto scheduler (tests, host-only wiring) skips it.
    /// </summary>
    private async Task ReconcileAutoBoostAsync(CancellationToken stoppingToken)
    {
        if (autoBoost is null)
        {
            return;
        }

        try
        {
            await autoBoost.ReconcileAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Auto temporary-boost scheduling failed; the worker keeps the other pipelines and retries on the next wake.");
        }
    }

    /// <summary>
    /// Runs one agent-state reconciliation attempt. A failure is logged and retried on the next
    /// tick; it never stops the worker or rolls back a task transition.
    /// </summary>
    private async Task RunReconcileAsync(CancellationToken stoppingToken)
    {
        try
        {
            await reconciler.ReconcileAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Agent-state reconciliation failed; the worker stays alive and retries on the next tick.");
        }
    }

    /// <summary>
    /// Runs one parent-goal reconciliation sweep. The rule is idempotent, so every tick can call
    /// it; a failure is logged and retried on the next tick without stopping the worker or
    /// rolling back a task transition.
    /// </summary>
    private async Task RunGoalStatusReconcileAsync(CancellationToken stoppingToken)
    {
        try
        {
            var changes = await _goalStatus.ReconcileAllAsync(stoppingToken);
            if (changes.Count > 0)
            {
                logger.LogInformation(
                    "Parent-goal reconciliation updated {GoalCount} goal row(s) from their children.",
                    changes.Count);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation failed; the worker stays alive and retries on the next tick.");
        }
    }

    /// <summary>
    /// Runs one lease-recovery attempt, then sweeps the attempt budget. Recovery can turn an
    /// expired lease into an infrastructure requeue (which gives the agent attempt back) or into an
    /// infrastructure block; the watchdog then applies the separate agent-budget invariant to every
    /// remaining Ready or stale Running row. Neither failure stops the worker.
    /// </summary>
    private async Task RunRecoveryAsync(CancellationToken stoppingToken)
    {
        try
        {
            await recovery.RecoverAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning(
                "Supervisor lease recovery failed; the worker stays alive and retries on the next recovery interval.");
        }

        await RunAttemptBudgetWatchdogAsync(stoppingToken);
    }

    /// <summary>
    /// Runs one attempt-budget sweep. A failure is logged and retried on the next tick; it never
    /// stops the worker or rolls back lease recovery. A test or host-only wiring without the
    /// watchdog simply skips it.
    /// </summary>
    private async Task RunAttemptBudgetWatchdogAsync(CancellationToken stoppingToken)
    {
        if (attemptWatchdog is null)
        {
            return;
        }

        try
        {
            await attemptWatchdog.EnforceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Attempt-budget enforcement failed; the worker stays alive and retries on the next tick.");
        }
    }

    /// <summary>
    /// Runs exactly one loop pipeline (the single-claim unit) and updates
    /// <see cref="SupervisorState"/>. Public so tests can drive one tick without sleeping.
    /// </summary>
    public async Task<LoopOutcome> TickAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();

        // A deployment drain owns the loop state until the new process resumes. Do not restart a
        // queue-empty loop or run reconciliation writes during the drain; no claim happens either.
        if (HaltForMaintenance())
        {
            return LoopOutcome.Idle;
        }

        // A one-shot tick is also a wake: elastic roles are staffed before this project executes.
        await ReconcileAutoBoostAsync(cancellationToken);

        // Exhausted Ready rows are blocked before the claim and keep-alive reads, so the board
        // never looks idle while an unclaimable task waits.
        await RunAttemptBudgetWatchdogAsync(cancellationToken);

        // A stale Error left by an older build or a crash is repaired on every tick. The task keeps
        // its stop reason; only the agent's availability is corrected.
        await RunReconcileAsync(cancellationToken);

        // A goal's persisted status is derived from its children; the tick repairs any row a
        // lifecycle writer, a retry or a review decision could not reconcile immediately.
        await RunGoalStatusReconcileAsync(cancellationToken);

        // A loop that stopped only because its queue was empty is restarted as soon as work
        // appears. Human stops and budget/deadline/failure gates are never overridden.
        var restarted = await keepAlive.RestartAsync(cancellationToken);
        if (restarted > 0)
        {
            logger.LogInformation(
                "Supervisor {WorkerId} restarted {Count} stopped loop(s) because work appeared.",
                options.Value.WorkerId,
                restarted);
        }

        // Every project whose loop is Running is scheduled, oldest project first.
        var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
            factory,
            cancellationToken);
        var outcome = LoopOutcome.Idle;

        foreach (var projectId in projectIds)
        {
            var next = await loop.ExecuteOnceAsync(projectId, cancellationToken);
            outcome = Prefer(outcome, next);

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        // The state keeps every concurrent pipeline. Only the last one to finish may project the
        // outcome's status; projecting it earlier would clear another pipeline's active task.
        if (!loop.Coordinator.HasInFlight)
        {
            state.SetStatus(StatusFor(outcome));
        }

        events.NotifyChanged();
        return outcome;
    }

    /// <summary>
    /// Keeps the most informative outcome of a multi-project tick. A task that ran wins; otherwise
    /// a project that is waiting is a better global hint than one that just stopped its empty loop.
    /// </summary>
    private static LoopOutcome Prefer(LoopOutcome current, LoopOutcome next) =>
        Rank(next) > Rank(current) ? next : current;

    private static int Rank(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => 3,
        LoopOutcomeKind.NoWork => 2,
        LoopOutcomeKind.Stopped => 1,
        _ => 0
    };

    /// <summary>
    /// Reads the persisted roster per project. A read failure keeps the last known breakdown
    /// instead of shrinking or inventing capacity. The roster includes every non-archived project,
    /// including one with zero usable agents, so the worker can tell "this project has no agents"
    /// from "the capacity source has no per-project evidence".
    /// </summary>
    private async Task RefreshRosterAsync(CancellationToken cancellationToken)
    {
        if (capacity is null)
        {
            return;
        }

        try
        {
            var projectCapacities = await capacity.GetProjectCapacitiesAsync(cancellationToken);
            if (projectCapacities.Count > 0)
            {
                _projectCapacities = projectCapacities;
                _hasProjectBreakdown = true;
                _rosterTotal = projectCapacities.Values.Sum();
            }
            else
            {
                _projectCapacities = new Dictionary<Guid, int>();
                _hasProjectBreakdown = false;
                _rosterTotal = await capacity.GetCapacityAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not read the agent roster for supervisor capacity; keeping the previous capacity {Capacity}.",
                loop.Coordinator.Capacity);
        }
    }

    /// <summary>
    /// Usable builder lanes for the projects running now, plus a lane still held by a run whose
    /// project just stopped or paused. Excluded projects stay part of this physical total: the
    /// exclusion only releases their share for this pass, it does not delete their agents.
    /// </summary>
    private int ResolveUsableCapacity(
        IReadOnlyList<Guid> runningProjectIds,
        IReadOnlyDictionary<Guid, int> inFlightByProject)
    {
        if (!_hasProjectBreakdown)
        {
            return _rosterTotal;
        }

        var running = runningProjectIds.ToHashSet();
        var total = runningProjectIds.Sum(projectId => ProjectCapacity(projectId));
        foreach (var (projectId, count) in inFlightByProject)
        {
            if (!running.Contains(projectId))
            {
                total += Math.Max(0, count);
            }
        }

        return total;
    }

    /// <summary>
    /// The fair-share budget for the projects eligible in this pass: their own usable agents plus a
    /// lane held by a project that is no longer eligible. The exclusion releases the excluded
    /// project's unused agents to the remaining eligible projects in the same pass.
    /// </summary>
    private int ResolveBuilderBudget(
        IReadOnlyList<Guid> eligibleProjectIds,
        IReadOnlyDictionary<Guid, int> inFlightByProject)
    {
        if (!_hasProjectBreakdown)
        {
            return _rosterTotal;
        }

        var eligible = eligibleProjectIds.ToHashSet();
        var total = eligibleProjectIds.Sum(projectId => ProjectCapacity(projectId));
        foreach (var (projectId, count) in inFlightByProject)
        {
            if (!eligible.Contains(projectId))
            {
                total += Math.Max(0, count);
            }
        }

        return total;
    }

    private int ProjectCapacity(Guid projectId) =>
        Math.Max(0, _projectCapacities.GetValueOrDefault(projectId));

    private async Task<LoopOutcome> RunProjectPipelineAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        state.Tick();

        try
        {
            return await loop.ExecuteOnceAsync(projectId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _passHadFailure = true;
            logger.LogError(
                ex,
                "A supervisor pipeline for project {ProjectId} failed; the pool keeps the other pipelines and retries on the next poll or signal.",
                projectId);
            if (!loop.Coordinator.HasInFlight)
            {
                state.SetStatus("error");
            }

            events.NotifyChanged();
            return LoopOutcome.Idle;
        }
    }

    /// <summary>
    /// Runs the reserved reviewer pipeline for one project. It is the same project tick as a
    /// builder pipeline, so it advances a due review first and may claim builder work when the
    /// reviewer slot is already held. The separate lane keeps the review from starving behind a
    /// full builder pool; the loop's reviewer reservation prevents a second concurrent review.
    /// </summary>
    private Task<LoopOutcome> RunReviewPipelineAsync(
        Guid projectId,
        CancellationToken cancellationToken) =>
        RunProjectPipelineAsync(projectId, cancellationToken);

    private static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.RoleStaffing => "waiting for role",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.WorkerCapacity => "waiting for worker lane",
        LoopOutcomeKind.NoWork when outcome.NoWorkDetail is not null => "waiting for retry",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };

    /// <summary>
    /// One in-flight supervisor pipeline bound to a project. The builder flag keeps the reserved
    /// reviewer pipeline out of the builder-slot count so a finished builder is refilled while a
    /// review is still running.
    /// </summary>
    private sealed record Pipeline(Task<LoopOutcome> Task, Guid ProjectId, bool IsBuilder);
}
