using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
/// A wake opens one <see cref="SupervisorLoop.ExecuteOnceAsync"/> pipeline per roster agent, read
/// from the persisted roster on every wake. Each one remains the single-claim unit: it claims
/// exactly one task through <see cref="IWorkSource"/> and executes it. The worker fills freed slots
/// after a pipeline that ran a task and lets every other in-flight pipeline finish before it
/// returns. The claim gate in <see cref="SupervisorRunCoordinator"/> ensures a QueueEmpty stop is
/// never written while one of those pipelines is in flight.
/// </para>
/// <para>
/// There is no global concurrency setting. Hiring an agent raises that role's capacity; the queue
/// enforces the per-role and per-agent limit atomically, and the worker's pool width is the roster
/// total. The roster is re-read before every refill and on a short interval while the pool is
/// busy, so a new hire is usable inside the running pass without a process restart.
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
    MaintenanceGate? maintenanceGate = null) : BackgroundService
{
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
    /// Runs one bounded pool pass: fill the free slots, wait for a pipeline to finish, refill after
    /// real work and let the remaining pipelines finish. A QueueEmpty stop ends the pass without
    /// cancelling the pipelines that are already in flight.
    /// </summary>
    /// <remarks>
    /// Only a <see cref="LoopOutcomeKind.RanTask"/> refills slots. A no-work or idle result is
    /// not a reason to probe the queue again in the same wake; the next poll or control signal
    /// does that, so an empty queue cannot spin the worker. A roster change (a hire) is the other
    /// reason to refill: the pool re-reads the roster before every refill and on a short refresh
    /// interval while it waits, so a hire widens the running pass instead of waiting for the next
    /// wake, which may be the whole backlog away.
    /// </remarks>
    public async Task RunPoolOnceAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        await RefreshCapacityAsync(cancellationToken);

        var coordinator = loop.Coordinator;
        var inFlight = new List<Pipeline>();
        var starts = 0;
        var mayStart = true;

        while (true)
        {
            if (mayStart)
            {
                // Read the roster again before each refill. A hire can land between two
                // completions of one pass, and the pool must use the wider roster now rather
                // than at the end of a pass that may drain the entire backlog first.
                await RefreshCapacityAsync(cancellationToken);

                var builderBudget = coordinator.Capacity;

                // The wake must be able to fill the whole roster even when it is larger than the
                // historical 32-pipeline bound; otherwise a big floor silently caps its own
                // capacity. The extra slot is the reviewer lane.
                var wakeBudget = Math.Max(MaxTicksPerWake, builderBudget + 1);

                // Count builder pipelines only. The extra reviewer pipeline is not a builder slot,
                // so a review in flight must not keep a freed builder lane idle.
                var buildersInFlight = inFlight.Count(pipeline => pipeline.IsBuilder);
                while (buildersInFlight < builderBudget && starts < wakeBudget)
                {
                    starts++;
                    buildersInFlight++;
                    inFlight.Add(new Pipeline(RunPipelineAsync(cancellationToken), IsBuilder: true));
                }

                // A full builder pool must not starve the reviewer. Add one extra pipeline only
                // when a due review exists and no reviewer pipeline is already running; the loop
                // still reserves the single reviewer slot, so a duplicate extra tick is a no-op.
                if (buildersInFlight >= builderBudget
                    && !inFlight.Any(pipeline => !pipeline.IsBuilder)
                    && starts < wakeBudget
                    && await HasAnyDueReviewAsync(cancellationToken))
                {
                    starts++;
                    inFlight.Add(new Pipeline(RunPipelineAsync(cancellationToken), IsBuilder: false));
                }
            }

            if (inFlight.Count == 0)
            {
                return;
            }

            var completion = Task.WhenAny(inFlight.Select(pipeline => pipeline.Task));
            if (await WaitForCompletionOrCapacityChangeAsync(completion, cancellationToken))
            {
                // The roster grew while the pool was busy. Fill the newly opened slot in this
                // pass instead of waiting for the next wake.
                mayStart = true;
                continue;
            }

            var completed = await completion;
            var finished = inFlight.Single(pipeline => pipeline.Task == completed);
            inFlight.Remove(finished);
            var outcome = await completed;

            if (outcome.Kind == LoopOutcomeKind.Stopped)
            {
                // The loop stopped itself. A human Pause/Stop is not a cancellation: let every
                // pipeline that was already running finish before the wake returns.
                while (inFlight.Count > 0)
                {
                    var remaining = await Task.WhenAny(inFlight.Select(pipeline => pipeline.Task));
                    var draining = inFlight.Single(pipeline => pipeline.Task == remaining);
                    inFlight.Remove(draining);
                    await remaining;
                }

                // A finishing pipeline may have projected "running" while it drained. The stop is
                // the authoritative result of this pass, so make the final status match it.
                state.SetStatus(StatusFor(outcome));
                events.NotifyChanged();
                return;
            }

            mayStart = outcome.Kind == LoopOutcomeKind.RanTask;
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
            await RefreshCapacityAsync(cancellationToken);
            if (loop.Coordinator.Capacity != previous)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether any running project has a review the policy can advance now. Used only to decide
    /// whether a full builder pool gets one extra reviewer pipeline.
    /// </summary>
    private async Task<bool> HasAnyDueReviewAsync(CancellationToken cancellationToken)
    {
        var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
            factory,
            cancellationToken);

        foreach (var projectId in projectIds)
        {
            if (await loop.HasDueReviewAsync(projectId, cancellationToken))
            {
                return true;
            }
        }

        return false;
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
    /// Runs the startup work that must happen before the first claim: lease recovery and agent-state
    /// reconciliation. Public so a test can drive the exact startup path without waiting on timers.
    /// </summary>
    public async Task RunStartupAsync(CancellationToken stoppingToken = default)
    {
        await RunRecoveryAsync(stoppingToken);
        await RunReconcileAsync(stoppingToken);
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
    /// Runs one lease-recovery attempt. A queue or database failure has already been logged and
    /// recorded by <see cref="SupervisorRecovery"/>; the worker stays alive and retries on the next
    /// recovery interval. Cancellation is the shutdown path.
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
        if (maintenanceGate?.ClaimsBlocked == true)
        {
            if (!loop.Coordinator.HasInFlight)
            {
                state.SetStatus("draining");
            }

            events.NotifyChanged();
            return LoopOutcome.Idle;
        }

        // A stale Error left by an older build or a crash is repaired on every tick. The task keeps
        // its stop reason; only the agent's availability is corrected.
        await RunReconcileAsync(cancellationToken);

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
    /// Reads the persisted roster and applies the agent count to the shared pool. A read failure
    /// keeps the last known capacity instead of shrinking or inventing a wider pool.
    /// </summary>
    private async Task RefreshCapacityAsync(CancellationToken cancellationToken)
    {
        if (capacity is null)
        {
            return;
        }

        try
        {
            loop.Coordinator.SetCapacity(await capacity.GetCapacityAsync(cancellationToken));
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

    private async Task<LoopOutcome> RunPipelineAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await TickAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "A supervisor pipeline failed; the pool keeps the other pipelines and retries on the next poll or signal.");
            state.Tick();
            if (!loop.Coordinator.HasInFlight)
            {
                state.SetStatus("error");
            }

            events.NotifyChanged();
            return LoopOutcome.Idle;
        }
    }

    private static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork when outcome.WaitKind == LoopWaitKind.RoleStaffing => "waiting for role",
        LoopOutcomeKind.NoWork when outcome.NoWorkDetail is not null => "waiting for retry",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };

    /// <summary>
    /// One in-flight <see cref="SupervisorLoop.ExecuteOnceAsync"/> pipeline. The builder flag keeps
    /// the reserved reviewer pipeline out of the builder-slot count so a finished builder is
    /// refilled while a review is still running.
    /// </summary>
    private sealed record Pipeline(Task<LoopOutcome> Task, bool IsBuilder);
}
