using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// One deterministic supervisor tick. The loop reads durable state, evaluates the stop gates, asks
/// the work source for one claim, executes it through the run executor and applies the lifecycle;
/// it never asks a model to keep going and never makes an external call of its own.
/// </summary>
/// <remarks>
/// <para>
/// The work source is the only seam that can produce work. The production registration is
/// <see cref="QueueWorkSource"/>, which claims one ready task through the durable queue; a test or
/// host-only setup can replace it with <see cref="EmptyWorkSource"/>. A claimed item without a
/// <see cref="WorkItem.Claim"/> is a contract violation: the loop logs it and claims nothing,
/// because the executor and lifecycle must run against the exact durable attempt.
/// </para>
/// <para>
/// The builder pipeline is <see cref="IRunExecutor.ExecuteAsync"/> followed by
/// <see cref="IRunLifecycle.ApplyAsync"/>. The executor persists the run, the
/// <see cref="WorkItemStatus.Running"/> -> <see cref="WorkItemStatus.Review"/> success transition
/// and the live <see cref="AgentState.Working"/> start state; the lifecycle applies the temporary
/// M2 review completion, retry, blocking and the terminal agent state and cost. The builder lane
/// never starts the reviewer: a succeeded run is left in Review and the reviewer runs in a separate
/// reserved review lane (<see cref="ReviewPendingRunAsync"/> or
/// <see cref="ExecuteReviewOnceAsync"/>), so a multi-minute review cannot hold a builder slot.
/// The loop only reports the resulting value.
/// </para>
/// <para>
/// Before asking for work, a Running loop evaluates three stop gates in order: the
/// <see cref="ProjectLoop.DeadlineAt"/> wall clock, the project and daily budgets, and the last
/// <see cref="SupervisorOptions.MaxConsecutiveFailures"/> terminal runs that started at or after
/// <see cref="ProjectLoop.StartedAt"/>. The first exhausted gate wins and is persisted once through
/// <see cref="ProjectLoopStore.TryStopAsync"/> with the supervisor actor and a human-readable
/// detail. The budget gate also counts the live <see cref="BudgetReservation"/> rows of in-flight
/// builder runs, and a builder claim takes its own reservation before the work source is asked for
/// work, so concurrent claims cannot all pass the same terminal-spend snapshot.
/// </para>
/// <para>
/// A queue with only tasks held back by a retry backoff is not empty. When the work source returns
/// nothing and no run is active, the loop asks <see cref="ITaskQueue.GetNextReadyAtAsync"/>: a
/// future <see cref="TaskItem.AvailableAt"/> returns <see cref="LoopOutcome.NoWork"/> and leaves
/// the loop Running, while no Ready row at all is the real queue-empty stop. A Ready row that is
/// already due but was not claimed means another claimant or a race, which is also
/// <see cref="LoopOutcome.NoWork"/>, not a stop. A Ready row held back by an unfinished dependency
/// or an earlier same-scope task is named through <see cref="ITaskQueue.CountDeferredReadyAsync"/>
/// and also keeps the loop Running.
/// </para>
/// <para>
/// All time comes from <see cref="TimeProvider"/>, so tests drive the loop with a manual clock.
/// </para>
/// </remarks>
public sealed class SupervisorLoop(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    ITaskQueue queue,
    IWorkSource workSource,
    IRunExecutor executor,
    IRunLifecycle lifecycle,
    IReviewGate reviewGate,
    SupervisorState state,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorLoop> logger,
    SupervisorRunCoordinator? coordinator = null,
    MaintenanceGate? maintenanceGate = null,
    BudgetReservationStore? budgets = null,
    SupervisorLeaseService? lease = null)
{
    /// <summary>
    /// The shared claim/in-flight coordinator. The worker starts several
    /// <see cref="ExecuteOnceAsync"/> pipelines through this instance; a direct loop call without
    /// DI still gets a usable coordinator with the conservative one-slot default until the worker
    /// applies the roster capacity.
    /// </summary>
    public SupervisorRunCoordinator Coordinator { get; } =
        coordinator ?? new SupervisorRunCoordinator(state);

    /// <summary>
    /// The durable reservation ledger behind the project/daily budget gate. A builder claim takes
    /// a reservation before the work source is asked for work, and the lifecycle releases it when
    /// the terminal cost is persisted.
    /// </summary>
    private readonly BudgetReservationStore _budgets =
        budgets ?? new BudgetReservationStore(factory, options, time);
    /// <summary>Run statuses that have ended; only these count for budgets and failure streaks.</summary>
    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    /// <summary>Terminal run statuses that break a success streak.</summary>
    private static readonly RunStatus[] FailedRunStatuses =
    [
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    /// <summary>
    /// Runs one tick of the project loop and returns what happened. The method is safe to call
    /// repeatedly: a paused or stopped loop stays untouched, and stopping an already stopped loop
    /// changes nothing.
    /// </summary>
    public async Task<LoopOutcome> ExecuteOnceAsync(CancellationToken cancellationToken = default)
    {
        var projectId = await FindProjectIdAsync(cancellationToken);
        if (projectId is null)
        {
            logger.LogDebug("No project exists yet; the supervisor has nothing to run.");
            return LoopOutcome.Idle;
        }

        return await ExecuteOnceAsync(projectId.Value, cancellationToken);
    }

    /// <summary>
    /// Runs one direct host tick for an explicitly selected project: the builder lane first, then
    /// the reserved review lane when the builder left a succeeded run in
    /// <see cref="WorkItemStatus.Review"/>. The result carries the reviewer result, as the old
    /// single-call tick did.
    /// </summary>
    /// <remarks>
    /// The worker pool never calls this combined path for a builder pipeline. It runs
    /// <see cref="ExecuteBuilderOnceAsync"/> and the reviewer as separate pipelines, so a blocking
    /// review can never hold a builder slot. This overload exists for a direct one-shot host tick
    /// and for tests that drive the whole claim -> run -> review path in one call.
    /// </remarks>
    public async Task<LoopOutcome> ExecuteOnceAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var builder = await ExecuteBuilderOnceAsync(projectId, cancellationToken);

        if (builder.Kind == LoopOutcomeKind.RanTask &&
            builder.LifecycleResult?.Action == RunLifecycleAction.ReviewPending &&
            builder.RunOutcome is { Succeeded: true } runOutcome &&
            builder.Work?.Claim is { } claim)
        {
            // The builder pipeline has already completed and released its in-flight registration.
            // The exact claim and run outcome are handed to the review lane, so the reviewer sees
            // the same task, run and retained worktree.
            var review = await ReviewPendingRunAsync(claim, runOutcome, cancellationToken);
            return builder.WithReview(review.Review ?? ReviewGateResult.Skipped);
        }

        if (builder.Kind == LoopOutcomeKind.NoWork && builder.WaitKind == LoopWaitKind.Review)
        {
            // The builder lane found no claimable work and refused to stop because a review is due.
            // A direct tick still advances that review, exactly as the old single-call tick did.
            var review = await ExecuteReviewOnceAsync(projectId, cancellationToken);
            if (review.Review is not null)
            {
                return review;
            }
        }

        return builder;
    }

    /// <summary>
    /// Runs only the builder lane: stop gates, one claim, the executor and the lifecycle. It never
    /// starts a reviewer. A succeeded run is left in <see cref="WorkItemStatus.Review"/> for the
    /// caller's reserved review lane (<see cref="ReviewPendingRunAsync"/>); a builder tick with no
    /// claimable work never writes a QueueEmpty stop while a due review exists.
    /// </summary>
    public Task<LoopOutcome> ExecuteBuilderOnceAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        ExecuteLaneAsync(projectId, builderLane: true, cancellationToken);

    /// <summary>
    /// Runs the builder lane as a diagnostic only: it evaluates the durable stop gates and projects
    /// the exact no-work wait (for example a role with no agent) without asking the work source for
    /// a claim and without starting an executor, lifecycle or reviewer. The pool uses it for a
    /// Running project that the roster allocation gave zero builder slots, so the loop deadline is
    /// still enforced and an unstaffed project is visible instead of silently idle. A zero-capacity
    /// project cannot start a builder, so this must never be called for a project with usable
    /// agents on a normal path.
    /// </summary>
    public Task<LoopOutcome> ExecuteStaffingDiagnosticAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        ExecuteLaneAsync(projectId, builderLane: true, cancellationToken, claimWork: false);

    /// <summary>
    /// Runs only the review lane: stop gates and one due review, without claiming builder work. The
    /// worker uses this for crash recovery and for reviews that were already in Review when the
    /// pass started. A missing or backed-off review returns <see cref="LoopOutcome.NoWork"/> and
    /// never stops the project.
    /// </summary>
    public Task<LoopOutcome> ExecuteReviewOnceAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        ExecuteLaneAsync(projectId, builderLane: false, cancellationToken);

    /// <summary>
    /// Runs the reviewer for a completed builder run in the reserved reviewer lane. The builder
    /// pipeline has already released its slot; this method only reserves the single reviewer slot
    /// and calls the gate with the exact claim and run outcome the executor produced. When another
    /// review already holds the lane, no session starts and the caller keeps the run queued.
    /// </summary>
    public async Task<LoopOutcome> ReviewPendingRunAsync(
        TaskClaim claim,
        RunOutcome runOutcome,
        CancellationToken cancellationToken = default)
    {
        if (lease is { IsOwner: false })
        {
            logger.LogDebug(
                "This app instance is passive; the queued reviewer for run {RunId} was not started.",
                runOutcome.RunId);
            return LoopOutcome.WaitingForReview(
                "This app instance is passive; the review waits for the active supervisor.");
        }

        // The pending reviewer may run after another lane already moved the task: a human cancel,
        // an automatic retry or a lease recovery. The durable Review row is the source of truth;
        // do not start a reviewer session for a task that has left Review. A missing row falls
        // through to the gate, which re-loads the run and task before starting a session.
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var status = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.Id == claim.TaskId)
                .Select(task => (WorkItemStatus?)task.Status)
                .SingleOrDefaultAsync(cancellationToken);

            if (status is { } current && current != WorkItemStatus.Review)
            {
                logger.LogInformation(
                    "Queued reviewer for run {RunId} task {TaskId} was skipped because the task is {Status}, not Review.",
                    runOutcome.RunId,
                    claim.TaskId,
                    current);
                return LoopOutcome.Reviewed(
                    ReviewGateResult.Skipped,
                    "The task left Review; no reviewer was started.");
            }
        }

        // S9/S7 integration: the review lane must not start a session after the builder already
        // exhausted a budget. Re-read the project/daily and task gates before reserving the lane.
        var projectBudget = await ReadProjectBudgetGateAsync(
            claim.ProjectId,
            time.GetUtcNow(),
            cancellationToken);
        if (projectBudget.TerminalDecision.Exhausted)
        {
            logger.LogWarning(
                "Run {RunId} task {TaskId} is ready for review, but the project budget is exhausted; the reviewer was not started: {Detail}",
                runOutcome.RunId,
                claim.TaskId,
                projectBudget.TerminalDecision.Detail);
            return await StopAsync(
                claim.ProjectId,
                new StopDecision(LoopStopReason.BudgetExhausted, projectBudget.TerminalDecision.Detail),
                time.GetUtcNow(),
                cancellationToken);
        }

        if (projectBudget.Decision.Exhausted)
        {
            // The headroom is reserved for in-flight builder runs. That is temporary; keep the
            // completed run in Review and retry the reviewer after those runs settle.
            logger.LogInformation(
                "Run {RunId} task {TaskId} is ready for review, but the budget headroom is reserved by in-flight builder runs; the reviewer waits: {Detail}",
                runOutcome.RunId,
                claim.TaskId,
                projectBudget.Decision.Detail);
            return LoopOutcome.WaitingForReview(projectBudget.Decision.Detail);
        }

        var taskBudget = await EvaluateTaskBudgetAsync(claim.TaskId, cancellationToken);
        if (taskBudget.Exhausted)
        {
            logger.LogWarning(
                "Run {RunId} task {TaskId} is ready for review, but the task budget is exhausted; the reviewer was not started: {Detail}",
                runOutcome.RunId,
                claim.TaskId,
                taskBudget.Detail);
            await BlockReviewTaskForBudgetAsync(claim.TaskId, taskBudget, cancellationToken);
            return LoopOutcome.WaitingForReview(taskBudget.Detail);
        }

        if (!Coordinator.TryBeginReview())
        {
            logger.LogInformation(
                "The reviewer lane is busy; run {RunId} task {TaskId} stays queued for the review lane.",
                runOutcome.RunId,
                claim.TaskId);
            return LoopOutcome.WaitingForReview(
                "The reviewer lane is busy; the completed run stays in Review for the review scheduler.");
        }

        try
        {
            logger.LogInformation(
                "Reviewing completed run {RunId} task {TaskId} in the reserved review lane.",
                runOutcome.RunId,
                claim.TaskId);

            ReviewGateResult result;
            try
            {
                result = await reviewGate.ReviewAsync(runOutcome, claim, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A reviewer infrastructure failure must not invent an approval or take the pool
                // down. The task stays in Review and the typed error is visible in the log.
                logger.LogError(
                    ex,
                    "The reviewer gate for run {RunId} task {TaskId} threw; the task stays in Review without a new verdict.",
                    runOutcome.RunId,
                    claim.TaskId);
                result = new ReviewGateResult(
                    ReviewGateOutcome.Error,
                    null,
                    null,
                    "ReviewGateException",
                    ex.GetType().Name + ": " + ex.Message,
                    null);
            }

            logger.LogInformation(
                "Reviewed completed run {RunId}: {Outcome} ({ErrorCode}).",
                runOutcome.RunId,
                result.Outcome,
                result.ErrorCode);

            return LoopOutcome.Reviewed(
                result,
                "The review gate advanced the task; polling again.");
        }
        finally
        {
            Coordinator.EndReview();
        }
    }

    /// <summary>
    /// The shared tick body for the two lanes. The claim gate still serialises the stop gates and
    /// the one claim; the executor, lifecycle and reviewer run outside it. The builder lane may
    /// claim one task and never reviews; the review lane may advance one due review and never
    /// claims builder work.
    /// </summary>
    private async Task<LoopOutcome> ExecuteLaneAsync(
        Guid projectId,
        bool builderLane,
        CancellationToken cancellationToken,
        bool claimWork = true)
    {
        // A passive app instance never schedules. The worker also checks this before its pool pass,
        // but a long pass that started as owner may lose the lease; this second check keeps a stale
        // pipeline from claiming, stopping or reviewing after the takeover.
        if (lease is { IsOwner: false })
        {
            logger.LogDebug(
                "This app instance is passive; project {ProjectId} will not claim or review work.",
                projectId);
            return LoopOutcome.Idle;
        }

        // A deployment drain closes this gate before it pauses the durable rows. Returning Idle
        // here is not a stop: the row stays Running and the next process resumes the loop.
        if (maintenanceGate?.ClaimsBlocked == true)
        {
            logger.LogDebug(
                "Deployment drain active; project {ProjectId} will not claim or review work.",
                projectId);
            return LoopOutcome.Idle;
        }

        // GetOrCreate also repairs a project that has no loop row: the insert is Stopped, so a
        // fresh project is idle until a human starts its loop.
        var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
        if (loop.Status is LoopStatus.Paused or LoopStatus.Stopped)
        {
            logger.LogDebug(
                "Project {ProjectId} loop is {Status}; the supervisor will not claim or review work.",
                projectId,
                loop.Status);
            return LoopOutcome.Idle;
        }

        // Read the clock once per tick so the gates, the backoff comparison and the stop row agree.
        var now = time.GetUtcNow();
        var workerId = options.Value.WorkerId;

        WorkItem? claimedWork = null;
        TaskClaim? claimed = null;
        SupervisorRunRegistration? registration = null;
        Run? reviewToAdvance = null;

        // Only the claim decision is serialised. The executor, lifecycle and review gate run after
        // the gate is released, so several claimed pipelines execute concurrently.
        await Coordinator.EnterClaimGateAsync(cancellationToken);
        try
        {
            // Re-read the row under the gate. Another concurrent tick may have stopped the loop or
            // a human may have paused it after the first read; a stale Running row must not claim.
            loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
            if (loop.Status is LoopStatus.Paused or LoopStatus.Stopped)
            {
                logger.LogDebug(
                    "Project {ProjectId} loop is {Status}; the supervisor will not claim or review work.",
                    projectId,
                    loop.Status);
                return LoopOutcome.Idle;
            }

            // The drain can start after this tick passed the first gate check. Re-check under the
            // claim gate so no claim is registered after the drain closed it.
            if (maintenanceGate?.ClaimsBlocked == true)
            {
                logger.LogDebug(
                    "Deployment drain became active; project {ProjectId} will not claim or review work.",
                    projectId);
                return LoopOutcome.Idle;
            }

            // The lease can expire while this tick waited on the claim gate. Re-check here, before
            // the stop gates and the claim, so the old owner cannot write a QueueEmpty stop or take
            // work the new owner is now allowed to claim.
            if (lease is { IsOwner: false })
            {
                logger.LogDebug(
                    "The supervisor lease was lost while project {ProjectId} waited on the claim gate; no claim or stop was written.",
                    projectId);
                return LoopOutcome.Idle;
            }

            // Stop gates run for a Running loop, before any work is claimed. A human who paused or
            // stopped the row is handled above; a gate stop is persisted exactly once below.
            var decision = await EvaluateStopConditionsAsync(
                projectId,
                loop,
                now,
                cancellationToken);

            if (decision is not null)
            {
                return await StopAsync(projectId, decision, now, cancellationToken);
            }

            if (!builderLane)
            {
                // A reviewer gets its own lane and must not starve behind a full builder pool or a
                // Ready queue. Reserve it under the claim gate, then advance it after the gate is
                // released so a multi-minute review never blocks claims. One reviewer at a time
                // keeps the worker's reserved lane honest.
                reviewToAdvance = await FindReviewToAdvanceAsync(projectId, cancellationToken);
                if (reviewToAdvance is not null && !Coordinator.TryBeginReview())
                {
                    // Another tick is already reviewing. This tick has nothing else to do.
                    reviewToAdvance = null;
                }

                if (reviewToAdvance is null)
                {
                    logger.LogDebug(
                        "No review is due for project {ProjectId}; the review lane has nothing to advance.",
                        projectId);
                    return LoopOutcome.NoWork;
                }
            }
            else
            {
                if (claimWork && Coordinator.ActiveCount() >= Coordinator.Capacity)
                {
                    logger.LogDebug(
                        "Project {ProjectId} asked for a claim while {ActiveCount} of {Capacity} supervisor pipelines are in flight across the pool; not claiming another.",
                        projectId,
                        Coordinator.ActiveCount(),
                        Coordinator.Capacity);
                    return LoopOutcome.NoWork;
                }

                // Take the budget reservation before asking for work. The project/daily gate above
                // only saw the spend that was already terminal; the reservation is what makes a
                // concurrent claim unable to pass the same gate with the same headroom.
                BudgetReservationTicket? budgetTicket = null;
                if (claimWork)
                {
                    var admission = await _budgets.TryReserveAsync(projectId, cancellationToken);
                    if (!admission.Acquired)
                    {
                        if (admission.TerminalExhausted)
                        {
                            // Terminal spend crossed the limit between the stop gate and this
                            // admission (another process persisted a run). This is the existing
                            // durable budget stop.
                            return await StopAsync(
                                projectId,
                                new StopDecision(LoopStopReason.BudgetExhausted, admission.Decision.Detail),
                                now,
                                cancellationToken);
                        }

                        // The headroom is committed to in-flight builder runs. That is temporary:
                        // wait for the reservations to settle instead of writing a budget stop that
                        // a human would have to clear even when the runs finish below the limit.
                        logger.LogDebug(
                            "Project {ProjectId} has no free budget headroom for another claim; {Detail}",
                            projectId,
                            admission.Decision.Detail);
                        return LoopOutcome.WaitingForBudget(admission.Decision.Detail);
                    }

                    budgetTicket = admission.Ticket;
                }

                // The work source is consulted even when a run is active: the durable invariant is at
                // most one active run per task (ux_runs_active_task), not per project, so a project may
                // execute several tasks at once. The in-flight count check below only decides between
                // "wait" and "stop" when nothing is claimable, and is not a claim gate. A diagnostic
                // lane never asks for work at all, so it cannot claim or consume a ready row.
                WorkItem? work;
                try
                {
                    work = claimWork
                        ? await workSource.TryGetNextAsync(projectId, workerId, cancellationToken)
                        : null;
                }
                catch
                {
                    await ReleaseBudgetTicketAsync(budgetTicket);
                    throw;
                }

                if (work is not null)
                {
                    if (work.ProjectId != projectId)
                    {
                        // A work source may never hand the loop a task from another project. Claiming
                        // it would run against the wrong repository; treating it as an empty queue
                        // would stop the loop for a reason that has nothing to do with the project.
                        // Do neither.
                        logger.LogError(
                            "Work source returned task {TaskId} for project {WorkProjectId}, but the loop is running project {ProjectId}; ignoring it.",
                            work.TaskId,
                            work.ProjectId,
                            projectId);
                        await ReleaseBudgetTicketAsync(budgetTicket);
                        return LoopOutcome.Idle;
                    }

                    if (work.Claim is not { } claim)
                    {
                        // The executor and lifecycle are guarded by the exact lease owner and attempt.
                        // An item without a claim cannot be executed safely, and inventing one would
                        // run an attempt the queue never granted.
                        logger.LogError(
                            "Work source returned task {TaskId} for project {ProjectId} without a claim; nothing was executed.",
                            work.TaskId,
                            work.ProjectId);
                        await ReleaseBudgetTicketAsync(budgetTicket);
                        return LoopOutcome.Idle;
                    }

                    if (budgetTicket is { } ticket &&
                        !await _budgets.AttachAsync(ticket, claim, cancellationToken))
                    {
                        // Without the reservation the run would spend budget that the gate did not
                        // account for. Do not start it; the claim itself will be recovered by its
                        // lease, exactly like any other interrupted claim.
                        logger.LogWarning(
                            "The budget reservation {ReservationId} for task {TaskId} attempt {Attempt} could not be bound; no run was started.",
                            ticket.Id,
                            claim.TaskId,
                            claim.Attempt);
                        await ReleaseBudgetTicketAsync(ticket);
                        return await StopAsync(
                            projectId,
                            new StopDecision(
                                LoopStopReason.BudgetExhausted,
                                "The budget reservation for the claimed task could not be persisted; no run was started."),
                            now,
                            cancellationToken);
                    }

                    // Ownership transferred to the run; the lifecycle releases it on every terminal
                    // outcome and lease recovery collects it after a crash.
                    budgetTicket = null;

                    claimedWork = work;
                    claimed = claim;

                    // Register before releasing the gate. This is the atomic point that prevents a
                    // concurrent no-work tick from writing a QueueEmpty stop while this pipeline runs.
                    // The registration is the exact claim: an older attempt of the same task that is
                    // still alive cannot be removed by this pipeline's completion, and vice versa.
                    registration = Coordinator.Register(claim);
                }
                else if (claimWork && Coordinator.ActiveCount(projectId) > 0)
                {
                    // The in-flight set is project-scoped: a pipeline running in another project is
                    // not this project's work and must not hold this project's QueueEmpty stop open.
                    // The work source returned nothing, so this tick holds no claim: return the
                    // budget it reserved and let the in-flight pipelines own theirs.
                    await ReleaseBudgetTicketAsync(budgetTicket);
                    logger.LogDebug(
                        "The queue is empty but a supervisor pipeline for project {ProjectId} is still in flight; polling again.",
                        projectId);
                    return LoopOutcome.NoWork;
                }
                else
                {
                    await ReleaseBudgetTicketAsync(budgetTicket);

                // A Ready row can also be unclaimable because its role has no agent at all. That
                // is not an empty queue and not a claim race: say which role must be hired so the
                // human can fix it instead of reading a misleading "another claimant" message.
                var unstaffed = await queue.GetUnstaffedReadyAsync(projectId, cancellationToken);
                if (unstaffed is { } waitingForRole)
                {
                    var roleDetail = waitingForRole.ReadyCount == 1
                        ? $"1 ready task needs a '{waitingForRole.Role}' agent, but the project roster has none. Hire one to open the role."
                        : $"{waitingForRole.ReadyCount} ready tasks need a '{waitingForRole.Role}' agent, but the project roster has none. Hire one to open the role.";
                    logger.LogDebug(
                        "Project {ProjectId} has unstaffed ready work for role {Role}; the loop stays running until an agent is hired.",
                        projectId,
                        waitingForRole.Role);
                    return LoopOutcome.WaitingForRole(roleDetail);
                }

                // A Ready task can also be waiting only because its worker already serves its
                // effective session capacity. Check this before the generic active-run wait: the
                // worker is normally full *because* other runs hold its slots, and a human must
                // see the precise "waiting for worker lane" reason, not only "a run is active".
                // The task stays Ready; no createSession is started behind a bounded lane.
                var capacityBlocked = await queue.GetWorkerCapacityBlockedReadyAsync(
                    projectId,
                    cancellationToken);
                if (capacityBlocked is { } fullWorker)
                {
                    var capacityDetail = fullWorker.ReadyCount == 1
                        ? $"1 ready task waits for the '{fullWorker.Worker}' worker lane; its effective session capacity of {fullWorker.EffectiveCapacity} is full."
                        : $"{fullWorker.ReadyCount} ready tasks wait for the '{fullWorker.Worker}' worker lane; its effective session capacity of {fullWorker.EffectiveCapacity} is full.";
                    logger.LogDebug(
                        "Project {ProjectId} has ready work waiting for the full worker lane {Worker} (capacity {Capacity}); the task stays Ready.",
                        projectId,
                        fullWorker.Worker,
                        fullWorker.EffectiveCapacity);
                    return LoopOutcome.WaitingForWorkerLane(capacityDetail);
                }

                if (await HasActiveRunAsync(projectId, cancellationToken))
                {
                    logger.LogDebug(
                        "The queue is empty but a run is still active for project {ProjectId}; polling again.",
                        projectId);
                    return LoopOutcome.NoWork;
                }

                // The claim source saw nothing. A Ready row only held back by AvailableAt is still
                // work: wait for the backoff instead of turning the retry into a queue-empty stop.
                var nextReadyAt = await queue.GetNextReadyAtAsync(projectId, cancellationToken);
                if (nextReadyAt is { } readyAt)
                {
                    if (readyAt > now)
                    {
                        var waitDetail = $"Waiting for retry backoff until {FormatUtc(readyAt)}.";
                        logger.LogDebug(
                            "Project {ProjectId} has a ready task waiting for its retry backoff until {AvailableAt}; polling again.",
                            projectId,
                            readyAt);
                        return LoopOutcome.WaitingForRetry(waitDetail);
                    }

                    // The row is due but was not claimed: another worker holds it or the claim
                    // raced this read. That is not an empty queue, so the loop keeps running.
                    logger.LogDebug(
                        "Project {ProjectId} has a ready task due at {AvailableAt}, but the work source returned nothing (another claimant or a race); polling again.",
                        projectId,
                        readyAt);
                    return LoopOutcome.NoWork;
                }

                // A Ready row held back by an unfinished dependency or by an earlier task in the
                // same work scope is real queued work, not an empty queue. The claim source cannot
                // return it and the next-ready read cannot see it (both use the claim predicate),
                // so naming the wait here keeps the loop Running instead of turning a dependency
                // into a QueueEmpty stop that keep-alive would churn on.
                var deferred = await queue.CountDeferredReadyAsync(projectId, cancellationToken);
                if (deferred > 0)
                {
                    var deferredDetail = deferred == 1
                        ? "1 ready task waits for an unfinished dependency or an earlier task in the same work scope."
                        : $"{deferred} ready tasks wait for an unfinished dependency or an earlier task in the same work scope.";
                    logger.LogDebug(
                        "Project {ProjectId} has {DeferredCount} ready task(s) waiting for a dependency or an earlier same-scope task; the loop stays running.",
                        projectId,
                        deferred);
                    return LoopOutcome.WaitingForDependency(deferredDetail);
                }

                // A review may already be in flight on another tick (the reviewer slot is taken),
                // backed off after an infrastructure failure, or waiting for the human. Either way
                // this is not an empty queue; the loop stays Running and the reserved review lane
                // is what advances it.
                if (await HasReviewTaskAsync(projectId, cancellationToken))
                {
                    logger.LogDebug(
                        "Project {ProjectId} has a task in Review; the loop stays Running for the review lane or the human decision.",
                        projectId);
                    return LoopOutcome.WaitingForReview(
                        "A review is due; the reserved review lane will advance it.");
                }

                // The project-scoped active count was checked under the claim gate above, so no
                // pipeline for this project can be registered between that check and this stop. A
                // QueueEmpty write is therefore never recorded while one of this project's
                // pipelines is in flight.
                var detail = $"No ready task and no active run (worker '{workerId}').";
                return await StopAsync(
                    projectId,
                    new StopDecision(LoopStopReason.QueueEmpty, detail),
                    now,
                    cancellationToken);
                }
            }
        }
        catch
        {
            // A failure after the reviewer slot was reserved must not leak it; the next tick could
            // otherwise never review again.
            if (reviewToAdvance is not null)
            {
                Coordinator.EndReview();
                reviewToAdvance = null;
            }

            throw;
        }
        finally
        {
            Coordinator.ExitClaimGate();
        }

        if (reviewToAdvance is not null)
        {
            return await AdvanceReviewAsync(projectId, reviewToAdvance, cancellationToken);
        }

        return await RunClaimedTaskAsync(
            claimedWork!,
            claimed!,
            registration!.Value,
            cancellationToken);
    }

    /// <summary>
    /// Advances one review outside the claim gate. The reviewer slot is released in a finally so a
    /// timeout, a malformed verdict or cancellation cannot block every later review.
    /// </summary>
    private async Task<LoopOutcome> AdvanceReviewAsync(
        Guid projectId,
        Run run,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Advancing the review gate for run {RunId} task {TaskId}.",
            run.Id,
            run.TaskId);

        try
        {
            // A review that starts after the builder already exhausted a budget burns money the
            // gate will refuse on the next tick. Re-read both gates before creating the session.
            var projectBudget = await ReadProjectBudgetGateAsync(
                projectId,
                time.GetUtcNow(),
                cancellationToken);
            if (projectBudget.TerminalDecision.Exhausted)
            {
                logger.LogWarning(
                    "Run {RunId} task {TaskId} is ready for review, but the project budget is exhausted; the reviewer was not started: {Detail}",
                    run.Id,
                    run.TaskId,
                    projectBudget.TerminalDecision.Detail);
                return await StopAsync(
                    projectId,
                    new StopDecision(LoopStopReason.BudgetExhausted, projectBudget.TerminalDecision.Detail),
                    time.GetUtcNow(),
                    cancellationToken);
            }

            if (projectBudget.Decision.Exhausted)
            {
                // The headroom is reserved for in-flight builder runs; retry this review later
                // instead of persisting a durable budget stop for a temporary condition.
                logger.LogInformation(
                    "Run {RunId} task {TaskId} is ready for review, but the budget headroom is reserved by in-flight builder runs; the reviewer waits: {Detail}",
                    run.Id,
                    run.TaskId,
                    projectBudget.Decision.Detail);
                return LoopOutcome.WaitingForReview(projectBudget.Decision.Detail);
            }

            var taskBudget = await EvaluateTaskBudgetAsync(run.TaskId, cancellationToken);
            if (taskBudget.Exhausted)
            {
                logger.LogWarning(
                    "Run {RunId} task {TaskId} is ready for review, but the task budget is exhausted; the reviewer was not started: {Detail}",
                    run.Id,
                    run.TaskId,
                    taskBudget.Detail);
                await BlockReviewTaskForBudgetAsync(run.TaskId, taskBudget, cancellationToken);
                return LoopOutcome.WaitingForReview(taskBudget.Detail);
            }

            var result = await reviewGate.ReviewAsync(
                RunOutcome.FromRun(run),
                run.TaskId,
                cancellationToken);
            logger.LogInformation(
                "Advanced the review gate for run {RunId}: {Outcome} ({ErrorCode}).",
                run.Id,
                result.Outcome,
                result.ErrorCode);
            return LoopOutcome.Reviewed(
                result,
                "The review gate advanced the task; polling again.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "The review advance for run {RunId} task {TaskId} failed; the next tick will retry.",
                run.Id,
                run.TaskId);
            return LoopOutcome.WaitingForReview(
                "The review gate failed; the next tick will retry.");
        }
        finally
        {
            Coordinator.EndReview();
        }
    }

    /// <summary>
    /// Evaluates the stop gates in their fixed order: wall-clock deadline, project/daily budget,
    /// then consecutive terminal failures. The first exhausted gate wins; a null result means the
    /// loop may claim work.
    /// </summary>
    /// <remarks>
    /// The budget and failure queries join runs through <c>TaskItems.ProjectId</c> and only count
    /// terminal runs. <see cref="AgentInstance.CostToday"/> is deliberately not the source of
    /// truth: it is a cache without a daily rollover. The budget math itself is the pure decimal
    /// <see cref="LoopBudgetCalculator"/>. The failure streak is scoped to
    /// <see cref="ProjectLoop.StartedAt"/> so a human Start can retry after a
    /// <see cref="LoopStopReason.RepeatedFailure"/> stop; a null start marker keeps the historical
    /// unscoped behaviour. A non-positive <see cref="SupervisorOptions.MaxConsecutiveFailures"/>
    /// disables the gate instead of stopping on an empty streak.
    /// </remarks>
    private async Task<StopDecision?> EvaluateStopConditionsAsync(
        Guid projectId,
        ProjectLoop loop,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (loop.DeadlineAt is { } deadline && now >= deadline)
        {
            var detail = $"The loop deadline of {FormatUtc(deadline)} was reached at {FormatUtc(now)}.";
            logger.LogDebug(
                "Stop gate reached for project {ProjectId}: deadline {Deadline}.",
                projectId,
                deadline);
            return new StopDecision(LoopStopReason.Deadline, detail);
        }

        var budgetGate = await ReadProjectBudgetGateAsync(projectId, now, cancellationToken);
        if (budgetGate.TerminalDecision.Exhausted)
        {
            logger.LogDebug(
                "Stop gate reached for project {ProjectId}: {Gate} budget exhausted ({Spent} of {Limit}).",
                projectId,
                budgetGate.TerminalDecision.Gate,
                budgetGate.TerminalDecision.SpentUsd,
                budgetGate.TerminalDecision.LimitUsd);
            return new StopDecision(LoopStopReason.BudgetExhausted, budgetGate.TerminalDecision.Detail);
        }

        if (budgetGate.Decision.Exhausted)
        {
            // The claim admission below reports this as a wait, not a stop. Log it once here so a
            // fully reserved project is distinguishable from an empty queue.
            logger.LogDebug(
                "Project {ProjectId} has no claim headroom left: {Detail}",
                projectId,
                budgetGate.Decision.Detail);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var maxFailures = options.Value.MaxConsecutiveFailures;
        var recentCount = 0;
        var recentFailureCount = 0;

        // Options validation rejects a non-positive value, but a direct Options.Create (tests,
        // host-only wiring) can bypass it. A zero Take would otherwise make the empty streak look
        // like "all failures" and stop immediately, so disable the gate with a warning instead.
        if (maxFailures <= 0)
        {
            logger.LogWarning(
                "Supervisor:MaxConsecutiveFailures is {MaxConsecutiveFailures}; the repeated-failure gate is disabled for project {ProjectId}.",
                maxFailures,
                projectId);
        }
        else
        {
            // A human Start resets the streak by moving StartedAt forward; only runs that started at
            // or after that marker belong to the current loop. Without a marker (legacy or hand-seeded
            // rows) the whole terminal history is considered, which preserves the pre-M2.12b
            // behaviour and can always be reset with Stop then Start.
            var recentRuns = db.Runs
                .AsNoTracking()
                .Where(run => run.Task.ProjectId == projectId
                    && TerminalRunStatuses.Contains(run.Status));

            // Infrastructure failures are retried on their own task budget and must not stop the
            // project loop as a repeated agent failure. The classification lives in
            // RunFailureClassifier so the lifecycle, queue recovery, platform maintenance and this
            // streak cannot drift; lease expiry/loss, worktree repair failures, verify timeouts,
            // and legacy VerifyFailed rows naming a locked worktree DLL (MSB3026/MSB3027) are
            // infrastructure even though the persisted reason is not always Infrastructure.
            // A genuine agent/verify failure still counts; the task itself blocks after
            // Supervisor:MaxInfrastructureFailures.
            var infrastructureReasons = RunFailureClassifier.InfrastructureReasonNames.ToArray();
            var verifyFailedName = nameof(RunFailureReason.VerifyFailed);
            recentRuns = recentRuns.Where(run =>
                run.FailureReason == null ||
                !(infrastructureReasons.Contains(run.FailureReason) ||
                  (run.FailureReason == verifyFailedName &&
                   run.Feedback != null &&
                   (run.Feedback.Contains(VerifyFailureClassifier.Msb3026Marker) ||
                    run.Feedback.Contains(VerifyFailureClassifier.Msb3027Marker)))));

            if (loop.StartedAt is { } startedAt)
            {
                recentRuns = recentRuns.Where(run => run.StartedAt >= startedAt);
            }

            var recentStatuses = await recentRuns
                .OrderByDescending(run => run.EndedAt ?? run.StartedAt)
                .ThenByDescending(run => run.Id)
                .Take(maxFailures)
                .Select(run => run.Status)
                .ToListAsync(cancellationToken);

            recentCount = recentStatuses.Count;
            recentFailureCount = recentStatuses.Count(status => FailedRunStatuses.Contains(status));

            if (recentStatuses.Count >= maxFailures
                && recentStatuses.All(status => FailedRunStatuses.Contains(status)))
            {
                var detail = $"The last {maxFailures} terminal runs for the project all failed.";
                logger.LogDebug(
                    "Stop gate reached for project {ProjectId}: the last {FailureCount} terminal runs all failed.",
                    projectId,
                    maxFailures);
                return new StopDecision(LoopStopReason.RepeatedFailure, detail);
            }
        }

        var noProgress = await EvaluateNoProgressAsync(projectId, loop, now, db, cancellationToken);
        if (noProgress is not null)
        {
            return noProgress;
        }

        logger.LogDebug(
            "Stop gates open for project {ProjectId} at {Now}: spent {TotalSpent}, reserved {Reserved}, spent today {SpentToday}, reserved today {ReservedToday}, terminal runs considered {TerminalCount}, failures in that streak {FailureCount}.",
            projectId,
            now,
            budgetGate.TotalSpentUsd,
            budgetGate.ReservedUsd,
            budgetGate.SpentTodayUsd,
            budgetGate.ReservedTodayUsd,
            recentCount,
            recentFailureCount);

        return null;
    }

    /// <summary>
    /// Releases a reservation that never reached a claim. A release failure is logged, not thrown:
    /// the pending row expires after <see cref="BudgetReservationStore.PendingLifetime"/> and the
    /// next admission collects it, while the loop's own outcome must still be reported.
    /// </summary>
    private async Task ReleaseBudgetTicketAsync(BudgetReservationTicket? ticket)
    {
        if (ticket is not { } value)
        {
            return;
        }

        try
        {
            // Use the non-cancelled token: a shutdown must not leave a pending reservation
            // behind when the claim was never taken.
            await _budgets.ReleaseAsync(value, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Budget reservation {ReservationId} could not be released; it expires or is collected by the next admission.",
                value.Id);
        }
    }

    /// <summary>
    /// Reads the project row and its terminal-run spend and evaluates only the project and daily
    /// gates. The per-task cap is deliberately excluded: a task-scoped block stops that task, not
    /// the project loop.
    /// </summary>
    private async Task<BudgetGateReading> ReadProjectBudgetGateAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var budget = await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => new { project.BudgetUsd, project.DailyBudgetUsd })
            .SingleOrDefaultAsync(cancellationToken);

        if (budget is null)
        {
            return new BudgetGateReading(
                LoopBudgetDecision.None,
                LoopBudgetDecision.None,
                0m,
                0m,
                0m,
                0m);
        }

        var terminalRuns = db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && TerminalRunStatuses.Contains(run.Status));

        var totalSpent = await terminalRuns.SumAsync(
            run => run.CostUsd + run.ReviewCostUsd,
            cancellationToken);

        var spentToday = 0m;
        if (budget.DailyBudgetUsd is not null)
        {
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var dayEnd = dayStart.AddDays(1);

            spentToday = await terminalRuns
                .Where(run => run.StartedAt >= dayStart && run.StartedAt < dayEnd)
                .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);
        }

        var reserved = await _budgets.ReadOutstandingAsync(
            projectId,
            now,
            cancellationToken: cancellationToken);

        // Terminal spend alone decides a durable budget stop. Outstanding reservations also count
        // for admission and for the live poll, but they are temporary: a project whose headroom is
        // fully reserved must wait for its runs to settle, not stop until a human restarts it.
        var terminalDecision = LoopBudgetCalculator.Evaluate(
            totalSpent,
            budget.BudgetUsd,
            spentToday,
            budget.DailyBudgetUsd);

        var decision = LoopBudgetCalculator.Evaluate(
            totalSpent,
            reserved.TotalUsd,
            budget.BudgetUsd,
            spentToday,
            reserved.TodayUsd,
            budget.DailyBudgetUsd);

        return new BudgetGateReading(
            decision,
            terminalDecision,
            totalSpent,
            reserved.TotalUsd,
            spentToday,
            reserved.TodayUsd);
    }

    /// <summary>
    /// Evaluates the claimed task's own hard cap against its persisted terminal-run spend. The
    /// task snapshot in the claim is not enough: a concurrent attempt may already have written
    /// cost, so the spend and the limit are re-read inside the supervisor's context.
    /// </summary>
    private async Task<LoopBudgetDecision> EvaluateClaimedTaskBudgetAsync(
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return await EvaluateTaskBudgetAsync(claim.TaskId, cancellationToken);
    }

    /// <summary>
    /// Evaluates one task's own cap. The task is looked up by id so both the claim-time gate and the
    /// review gate use exactly the same spend basis; review cost is part of a terminal run's spend.
    /// </summary>
    private async Task<LoopBudgetDecision> EvaluateTaskBudgetAsync(
        Guid taskId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var limit = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => task.BudgetUsd)
            .SingleOrDefaultAsync(cancellationToken);

        if (limit is null)
        {
            return LoopBudgetDecision.None;
        }

        var spent = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId
                && TerminalRunStatuses.Contains(run.Status))
            .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);

        return LoopBudgetCalculator.EvaluateTask(spent, limit);
    }

    /// <summary>
    /// Blocks a task that is already in Review when its own budget is exhausted. The queue's
    /// <see cref="ITaskQueue.BlockAsync"/> CAS is lease-bound to a Running claim, so the review
    /// transition needs its own conditional update: only a Review row is changed, and a concurrent
    /// human decision or retry wins if it moved the row first.
    /// </summary>
    private async Task<bool> BlockReviewTaskForBudgetAsync(
        Guid taskId,
        LoopBudgetDecision decision,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var status = WorkItemStatus.Blocked;
        var stopReason = TaskStopReason.BudgetExhausted;
        var detail = decision.Detail;

        return await db.TaskItems
            .Where(task => task.Id == taskId && task.Status == WorkItemStatus.Review)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(task => task.Status, status)
                    .SetProperty(task => task.LeaseOwner, (string?)null)
                    .SetProperty(task => task.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(task => task.ClaimedAgentId, (Guid?)null)
                    .SetProperty(task => task.StopReason, stopReason)
                    .SetProperty(task => task.StopDetail, detail),
                cancellationToken) == 1;
    }

    /// <summary>
    /// Persists one stop decision with the supervisor actor. A conditional-update loss means a
    /// human changed the row first; their state wins and the tick returns
    /// <see cref="LoopOutcome.Idle"/> instead of overwriting it.
    /// </summary>
    private async Task<LoopOutcome> StopAsync(
        Guid projectId,
        StopDecision decision,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var stopped = await loops.TryStopAsync(
            projectId,
            decision.Reason,
            decision.Detail,
            now,
            cancellationToken);

        if (!stopped)
        {
            logger.LogInformation(
                "Project {ProjectId} loop changed before the {Reason} stop; leaving it untouched.",
                projectId,
                decision.Reason);
            return LoopOutcome.Idle;
        }

        logger.LogInformation(
            "Project {ProjectId} loop stopped: {Reason}. {Detail}",
            projectId,
            decision.Reason,
            decision.Detail);
        return LoopOutcome.Stopped(decision.Reason, decision.Detail);
    }

    private async Task<LoopOutcome> RunClaimedTaskAsync(
        WorkItem work,
        TaskClaim claim,
        SupervisorRunRegistration registration,
        CancellationToken cancellationToken)
    {
        var workerId = options.Value.WorkerId;

        // The dashboard shows the task while it executes; the durable run and task rows remain the
        // source of truth after the tick. Registration happened under the claim gate; this call
        // only mirrors it in the in-memory pool state. Every exit - including the claim-time budget
        // block below - must run the finally so the task never leaks an in-flight slot.
        try
        {
            // The project and daily gates ran before the claim. The per-task cap is evaluated here,
            // against the task's persisted terminal-run spend, before any run row or OpenCode
            // session exists. Reaching it blocks the task instead of starting work that could only
            // overspend.
            var taskBudget = await EvaluateClaimedTaskBudgetAsync(claim, cancellationToken);
            if (taskBudget.Exhausted)
            {
                logger.LogWarning(
                    "Supervisor {WorkerId} claimed task {TaskId} ({Title}) but its budget is exhausted; blocking it instead of starting a run: {Detail}",
                    workerId,
                    work.TaskId,
                    work.Title,
                    taskBudget.Detail);

                var budgetOutcome = RunOutcome.NotStarted(
                    RunFailureReason.BudgetExhausted,
                    taskBudget.Detail);
                var blocked = await lifecycle.ApplyAsync(budgetOutcome, claim, CancellationToken.None);
                return LoopOutcome.RanTask(work, budgetOutcome, blocked);
            }

            logger.LogInformation(
                "Supervisor {WorkerId} claimed task {TaskId} ({Title}), attempt {Attempt}; starting the run pipeline.",
                workerId,
                work.TaskId,
                work.Title,
                claim.Attempt);

            var runOutcome = await executor.ExecuteAsync(claim, cancellationToken);

            // The terminal task transition and the S23 reservation release must run even when the
            // caller token was cancelled by a graceful shutdown; otherwise a terminal run would
            // leave the task Running until lease recovery. The lifecycle also uses None for its
            // own terminal writes, so a late cancellation cannot skip the requeue/block.
            var lifecycleResult = await lifecycle.ApplyAsync(runOutcome, claim, CancellationToken.None);

            // The lifecycle maps both the task's own cap and the project/daily gates to the same
            // BudgetExhausted stop reason, so a blocked task is not by itself a reason to stop the
            // project: re-read the project/daily gate after the run, when the partial cost is
            // persisted. A task-only cap leaves the loop Running for other work in the project; a
            // project or daily overspend is still persisted here with the calculator detail.
            if (lifecycleResult.Action == RunLifecycleAction.Blocked &&
                lifecycleResult.StopReason == TaskStopReason.BudgetExhausted)
            {
                var budgetNow = time.GetUtcNow();
                var projectGate = await ReadProjectBudgetGateAsync(
                    claim.ProjectId,
                    budgetNow,
                    cancellationToken);

                if (projectGate.TerminalDecision.Exhausted)
                {
                    await StopAsync(
                        claim.ProjectId,
                        new StopDecision(LoopStopReason.BudgetExhausted, projectGate.TerminalDecision.Detail),
                        budgetNow,
                        cancellationToken);
                }
                else
                {
                    logger.LogInformation(
                        "Task {TaskId} is blocked on its task budget, but the project and daily budgets are not exhausted; the loop stays Running: {Detail}",
                        claim.TaskId,
                        lifecycleResult.Detail);
                }
            }

            // The reviewer is not started here. The builder pipeline is about to release its slot;
            // a succeeded run is left in Review and the worker runs the reviewer in the reserved
            // review lane. Starting it inline would hold a builder slot for the whole review and
            // reduce builder concurrency for no benefit. The skipped result preserves the outcome
            // contract that a ran task always carries a reviewer result.
            logger.LogInformation(
                "Task {TaskId} attempt {Attempt} finished the builder pipeline: run {RunId} is {RunStatus} ({FailureReason}), lifecycle {Action}. A due reviewer runs in the reserved review lane.",
                work.TaskId,
                claim.Attempt,
                runOutcome.RunId?.ToString() ?? "none",
                runOutcome.Status?.ToString() ?? "not started",
                runOutcome.FailureReason,
                lifecycleResult.Action);

            return LoopOutcome.RanTask(
                work,
                runOutcome,
                lifecycleResult,
                ReviewGateResult.Skipped);
        }
        finally
        {
            // Only this exact claim is removed. A newer attempt of the same task that was claimed
            // after a lease expiry stays registered, so the pool cannot observe an empty queue while
            // that pipeline still runs. Other concurrent pipelines remain active as well.
            Coordinator.Complete(registration);
        }
    }

    /// <summary>
    /// The default project for a caller that does not name one: the oldest project, tie-broken by
    /// id. The worker schedules every Running project explicitly, so this default only serves the
    /// parameterless tick used by tests and host-only callers.
    /// </summary>
    private Task<Guid?> FindProjectIdAsync(CancellationToken cancellationToken) =>
        SupervisorProjectSelector.FindProjectIdAsync(factory, cancellationToken);

    /// <summary>
    /// Whether any run of <paramref name="projectId"/> is still active. This only distinguishes
    /// <see cref="LoopOutcome.NoWork"/> from a queue-empty stop; it is not a claim gate, because
    /// concurrency is limited per task by the database, not per project.
    /// </summary>
    private async Task<bool> HasActiveRunAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs
            .AsNoTracking()
            .AnyAsync(
                run => run.Task.ProjectId == projectId
                    && (run.Status == RunStatus.Starting
                        || run.Status == RunStatus.Running
                        || run.Status == RunStatus.WaitingForApproval),
                cancellationToken);
    }

    /// <summary>
    /// Stops a loop that has work but has not moved any task to Done inside the configured window.
    /// Only work the supervisor could still advance counts: Ready work the claim predicate can take
    /// now (dependencies, work scope, retry backoff, role staffing and worker capacity are all
    /// respected) or a review the policy could auto-advance. A Ready task waiting for a dependency,
    /// an earlier same-scope task, its retry backoff, a hired same-role agent or a free worker lane
    /// is a legitimate wait and never trips the guard. An active run means the pipeline is executing
    /// work, not retrying it, so it also keeps the loop Running; a Running task with no active run is
    /// a stalled claim and still stops. The stop detail names the waiting counts so the cause stays
    /// visible instead of being hidden by a silent retry loop.
    /// </summary>
    private async Task<StopDecision?> EvaluateNoProgressAsync(
        Guid projectId,
        ProjectLoop loop,
        DateTimeOffset now,
        AtriumDbContext db,
        CancellationToken cancellationToken)
    {
        var windowMinutes = options.Value.NoProgressWindowMinutes;
        if (windowMinutes <= 0 || loop.StartedAt is not { } startedAt)
        {
            return null;
        }

        var window = TimeSpan.FromMinutes(windowMinutes);
        if (now - startedAt < window)
        {
            return null;
        }

        var cutoff = now - window;
        var lastDone = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId &&
                           task.Status == WorkItemStatus.Done &&
                           task.CompletedAt != null)
            .OrderByDescending(task => task.CompletedAt)
            .Select(task => task.CompletedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (lastDone is { } doneAt && doneAt >= cutoff)
        {
            return null;
        }

        // A run that is still Starting/Running/WaitingForApproval is executing work, not retry
        // churn. A hung run is bounded by its own deadline and lease recovery; stopping the whole
        // project here would strand every task that follows it.
        var activeRuns = await db.Runs
            .AsNoTracking()
            .CountAsync(run => run.Task.ProjectId == projectId &&
                               (run.Status == RunStatus.Starting ||
                                run.Status == RunStatus.Running ||
                                run.Status == RunStatus.WaitingForApproval),
                cancellationToken);

        if (activeRuns > 0)
        {
            logger.LogDebug(
                "No-progress window elapsed for project {ProjectId}, but {ActiveRuns} run(s) are still active; the pipeline is executing work, not retrying it.",
                projectId,
                activeRuns);
            return null;
        }

        // Count only Ready work the queue could actually hand to a claim. CountReadyAsync applies
        // the claim predicate (due, agent attempts, dependencies, work scope and role staffing); a
        // full worker lane is the one remaining wait and is excluded explicitly. Unstaffed,
        // backoff, dependency and capacity-blocked rows are waits, not retry churn. A capacity
        // block on any otherwise-claimable row is treated as a wait: the queue reports one full
        // lane at a time, so keeping the loop Running is safer than a churn stop for work that may
        // be waiting behind a lane.
        var claimableReady = await queue.CountReadyAsync(projectId, cancellationToken);
        var capacityBlocked = claimableReady > 0
            ? await queue.GetWorkerCapacityBlockedReadyAsync(projectId, cancellationToken)
            : null;

        if (capacityBlocked is not null)
        {
            logger.LogDebug(
                "No-progress window elapsed for project {ProjectId}, but {ReadyCount} otherwise-claimable ready task(s) wait for the full worker lane {Worker}; the loop stays running.",
                projectId,
                capacityBlocked.ReadyCount,
                capacityBlocked.Worker);
            return null;
        }

        var dueReview = await FindReviewToAdvanceAsync(projectId, cancellationToken) is not null;

        // A Running row with no active run is normally a claimed task whose pipeline is not
        // executing (the run row is missing, terminal or already recovered): a real stall. It can
        // also be the unfinished dependency of a Ready task still in the queue, in which case the
        // project is waiting for that work rather than churning on a lost claim. Ask the deferred
        // count before classifying a Running row as a stall.
        var running = await db.TaskItems
            .AsNoTracking()
            .CountAsync(task => task.ProjectId == projectId &&
                                task.Status == WorkItemStatus.Running,
                cancellationToken);

        var deferred = 0;
        if (claimableReady == 0 && !dueReview && running > 0)
        {
            deferred = await queue.CountDeferredReadyAsync(projectId, cancellationToken);
        }

        if (claimableReady == 0 && !dueReview && (running == 0 || deferred > 0))
        {
            logger.LogDebug(
                "No-progress window elapsed for project {ProjectId}, but the queue holds only work the supervisor cannot advance yet (a dependency or scope wait, retry backoff, missing role or full worker lane); the loop stays running.",
                projectId);
            return null;
        }

        var since = lastDone is { } last ? FormatUtc(last) : FormatUtc(startedAt);
        var detail =
            $"No task reached Done in the last {windowMinutes} minute(s) (since {since}); " +
            $"{claimableReady} Ready, {running} Running, review work due: {dueReview}. " +
            "Automatic claims are stopped to prevent retry churn. Repair the blocking cause (for example a stale project checkout, a failing verify command or an unresolved merge) and Start the loop again.";

        logger.LogWarning(
            "Stop gate reached for project {ProjectId}: no task reached Done in {WindowMinutes} minute(s) with {Ready} claimable Ready, {Running} Running and review due {DueReview}.",
            projectId,
            windowMinutes,
            claimableReady,
            running,
            dueReview);

        return new StopDecision(LoopStopReason.NoProgress, detail);
    }

    /// <summary>
    /// Whether the project has an actionable review: the latest run of a Review task succeeded and
    /// no human decision is recorded. A stale or demo Review row without a succeeded latest run is
    /// not a reason to hold the loop open.
    /// </summary>
    private async Task<bool> HasReviewTaskAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var candidates = await LoadReviewCandidatesAsync(projectId, cancellationToken);
        return candidates.Any(candidate =>
            candidate.LatestRunStatus == RunStatus.Succeeded &&
            !candidate.HasDecision);
    }

    /// <summary>
    /// Whether the project has a review the policy could advance now. The worker uses this to
    /// reserve one extra pipeline for the reviewer beside a full builder pool; the actual gate
    /// still reserves the single reviewer slot atomically.
    /// </summary>
    public async Task<bool> HasDueReviewAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        await FindReviewToAdvanceAsync(projectId, cancellationToken) is not null;

    /// <summary>
    /// Finds the next Review task the policy can advance: a missing reviewer verdict (crash
    /// recovery), a reviewer reject/error with no decision (automatic retry), or a reviewer-approved
    /// run in an autonomous project (automatic merge). Approved work in a human project is left for
    /// the human and is not returned here.
    /// </summary>
    private async Task<Run?> FindReviewToAdvanceAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var reviewMode = await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => project.ReviewMode)
            .SingleOrDefaultAsync(cancellationToken);

        var candidates = await LoadReviewCandidatesAsync(projectId, cancellationToken);
        var now = time.GetUtcNow();
        var candidate = candidates.FirstOrDefault(row =>
        {
            if (row.LatestRunStatus != RunStatus.Succeeded ||
                row.LatestRunId is null ||
                row.HasDecision ||
                row.AvailableAt > now)
            {
                return false;
            }

            if (!row.HasReview)
            {
                return true;
            }

            if (row.ReviewVerdict is null)
            {
                // The approval row exists but its payload cannot be read. The idempotent gate turns
                // this into a typed MalformedApprovalPayload error and the policy blocks the task
                // for a human, so the corrupt row cannot retry forever or starve later reviews.
                return true;
            }

            return row.ReviewVerdict switch
            {
                ReviewVerdict.Approve => reviewMode == ReviewMode.Autonomous,
                ReviewVerdict.Reject => true,
                ReviewVerdict.Error => true,
                _ => false
            };
        });

        if (candidate?.LatestRunId is not { } runId)
        {
            return null;
        }

        return await db.Runs
            .AsNoTracking()
            .SingleOrDefaultAsync(run => run.Id == runId, cancellationToken);
    }

    /// <summary>
    /// Loads the Review rows of a project in the order the review lane must consider them. The
    /// order is explicit and deterministic: a human-set priority first, then the oldest task, then
    /// the id as the stable tie-break. Without it the database was free to return rows in any
    /// order, so two due reviews could alternate between ticks or starve one of them.
    /// </summary>
    private async Task<IReadOnlyList<ReviewCandidate>> LoadReviewCandidatesAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId
                && task.Status == WorkItemStatus.Review
                && task.Kind != TaskKind.DesignStudy
                && task.Kind != TaskKind.Audit)
            .OrderBy(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .Select(task => new
            {
                task.Id,
                task.AvailableAt,
                LatestRun = task.Runs
                    .OrderByDescending(run => run.Attempt)
                    .ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => new
                    {
                        run.Id,
                        run.Status,
                        HasReview = run.Approvals.Any(approval =>
                            approval.Kind == ReviewSchema.ReviewKind),
                        HasDecision = run.Approvals.Any(approval =>
                            approval.Kind == ReviewSchema.DecisionKind),
                        ReviewPayloadJson = run.Approvals
                            .Where(approval => approval.Kind == ReviewSchema.ReviewKind)
                            .OrderByDescending(approval => approval.CreatedAt)
                            .ThenByDescending(approval => approval.Id)
                            .Select(approval => approval.PayloadJson)
                            .FirstOrDefault()
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row =>
            {
                var review = ReviewJson.Deserialize<ReviewApprovalPayload>(row.LatestRun?.ReviewPayloadJson);
                return new ReviewCandidate(
                    row.Id,
                    row.AvailableAt,
                    row.LatestRun?.Id,
                    row.LatestRun?.Status,
                    row.LatestRun?.HasReview ?? false,
                    row.LatestRun?.HasDecision ?? false,
                    review?.Verdict);
            })
            .ToArray();
    }

    private sealed record ReviewCandidate(
        Guid TaskId,
        DateTimeOffset AvailableAt,
        Guid? LatestRunId,
        RunStatus? LatestRunStatus,
        bool HasReview,
        bool HasDecision,
        ReviewVerdict? ReviewVerdict);

    /// <summary>
    /// Project/daily budget decision plus the terminal-run spend the open-gate log reports.
    /// </summary>
    private readonly record struct BudgetGateReading(
        LoopBudgetDecision Decision,
        LoopBudgetDecision TerminalDecision,
        decimal TotalSpentUsd,
        decimal ReservedUsd,
        decimal SpentTodayUsd,
        decimal ReservedTodayUsd);

    /// <summary>Stable UTC text for persisted stop details and logs.</summary>
    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
