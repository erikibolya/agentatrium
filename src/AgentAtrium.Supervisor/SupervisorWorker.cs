using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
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
/// Lease recovery is independent of the loop. The worker runs it once before the first claim, so a
/// crashed worker's expired lease is reclaimed before this process claims anything. The periodic
/// reclaim and the attempt-budget sweep belong to <see cref="SupervisorRecoveryTimer"/>, a separate
/// hosted timer, so a pool pass that holds a 30-minute run cannot delay them. The startup failure is
/// isolated from the tick path: the worker logs it, reports it in <see cref="SupervisorState"/> and
/// the hosted timer retries on its next interval.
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
    IGoalStatusReconciler? goalStatus = null,
    SupervisorLeaseService? lease = null,
    ITaskQueue? queue = null) : BackgroundService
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
    /// How often a busy pool probes the exact claim predicate for work that became claimable after
    /// the pass filled its slots. A roster refresh alone cannot see a new Ready task (a brief
    /// approval, a dependency completing or a new submission), so without this probe a freed slot
    /// is only reusable when an in-flight pipeline happens to finish. The probe is bounded by this
    /// interval and only runs while a builder slot is free; it never adds a second polling loop.
    /// </summary>
    public static readonly TimeSpan NewWorkProbeInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the worker runs the unstaffed diagnostic for a Running project that the roster
    /// allocation gave zero builder slots. Without a pipeline such a project would never evaluate
    /// its deadline or report why its Ready work cannot start. The interval bounds the extra
    /// stop-gate query so an empty roster does not generate one per poll; the last reported wait is
    /// reused between runs so the board never falls back to a misleading idle.
    /// </summary>
    public static readonly TimeSpan StaffingDiagnosticInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Set by the current pass when one of its pipelines or its unstaffed diagnostic fails. A
    /// failure that happens while another pipeline is still in flight cannot project "error"
    /// immediately without hiding that pipeline, so this flag owns the final projection once the
    /// pool drains: a later successful pipeline must not hide the failure, and a later failure must
    /// not leave a stale "running". The flag is reset at the start of every pass, so the next clean
    /// pass clears the error by projecting its own final status. The worker runs one pass at a time,
    /// so a single field is enough.
    /// </summary>
    private bool _passHadFailure;

    /// <summary>
    /// Number of pipelines currently in the pass's in-flight set. The pool runs one pass at a
    /// time, so a single counter is enough. It exists for tests that must park a pass on a known
    /// set of in-flight pipelines instead of guessing from a quiet window.
    /// </summary>
    private int _activePipelineCount;

    /// <summary>
    /// Set while the pass is inside its wait for a pipeline completion with the refresh delay
    /// timer already armed. A test can wait for this together with
    /// <see cref="ActivePipelineCount"/> to know the pass is parked on the expected pipelines.
    /// </summary>
    private int _waitingForPipelineCompletion;

    internal int ActivePipelineCount => Volatile.Read(ref _activePipelineCount);

    internal bool IsWaitingForPipelineCompletion =>
        Volatile.Read(ref _waitingForPipelineCompletion) == 1;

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
    /// The project whose review the single reserved reviewer lane served last. The builder rotation
    /// exists because the pool has several slots; the reviewer lane has exactly one, so without a
    /// rotation an older project with a continuous review backlog would be the first match on every
    /// scan and a newer running project's completed work would wait indefinitely. The next
    /// due-review scan starts at the project after this one and wraps, so another running project
    /// with a due review is offered the lane before the same project reviews again. It is process
    /// state, not a persisted setting: a restart starts again at the oldest project, which is
    /// deterministic.
    /// </summary>
    private Guid? _lastReviewedProjectId;

    /// <summary>
    /// Completed builder runs whose reviewer has not taken the reserved review lane yet. This is
    /// the worker's minimal review seam: each entry is the exact claim and run outcome the executor
    /// produced, so the reviewer sees the same task, run and retained worktree. The builder pipeline
    /// has already released its slot when the entry is queued; the single reviewer lane admits one
    /// entry at a time and a busy lane leaves the entry here for the next allocation instead of
    /// starting a second reviewer or holding a builder slot.
    /// </summary>
    private readonly Queue<PendingReview> _pendingReviews = new();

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

    /// <summary>
    /// Last unstaffed diagnostic per eligible project. The entry is reused between diagnostic
    /// intervals so a second pass inside the interval still projects the same waiting-for-role
    /// status instead of overwriting it with idle. It is removed as soon as the project has a
    /// usable agent or is no longer running.
    /// </summary>
    private readonly Dictionary<Guid, LoopOutcome> _staffingOutcomes = new();

    /// <summary>When each eligible project's unstaffed diagnostic last ran, on the injected clock.</summary>
    private readonly Dictionary<Guid, DateTimeOffset> _staffingDiagnosticAt = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = options.Value.WorkerId;
        state.MarkAlive(workerId);
        PublishLease();
        logger.LogInformation(
            "Supervisor {WorkerId} started; polling every {PollIntervalSeconds}s, pooling one pipeline per roster agent and waking on control signals. Lease recovery runs on its own hosted timer.",
            workerId,
            options.Value.PollIntervalSeconds);

        // Validation rejects a non-positive value, but a direct Options.Create (tests, host-only
        // wiring) can bypass it. A PeriodicTimer needs a positive period, so clamp the same way
        // the poll interval already is.
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds));

        try
        {
            // Startup recovery happens before the first claim. A transient database failure is
            // logged and left to the hosted recovery timer instead of failing host startup.
            await RunStartupAsync(stoppingToken);

            // The periodic timer stays armed across signal wake-ups. Re-arming a one-shot timeout
            // after every tick would let a manual clock advance between the tick and the next wait,
            // which makes the worker miss a poll for a whole interval.
            using var timer = new PeriodicTimer(pollInterval, time);
            var pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();

            while (!stoppingToken.IsCancellationRequested)
            {
                using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var wakeTask = signal.WaitAsync(wakeCts.Token);
                var completed = await Task.WhenAny(pollTask, wakeTask);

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
                else
                {
                    // A control action woke us; the poll timer remains armed for the next interval.
                    await wakeTask;
                    await RunPoolAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next tick.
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
    /// Each builder pipeline is bound to exactly one project
    /// (<see cref="SupervisorLoop.ExecuteBuilderOnceAsync(Guid, CancellationToken)"/>). The worker
    /// owns the project allocation, so two pipelines started together cannot both pick the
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
    /// <para>
    /// The reviewer is a separate pipeline, never part of a builder. A builder that leaves a
    /// succeeded run in Review queues its exact claim and run outcome; the next allocation starts
    /// the reviewer in the reserved lane even when the builder was the last pipeline. The single
    /// reviewer lane admits one entry at a time, and the queue survives a busy lane until the next
    /// allocation.
    /// </para>
    /// </remarks>
    public async Task RunPoolOnceAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();

        // Only the process that owns the durable lease may schedule. A passive instance still
        // serves the web UI and API but must not claim, stop a loop, keep a loop alive or schedule a
        // review. The lease timer wakes this worker when ownership changes.
        if (lease is not null && HaltForPassiveLease())
        {
            return;
        }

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
        await PreparePoolPassAsync(cancellationToken);

        var coordinator = loop.Coordinator;
        var inFlight = new List<Pipeline>();
        var excluded = new HashSet<Guid>();
        var starts = 0;
        var mayStart = true;
        var last = LoopOutcome.Idle;
        var staffing = LoopOutcome.Idle;

        while (true)
        {
            if (mayStart)
            {
                var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
                    factory,
                    cancellationToken);
                var eligible = projectIds
                    .Where(projectId => !excluded.Contains(projectId))
                    .ToArray();

                // Read the roster again before each refill, scoped to the projects that are
                // actually scheduled in this pass. A hire, a resume or a pause changes the split
                // now, and an idle or paused project does not hold a share another project could
                // use.
                await RefreshRosterAsync(eligible, cancellationToken);

                var inFlightByProject = BuildBuilderCounts(inFlight);

                // A Running project with zero usable agents never receives a builder pipeline, so
                // its stop gates and unstaffed status would otherwise never run. The diagnostic is
                // a dry builder lane: it evaluates the deadline/budget/failure gates and the exact
                // no-work wait without claiming. It is rate-limited per project; the cached outcome
                // keeps the status visible between runs.
                staffing = Prefer(
                    staffing,
                    await RunStaffingDiagnosticsAsync(
                        eligible,
                        inFlightByProject,
                        cancellationToken));

                // The coordinator's lane width and the fair-share budget are the same number: the
                // usable agents of the projects still eligible in this pass, plus any lane held by a
                // project that left the eligible set. It is not every roster row: a stopped or
                // paused project's agents cannot execute another project's task.
                var builderBudget = ResolveSchedulingCapacity(eligible, inFlightByProject);
                coordinator.SetCapacity(builderBudget);

                // The fair-share budget releases the share of a project that returned no work to
                // the others in the same pass.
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
                var plannedBuilders = new List<Guid>();
                while (starts < wakeBudget)
                {
                    var buildersInFlight = inFlight.Count(pipeline => pipeline.IsBuilder) + plannedBuilders.Count;
                    if (buildersInFlight >= builderBudget)
                    {
                        break;
                    }

                    var projectedCounts = BuildBuilderCounts(inFlight);
                    foreach (var plannedProject in plannedBuilders)
                    {
                        projectedCounts[plannedProject] = projectedCounts.GetValueOrDefault(plannedProject) + 1;
                    }

                    var next = SupervisorFairShare.ChooseNext(
                        eligible,
                        projectedCounts,
                        builderBudget,
                        rotationOffset,
                        projectCapacities);
                    if (next is not { } projectId)
                    {
                        break;
                    }

                    starts++;
                    lastServed = projectId;
                    plannedBuilders.Add(projectId);
                }

                // Publish the planned in-flight counts before any new builder task starts. A task
                // can reach the executor while the scheduling loop is still on the stack; if the
                // plan were published afterwards, a status snapshot taken when the run started
                // could still report the previous allocation and drop the freshly started project.
                var plannedInFlight = BuildBuilderCounts(inFlight);
                foreach (var plannedProject in plannedBuilders)
                {
                    plannedInFlight[plannedProject] = plannedInFlight.GetValueOrDefault(plannedProject) + 1;
                }

                PublishSharePlan(
                    eligible,
                    plannedInFlight,
                    builderBudget,
                    rotationOffset,
                    projectCapacities);

                foreach (var plannedProject in plannedBuilders)
                {
                    AddPipeline(inFlight, new Pipeline(
                        RunProjectPipelineAsync(plannedProject, cancellationToken),
                        plannedProject,
                        IsBuilder: true));
                }

                // A pending review is a completed run whose builder slot has already been released.
                // It is normally admitted before a new scheduled review and is not subject to the
                // builder wake budget: the pass must not end with a due review still queued. The
                // extra pipeline is still not a builder and the loop still reserves the single
                // reviewer slot, so a duplicate tick is a no-op. The lane still rotates: when the
                // queued entry belongs to the project that reviewed last and another running
                // project has a due review, that project is served first. The pending entry stays
                // queued (never dropped) and is admitted on the next allocation, so one busy
                // project cannot own the only reviewer forever.
                if (!inFlight.Any(pipeline => !pipeline.IsBuilder) &&
                    !loop.Coordinator.ReviewInFlight)
                {
                    PendingReview? pending = null;
                    Guid? scheduledProjectId = null;

                    if (_pendingReviews.TryPeek(out var queued))
                    {
                        Guid? rotationDueProjectId = null;
                        if (starts < wakeBudget &&
                            queued.ProjectId == _lastReviewedProjectId)
                        {
                            rotationDueProjectId = await FindProjectWithDueReviewAsync(cancellationToken);
                        }

                        if (rotationDueProjectId is { } dueProjectId &&
                            dueProjectId != queued.ProjectId)
                        {
                            scheduledProjectId = dueProjectId;
                        }
                        else
                        {
                            pending = _pendingReviews.Dequeue();
                        }
                    }
                    else if (starts < wakeBudget)
                    {
                        scheduledProjectId = await FindProjectWithDueReviewAsync(cancellationToken);
                    }

                    if (pending is not null)
                    {
                        starts++;
                        _lastReviewedProjectId = pending.ProjectId;
                        AddPipeline(inFlight, new Pipeline(
                            RunPendingReviewPipelineAsync(pending, cancellationToken),
                            pending.ProjectId,
                            IsBuilder: false,
                            PendingReview: pending));
                    }
                    else if (scheduledProjectId is { } reviewProjectId)
                    {
                        starts++;
                        _lastReviewedProjectId = reviewProjectId;
                        AddPipeline(inFlight, new Pipeline(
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
            var wake = await WaitForCompletionOrCapacityChangeAsync(
                completion,
                inFlight,
                excluded,
                cancellationToken);
            if (wake != PoolWakeReason.None)
            {
                // The roster grew or new claimable work appeared while the pool was busy. Re-run
                // the allocation so the new slot is used in this pass instead of waiting for the
                // next wake. A proven claimable task also restarts the started-pipeline budget:
                // the burst bound exists to stop an empty queue spinning, and this pass is no
                // longer empty. The probe that produced it is rate-limited, so this cannot spin.
                mayStart = true;
                if (wake == PoolWakeReason.NewWork)
                {
                    starts = 0;
                }

                continue;
            }

            var completed = await completion;
            var finished = inFlight.Single(pipeline => pipeline.Task == completed);
            inFlight.Remove(finished);
            Interlocked.Decrement(ref _activePipelineCount);
            var outcome = await completed;
            last = outcome;

            // A builder that leaves a succeeded run in Review queues its reviewer now, after the
            // builder pipeline completed and released its slot. The exact claim and outcome are
            // retained so the reserved lane reviews the same task, run and worktree. A pending
            // review that could not take the lane (another tick held it) also goes back to the
            // queue; it is retried on the next allocation.
            if (outcome.Kind == LoopOutcomeKind.RanTask &&
                outcome.LifecycleResult?.Action == RunLifecycleAction.ReviewPending &&
                outcome.RunOutcome is { Succeeded: true } runOutcome &&
                outcome.Work?.Claim is { } claim)
            {
                _pendingReviews.Enqueue(new PendingReview(claim, runOutcome));
            }
            else if (finished.PendingReview is { } pending &&
                     outcome.Kind == LoopOutcomeKind.NoWork &&
                     outcome.Review is null)
            {
                _pendingReviews.Enqueue(pending);
            }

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

                case LoopOutcomeKind.NoWork when
                    inFlight.Any(pipeline => pipeline.IsBuilder && pipeline.ProjectId == finished.ProjectId):
                    // A long builder is still holding a slot. The freed slot may still find
                    // another ready task in the same project, so a NoWork from a sibling pipeline
                    // must not exclude the project for the rest of the pass. Without this, one
                    // long run can block every later claim in its project for its whole lifetime.
                    mayStart = true;
                    break;

                default:
                    // NoWork with no builder left, Idle (paused/stopped) and Stopped (QueueEmpty,
                    // budget, ...) all mean this project should not receive another builder slot
                    // in this pass. Its share is released to the other projects and the reviewer.
                    // The wait loop re-admits an excluded project when its loop is paused then
                    // resumed or when claimable work appears, so the exclusion cannot outlive the
                    // cause and leave a resumed project stuck as a draining row.
                    excluded.Add(finished.ProjectId);
                    mayStart = true;
                    break;
            }
        }

        // The state keeps every concurrent pipeline. Only the last one to finish may project the
        // final status, so a drained pool never shows a stale "running". A pipeline that failed
        // while another pipeline was still in flight could not project "error" at failure time, so
        // the pass-level flag owns the final projection here: a later success must not hide the
        // failure, and a later failure must not leave a stale "running".
        if (!coordinator.HasInFlight())
        {
            if (_passHadFailure)
            {
                state.SetStatus("error");
            }
            else
            {
                // A zero-capacity project only produced a diagnostic outcome, not a pipeline. Project
                // the most informative of the two so a waiting-for-role project is not hidden by an
                // idle pass (or by another project's generic no-work tick).
                state.SetStatus(StatusFor(Prefer(last, staffing)));
            }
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

    private static Dictionary<Guid, int> BuildBuilderCounts(IReadOnlyList<Pipeline> inFlight)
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
    /// <see cref="PoolWakeReason.CapacityChanged"/> when the roster grew before the pipeline
    /// finished and <see cref="PoolWakeReason.NewWork"/> when a bounded probe found claimable work
    /// in an eligible project while a builder slot is free. Either lets the caller refill in the
    /// same pass. The refresh runs on the injected clock, so a test advances time instead of
    /// sleeping. It does not consume <see cref="SupervisorSignal"/>: control actions stay for the
    /// host loop, which owns the wake.
    /// </summary>
    /// <remarks>
    /// A pass fills every free builder slot by starting a pipeline, but a pipeline that found no
    /// work returns and releases its slot while another pipeline still runs. Work that appears
    /// afterwards (a design brief approval, a dependency finishing or a direct submission) is not
    /// visible to the roster refresh, because capacity does not change. Without the probe the
    /// pass waits for an unrelated long run to finish before it can claim the new task. The probe
    /// calls the exact queue claim predicate, so a task held by a dependency, a work scope, a
    /// retry backoff, a missing agent or a full worker lane does not trigger a refill.
    /// </remarks>
    private async Task<PoolWakeReason> WaitForCompletionOrCapacityChangeAsync(
        Task completion,
        IReadOnlyList<Pipeline> inFlight,
        HashSet<Guid> excluded,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var nextNewWorkProbeAt = DateTimeOffset.MinValue;
        var excludedWhileNotRunning = new HashSet<Guid>();

        try
        {
            while (!completion.IsCompleted)
            {
                var delay = Task.Delay(CapacityRefreshInterval, time, linked.Token);
                Interlocked.Exchange(ref _waitingForPipelineCompletion, 1);
                var completed = await Task.WhenAny(completion, delay);
                if (completed == completion)
                {
                    linked.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(delay);
                    cancellationToken.ThrowIfCancellationRequested();
                    return PoolWakeReason.None;
                }

                await delay;
                cancellationToken.ThrowIfCancellationRequested();

                var previous = loop.Coordinator.Capacity;
                var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
                    factory,
                    cancellationToken);
                var running = projectIds.ToHashSet();

                // An exclusion from an earlier NoWork/Idle outcome is stale once its loop was paused
                // (or otherwise left the running set) and resumed while another pipeline stayed in
                // flight. Clear it so the resumed project re-enters the allocation instead of staying
                // stuck as an ineligible "draining" row until the unrelated run finishes.
                var exclusionCleared = false;
                foreach (var projectId in excluded.ToArray())
                {
                    if (!running.Contains(projectId))
                    {
                        excludedWhileNotRunning.Add(projectId);
                    }
                    else if (excludedWhileNotRunning.Remove(projectId))
                    {
                        excluded.Remove(projectId);
                        exclusionCleared = true;
                    }
                }

                var eligible = projectIds
                    .Where(projectId => !excluded.Contains(projectId))
                    .ToArray();
                await RefreshRosterAsync(eligible, cancellationToken);
                var inFlightByProject = BuildBuilderCounts(inFlight);
                var usable = ResolveSchedulingCapacity(eligible, inFlightByProject);
                if (usable != previous || exclusionCleared)
                {
                    return PoolWakeReason.CapacityChanged;
                }

                var now = time.GetUtcNow();
                if (now < nextNewWorkProbeAt)
                {
                    continue;
                }

                // Rate-limit the probe whether or not it finds work: the roster refresh above still
                // runs on its shorter interval.
                nextNewWorkProbeAt = now + NewWorkProbeInterval;
                var excludedRunning = projectIds
                    .Where(projectId => excluded.Contains(projectId))
                    .ToArray();
                var claimable = await FindNewlyClaimableProjectAsync(
                    eligible,
                    excludedRunning,
                    inFlight,
                    inFlightByProject,
                    usable,
                    cancellationToken);
                if (claimable is not { } claimableProject)
                {
                    continue;
                }

                // A stale exclusion from an earlier NoWork outcome must not hide newly claimable work
                // either. Drop it so the allocation on the next iteration includes the project and
                // enforces the same capacity and fair-share rules as every other project.
                excluded.Remove(claimableProject);

                logger.LogInformation(
                    "Supervisor {WorkerId} found newly claimable work while the pool was busy; re-allocating without waiting for the in-flight pipelines.",
                    options.Value.WorkerId);
                return PoolWakeReason.NewWork;
            }

            return PoolWakeReason.None;
        }
        finally
        {
            Interlocked.Exchange(ref _waitingForPipelineCompletion, 0);
        }
    }

    private void AddPipeline(List<Pipeline> inFlight, Pipeline pipeline)
    {
        Interlocked.Increment(ref _activePipelineCount);
        inFlight.Add(pipeline);
    }

    /// <summary>
    /// Probes the exact claim predicate of every eligible project while at least one builder slot is
    /// free, then probes projects excluded earlier in this pass for work that became claimable
    /// after a stale NoWork or pause outcome. Returns the project id that can be claimed now, or
    /// <see langword="null"/>. A probe failure is logged and treated as "no new work": a transient
    /// read must not end the pass or hide the in-flight pipelines.
    /// </summary>
    private async Task<Guid?> FindNewlyClaimableProjectAsync(
        IReadOnlyList<Guid> eligibleProjects,
        IReadOnlyList<Guid> excludedRunningProjects,
        IReadOnlyList<Pipeline> inFlight,
        IReadOnlyDictionary<Guid, int> inFlightByProject,
        int usable,
        CancellationToken cancellationToken)
    {
        if (queue is null)
        {
            return null;
        }

        try
        {
            if (eligibleProjects.Count > 0)
            {
                var buildersInFlight = inFlight.Count(pipeline => pipeline.IsBuilder);
                var hasFreeGlobalSlot = buildersInFlight < usable;

                // A global free slot that belongs to no eligible project cannot start anything: the
                // fair-share allocator honours each project's own usable agents, and an in-flight
                // run of a project outside the eligible set keeps only its own lane.
                var hasFreeEligibleSlot = !_hasProjectBreakdown ||
                    eligibleProjects.Any(projectId =>
                        ProjectCapacity(projectId) > inFlightByProject.GetValueOrDefault(projectId));

                if (hasFreeGlobalSlot && hasFreeEligibleSlot)
                {
                    foreach (var projectId in eligibleProjects)
                    {
                        if (await queue.HasClaimableWorkAsync(projectId, cancellationToken))
                        {
                            return projectId;
                        }
                    }
                }
            }

            // The queue predicate is the exact claim predicate and already includes role, agent
            // and worker-lane capacity. The allocator still enforces the pool width, project caps
            // and fairness after the exclusion is cleared, so one probe cannot start an
            // over-capacity or duplicate claim.
            foreach (var projectId in excludedRunningProjects)
            {
                if (await queue.HasClaimableWorkAsync(projectId, cancellationToken))
                {
                    return projectId;
                }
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
                "The supervisor pool could not probe the queue for newly claimable work; the in-flight pipelines continue and the probe retries on the next interval.");
        }

        return null;
    }

    /// <summary>
    /// The next running project with a review the policy can advance now, in review-lane rotation
    /// order. The scan starts at the project after the one whose review ran last and wraps, so a
    /// project with a continuous backlog cannot monopolize the single reviewer lane while another
    /// running project has completed work. A project that is no longer running is simply absent;
    /// the scan then starts at the oldest project. Used to decide which project owns the reserved
    /// reviewer pipeline; the review lane is independent of the builder slots, so a review cannot
    /// be blocked forever by builders from another project.
    /// </summary>
    private async Task<Guid?> FindProjectWithDueReviewAsync(CancellationToken cancellationToken)
    {
        var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
            factory,
            cancellationToken);
        if (projectIds.Count == 0)
        {
            return null;
        }

        var start = 0;
        if (_lastReviewedProjectId is { } lastReviewed)
        {
            for (var index = 0; index < projectIds.Count; index++)
            {
                if (projectIds[index] == lastReviewed)
                {
                    start = index + 1;
                    break;
                }
            }
        }

        for (var offset = 0; offset < projectIds.Count; offset++)
        {
            var projectId = projectIds[(start + offset) % projectIds.Count];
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
            if (!loop.Coordinator.HasInFlight())
            {
                state.SetStatus("error");
            }

            events.NotifyChanged();
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when this process is passive for scheduling. The lease
    /// projection is published to the status first, and the passive status is written only when no
    /// pipeline is still draining, so a leader that just lost the lease does not hide its active
    /// work. A passive poll does not notify listeners when the status is already passive.
    /// </summary>
    private bool HaltForPassiveLease()
    {
        if (lease is null)
        {
            return false;
        }

        var snapshot = lease.Snapshot();
        state.SetLease(snapshot);
        if (snapshot.IsOwner)
        {
            return false;
        }

        var before = state.Snapshot().Status;
        if (!loop.Coordinator.HasInFlight())
        {
            state.SetStatus("passive");
        }

        if (!string.Equals(before, state.Snapshot().Status, StringComparison.Ordinal))
        {
            events.NotifyChanged();
        }

        return true;
    }

    /// <summary>
    /// Projects the live lease to the status without changing scheduling. The board reads owner and
    /// expiry through the same <see cref="SupervisorSnapshot"/> as the rest of the worker state.
    /// </summary>
    private void PublishLease()
    {
        if (lease is not null)
        {
            state.SetLease(lease.Snapshot());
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

        if (!loop.Coordinator.HasInFlight())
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
        // A passive instance does not recover leases, reconcile agents or restart queue-empty loops.
        // It tries once on startup in case no other instance is running; the hosted lease timer owns
        // the periodic retry.
        if (lease is not null)
        {
            if (!lease.IsOwner)
            {
                await lease.TryAcquireAsync(stoppingToken);
            }

            var snapshot = lease.Snapshot();
            state.SetLease(snapshot);
            if (!snapshot.IsOwner)
            {
                if (!loop.Coordinator.HasInFlight())
                {
                    state.SetStatus("passive");
                }

                events.NotifyChanged();
                logger.LogInformation(
                    "Supervisor {WorkerId} is passive; the scheduler lease is held by {OwnerId}.",
                    options.Value.WorkerId,
                    snapshot.OwnerId);
                return;
            }
        }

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
    /// Runs one startup lease-recovery attempt, then sweeps the attempt budget. Recovery can turn an
    /// expired lease into an infrastructure requeue (which gives the agent attempt back) or into an
    /// infrastructure block; the watchdog then applies the separate agent-budget invariant to every
    /// remaining Ready or stale Running row. Neither failure stops the worker; the hosted
    /// <see cref="SupervisorRecoveryTimer"/> retries the pair on its next interval.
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

        // A one-shot tick is also a wake: a passive instance tries once before returning so a direct
        // host tick can acquire an unowned lease. The periodic retry belongs to the hosted lease
        // service.
        if (lease is not null)
        {
            if (!lease.IsOwner)
            {
                await lease.TryAcquireAsync(cancellationToken);
            }

            if (HaltForPassiveLease())
            {
                return LoopOutcome.Idle;
            }
        }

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
        if (!loop.Coordinator.HasInFlight())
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
    /// Reads the persisted roster for the projects scheduled in this pass. A read failure keeps the
    /// last known breakdown instead of shrinking or inventing capacity. The provider reports every
    /// non-archived project, including one with zero usable agents, so the worker can tell "this
    /// project has no agents" from "the capacity source has no per-project evidence"; a project
    /// outside the scheduled set is reported with no usable slots.
    /// </summary>
    private async Task RefreshRosterAsync(
        IReadOnlyCollection<Guid> scheduledProjectIds,
        CancellationToken cancellationToken)
    {
        if (capacity is null)
        {
            return;
        }

        try
        {
            var projectCapacities = await capacity.GetProjectCapacitiesAsync(
                scheduledProjectIds,
                cancellationToken);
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
    /// Runs the bounded dry builder lane for every eligible project whose roster allocation is
    /// zero and that holds no builder pipeline. A project with agents uses its normal builder
    /// pipeline, which evaluates the gates and reports its own wait, so it is skipped here. The
    /// first diagnostic after a project loses its last agent (or first becomes eligible) runs
    /// immediately; later passes inside <see cref="StaffingDiagnosticInterval"/> reuse the last
    /// outcome, which keeps the waiting-for-role status stable without a stop-gate query per poll.
    /// A project that gains an agent removes both entries so the next pass uses the real builder
    /// path at once.
    /// </summary>
    private async Task<LoopOutcome> RunStaffingDiagnosticsAsync(
        IReadOnlyList<Guid> eligibleProjects,
        IReadOnlyDictionary<Guid, int> inFlightByProject,
        CancellationToken cancellationToken)
    {
        var outcome = LoopOutcome.Idle;
        if (!_hasProjectBreakdown)
        {
            return outcome;
        }

        var eligible = eligibleProjects.ToHashSet();
        foreach (var projectId in _staffingOutcomes.Keys.Where(id => !eligible.Contains(id)).ToArray())
        {
            _staffingOutcomes.Remove(projectId);
            _staffingDiagnosticAt.Remove(projectId);
        }

        var now = time.GetUtcNow();
        foreach (var projectId in eligibleProjects)
        {
            if (ProjectCapacity(projectId) > 0 ||
                inFlightByProject.GetValueOrDefault(projectId) > 0)
            {
                // The normal builder pipeline owns this project's gates and wait reporting.
                _staffingOutcomes.Remove(projectId);
                _staffingDiagnosticAt.Remove(projectId);
                continue;
            }

            if (_staffingDiagnosticAt.TryGetValue(projectId, out var lastAt) &&
                now - lastAt < StaffingDiagnosticInterval)
            {
                if (_staffingOutcomes.TryGetValue(projectId, out var cached))
                {
                    outcome = Prefer(outcome, cached);
                }

                continue;
            }

            _staffingDiagnosticAt[projectId] = now;

            try
            {
                var next = await loop.ExecuteStaffingDiagnosticAsync(
                    projectId,
                    cancellationToken);
                _staffingOutcomes[projectId] = next;
                outcome = Prefer(outcome, next);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One project's diagnostic must not stop the other projects' builders. The next
                // pass retries; the status shows the error instead of pretending the project idled.
                _passHadFailure = true;
                logger.LogError(
                    ex,
                    "The unstaffed diagnostic for project {ProjectId} failed; the pool keeps the other projects and retries on the next poll or signal.",
                    projectId);
                if (!loop.Coordinator.HasInFlight())
                {
                    state.SetStatus("error");
                }

                events.NotifyChanged();
            }
        }

        return outcome;
    }

    /// <summary>
    /// Usable builder lanes for the projects the supervisor is scheduling in this pass, plus a lane
    /// still held by a run whose project just stopped, paused or was excluded for this pass. A
    /// project outside the scheduled set contributes only its in-flight lanes: its unused share is
    /// released to the projects that are still eligible, so a paused or stopped project can never
    /// hold a slot another project could use.
    /// </summary>
    private int ResolveSchedulingCapacity(
        IReadOnlyList<Guid> scheduledProjectIds,
        IReadOnlyDictionary<Guid, int> inFlightByProject)
    {
        if (!_hasProjectBreakdown)
        {
            return _rosterTotal;
        }

        var scheduled = scheduledProjectIds.ToHashSet();
        var total = scheduledProjectIds.Sum(projectId => ProjectCapacity(projectId));
        foreach (var (projectId, count) in inFlightByProject)
        {
            if (!scheduled.Contains(projectId))
            {
                total += Math.Max(0, count);
            }
        }

        return total;
    }

    private int ProjectCapacity(Guid projectId) =>
        Math.Max(0, _projectCapacities.GetValueOrDefault(projectId));

    private Task<LoopOutcome> RunProjectPipelineAsync(
        Guid projectId,
        CancellationToken cancellationToken) =>
        RunPipelineAsync(
            () => loop.ExecuteBuilderOnceAsync(projectId, cancellationToken),
            projectId,
            cancellationToken);

    /// <summary>
    /// Runs the reserved reviewer pipeline for a due review already visible in durable state (crash
    /// recovery, a reviewer retry, or a review that existed when the pass started). It is review
    /// lane only: it never claims builder work, and the separate pipeline keeps a review from
    /// starving behind a full builder pool. The loop's reviewer reservation prevents a second
    /// concurrent review.
    /// </summary>
    private Task<LoopOutcome> RunReviewPipelineAsync(
        Guid projectId,
        CancellationToken cancellationToken) =>
        RunPipelineAsync(
            () => loop.ExecuteReviewOnceAsync(projectId, cancellationToken),
            projectId,
            cancellationToken);

    /// <summary>
    /// Runs the reviewer for a completed builder run queued by the pool. The builder slot is
    /// already free; the exact claim and run outcome are passed through so the reviewer sees the
    /// same task, run and retained worktree.
    /// </summary>
    private Task<LoopOutcome> RunPendingReviewPipelineAsync(
        PendingReview pending,
        CancellationToken cancellationToken) =>
        RunPipelineAsync(
            () => loop.ReviewPendingRunAsync(pending.Claim, pending.RunOutcome, cancellationToken),
            pending.ProjectId,
            cancellationToken);

    private async Task<LoopOutcome> RunPipelineAsync(
        Func<Task<LoopOutcome>> pipeline,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        state.Tick();

        try
        {
            return await pipeline();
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
            if (!loop.Coordinator.HasInFlight())
            {
                state.SetStatus("error");
            }

            events.NotifyChanged();
            return LoopOutcome.Idle;
        }
    }

    /// <summary>
    /// Projects one loop outcome into the status shown on the board. A review-only wait keeps the
    /// loop Running for the reviewer lane or a human decision, so it is not a retry backoff and
    /// must not inherit the generic <see cref="LoopOutcome.NoWorkDetail"/> label. Internal so the
    /// status tests can assert the exact projection for every wait kind.
    /// </summary>
    internal static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.RoleStaffing => "waiting for role",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.WorkerCapacity => "waiting for worker lane",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.Review => "waiting for review",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.Budget => "waiting for budget",
        LoopOutcomeKind.NoWork when outcome.NoWorkDetail is not null => "waiting for retry",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };

    /// <summary>
    /// One completed builder run whose reviewer has not taken the reserved lane yet. The exact
    /// claim and run outcome are retained so the reviewer works on the same task, run and worktree
    /// after the builder pipeline released its slot. The queue is process state; after a restart
    /// the durable Review task and Succeeded run remain the source of truth and the review lane
    /// recovers them through <see cref="FindProjectWithDueReviewAsync"/>.
    /// </summary>
    private sealed record PendingReview(TaskClaim Claim, RunOutcome RunOutcome)
    {
        public Guid ProjectId => Claim.ProjectId;
    }

    /// <summary>Why a busy pool aborts its wait and re-runs the allocation.</summary>
    private enum PoolWakeReason
    {
        /// <summary>The pipeline finished normally; the caller handles the exact completion.</summary>
        None,

        /// <summary>The roster grew, so a slot that did not exist is now usable.</summary>
        CapacityChanged,

        /// <summary>An eligible project now has claimable work and a builder slot is free.</summary>
        NewWork
    }

    /// <summary>
    /// One in-flight supervisor pipeline bound to a project. The builder flag keeps the reserved
    /// reviewer pipeline out of the builder-slot count so a finished builder is refilled while a
    /// review is still running. <see cref="PendingReview"/> is set only on a pending-review
    /// pipeline and lets a busy single-reviewer lane put the entry back without losing it.
    /// </summary>
    private sealed record Pipeline(
        Task<LoopOutcome> Task,
        Guid ProjectId,
        bool IsBuilder,
        PendingReview? PendingReview = null);
}
