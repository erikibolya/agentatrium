using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>One drain request from the deployer or a human.</summary>
public sealed record MaintenanceDrainRequest(
    string? Actor = null,
    int? TimeoutSeconds = null,
    string? Reason = null);

/// <summary>
/// App-wide deployment drain. It blocks new claims, pauses every running project loop, waits for
/// active runs, reviewer sessions, live review-decision claims and live worker commands to
/// disappear, and records which loops it paused so the next app process (the new image) resumes
/// exactly those loops. The loop status is never fabricated: every report is a fresh read of the
/// durable rows and the live supervisor gate.
/// </summary>
/// <remarks>
/// <para>
/// A drain is app-wide, not per project. A deploy restarts one process that hosts every project
/// loop, so pausing only the Atrium project would still lose a run in any other project.
/// </para>
/// <para>
/// The drain waits for five kinds of live work: a supervisor claim registered in memory before its
/// <see cref="Run"/> row exists, a run in <see cref="RunStatus.Starting"/>,
/// <see cref="RunStatus.Running"/> or <see cref="RunStatus.WaitingForApproval"/>, a reviewer
/// session, defined as a <see cref="WorkItemStatus.Review"/> task whose latest run succeeded,
/// has neither a reviewer verdict nor a decision, and either belongs to a Running project loop or
/// holds a live durable <see cref="ReviewAttempt"/>, a live
/// <see cref="TaskItem.DecisionClaimToken"/> held by an in-flight review decision/merge/prune, and
/// a non-terminal <see cref="WorkerCommand"/> a worker can still claim or execute. The reviewer
/// verdict is written only after the reviewer OpenCode session ends, so a missing verdict is the
/// live reviewer gate. A run waiting for a human decision is durable and is not counted, but the
/// decision itself is once it acquires the task claim. A Review row in a stopped or paused loop is
/// durable work for the next run, not live work for this deploy: no scheduler will pick it up, so
/// it must not keep the drain waiting until the timeout.
/// </para>
/// <para>
/// A timeout is not a ready signal. It records <see cref="MaintenanceDrainState.TimedOut"/> with
/// the remaining work and leaves every loop paused; only an explicit abort/resume (or the startup
/// recovery of the next process) resumes them.
/// </para>
/// </remarks>
public sealed class MaintenanceCoordinator(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    MaintenanceDrainStore drains,
    MaintenanceGate gate,
    SupervisorSignal signal,
    SupervisorEvents events,
    AtriumInstance instance,
    IOptions<MaintenanceOptions> options,
    TimeProvider time,
    ILogger<MaintenanceCoordinator> logger,
    SupervisorRunCoordinator? runPool = null)
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private const int MaxPersistedMessageLength = 2000;

    /// <summary>
    /// A closed gate with no durable drain row is not an idle app. The status keeps the honest
    /// blocked projection and names the recovery path instead of pretending work can be claimed.
    /// </summary>
    private const string StrandedGateMessage =
        "The claim gate is closed but no deployment drain row exists; no new work can be claimed. " +
        "The gate was closed before a drain was recorded or was left behind by an earlier deploy. " +
        "Run resume/abort or restart the app to reopen claims.";

    private const string FinishedDrainGateMessage =
        "The recorded deploy drain has finished, but the in-process claim gate is still closed; " +
        "no new work can be claimed until a resume/abort or a restart reopens it.";

    /// <summary>
    /// Normalizes the deploy actor to the same limit the durable loop row accepts. The CI deployer
    /// and a human rolling a drain back may send any label; truncating here keeps
    /// <see cref="ProjectLoopStore.ValidateActor"/> from throwing after a drain row already exists.
    /// </summary>
    public static string NormalizeActor(string? actor)
    {
        var value = string.IsNullOrWhiteSpace(actor) ? ProjectLoopActors.Deploy : actor.Trim();
        return value.Length <= ProjectLoopStore.MaxActorLength
            ? value
            : value[..ProjectLoopStore.MaxActorLength];
    }

    /// <summary>
    /// Reports the newest drain together with the live active-run and reviewer-session counts.
    /// With no drain row and an open claim gate the state is <c>Idle</c>; a closed gate without an
    /// active row is <c>Blocked</c>, never Idle. The counts are still app-wide and honest.
    /// </summary>
    /// <remarks>
    /// A status read also finishes a <see cref="MaintenanceDrainState.Draining"/> row that no waiter
    /// owns: a <c>wait:false</c> drain, or a waiter whose request was cancelled, otherwise leaves
    /// claims blocked and the loops paused forever. The reconcile is conditional and idempotent, so
    /// it can only record the same outcome a waiting request would have recorded.
    /// </remarks>
    public async Task<MaintenanceStatusView> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            return await GetStatusLockedAsync(cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Reconciles the drain and builds the report. The caller must already hold <see cref="_mutex"/>,
    /// which keeps <see cref="GetStatusAsync"/> and <see cref="WaitForDrainAsync"/> from re-entering
    /// the same mutex or both transitioning one row.
    /// </summary>
    private async Task<MaintenanceStatusView> GetStatusLockedAsync(CancellationToken cancellationToken)
    {
        var latest = await drains.GetLatestAsync(cancellationToken);
        var reconciled = await ReconcileDrainingLockedAsync(latest, cancellationToken);
        return await BuildStatusAsync(reconciled, cancellationToken);
    }

    /// <summary>
    /// Reaps a Draining row when the live work is gone or the deadline has passed. The caller must
    /// hold <see cref="_mutex"/>; the database transition is still conditional so a second process
    /// or a concurrent waiter cannot overwrite the outcome. Zero live work wins over the deadline,
    /// exactly like the waiting loop.
    /// </summary>
    private async Task<MaintenanceDrain?> ReconcileDrainingLockedAsync(
        MaintenanceDrain? row,
        CancellationToken cancellationToken)
    {
        if (row is null)
        {
            return null;
        }

        // Every active drain means claims stay blocked until a resume, abort or the next process's
        // startup recovery. A row from an older process must not report an open gate while its
        // durable state still forbids claims.
        if (row.State is MaintenanceDrainState.Ready or MaintenanceDrainState.TimedOut)
        {
            gate.BlockClaims();
            return row;
        }

        if (row.State != MaintenanceDrainState.Draining)
        {
            return row;
        }

        var counts = await LoadActiveWorkAsync(cancellationToken);
        var now = time.GetUtcNow();

        MaintenanceDrainState? target = null;
        string? message = null;
        if (!counts.HasLiveWork)
        {
            target = MaintenanceDrainState.Ready;
            message = "No active run, reviewer session, review decision or live worker command remains; it is safe to restart the app.";
        }
        else if (now >= row.DeadlineAt)
        {
            target = MaintenanceDrainState.TimedOut;
            message = BuildTimeoutMessage(row, counts, now);
        }

        if (target is null)
        {
            // Still draining with live work and budget left: the gate must agree with the row.
            gate.BlockClaims();
            return row;
        }

        var changed = await drains.TryTransitionAsync(
            row.Id,
            [MaintenanceDrainState.Draining],
            target.Value,
            now,
            message,
            cancellationToken: cancellationToken);

        var updated = await drains.GetAsync(row.Id, cancellationToken) ?? row;

        // A concurrent resume/abort may have won the conditional update. Only keep the gate closed
        // while the row that is actually persisted is still an active drain.
        if (updated.State is MaintenanceDrainState.Draining
            or MaintenanceDrainState.Ready
            or MaintenanceDrainState.TimedOut)
        {
            gate.BlockClaims();
        }

        if (changed && target == MaintenanceDrainState.TimedOut)
        {
            logger.LogWarning(
                "Deployment drain {DrainId} timed out with {ActiveRuns} active run(s), {Reviews} reviewer session(s), {DecisionClaims} review decision(s) and {WorkerCommands} live worker command(s) while reconciling a status read; loops remain paused: {Message}",
                row.Id,
                counts.ActiveRuns.Count,
                counts.ReviewerSessions.Count,
                counts.DecisionClaims.Count,
                counts.WorkerCommands.Count,
                message);
        }
        else if (changed)
        {
            logger.LogInformation(
                "Deployment drain {DrainId} was reconciled to {State} by a status read; no waiter owned the transition.",
                row.Id,
                target);
        }

        return updated;
    }

    /// <summary>
    /// Starts a drain (or reuses a Draining/Ready one), pauses every running loop for the deploy
    /// and returns the fresh status. The claim gate closes before the first database write, so a
    /// supervisor tick that was already in flight cannot claim another task after the drain starts.
    /// If that write fails before a durable drain row exists, the gate is reopened; otherwise the
    /// app would report no drain while claims stayed blocked forever.
    /// </summary>
    public async Task<MaintenanceStatusView> BeginDrainAsync(
        MaintenanceDrainRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var actor = NormalizeActor(request.Actor);

        await _mutex.WaitAsync(cancellationToken);
        var claimsHeld = false;
        var keepClaimsBlocked = gate.ClaimsBlocked;
        try
        {
            // Take the supervisor claim gate before closing the drain gate. A tick that is already
            // between its work-source claim and its in-flight registration would otherwise register
            // after the count read, and its run row appears a few queries later. Holding the claim
            // gate makes the registration and the count mutually exclusive, so the drain never
            // reports Ready while a claimed pipeline is about to start an agent turn.
            if (runPool is not null)
            {
                await runPool.EnterClaimGateAsync(cancellationToken);
                claimsHeld = true;
            }

            // Close the in-memory gate before reading rows; pausing the durable loops alone leaves
            // a window where an in-flight tick can still claim. The gate is set after the mutex so
            // a cancelled request cannot leave claims blocked without starting a drain.
            if (!keepClaimsBlocked)
            {
                gate.BlockClaims();
            }

            try
            {
                var latest = await drains.GetLatestAsync(cancellationToken);
                var now = time.GetUtcNow();
                var timeout = ResolveTimeout(request.TimeoutSeconds);
                if (latest is
                    {
                        State: MaintenanceDrainState.Draining
                            or MaintenanceDrainState.Ready
                            or MaintenanceDrainState.TimedOut
                    })
                {
                    // A timed-out drain still owns the closed gate until someone aborts/resumes it.
                    keepClaimsBlocked = true;
                }

                var readyToJoin = latest is { State: MaintenanceDrainState.Draining };
                if (latest is { State: MaintenanceDrainState.Ready })
                {
                    // A Ready row is only reusable while every count is still zero. Work that
                    // appeared after it was recorded (for example a worker command from an API
                    // action that the claim gate does not cover) gets a fresh Draining row and a
                    // fresh budget instead of a false Ready.
                    var readyCounts = await LoadActiveWorkAsync(cancellationToken);
                    readyToJoin = !readyCounts.HasLiveWork;
                    if (!readyToJoin)
                    {
                        logger.LogWarning(
                            "Deployment drain {DrainId} was Ready but {ActiveRuns} active run(s), {Reviews} reviewer session(s), {DecisionClaims} review decision(s) and {WorkerCommands} live worker command(s) appeared afterwards; opening a fresh drain.",
                            latest.Id,
                            readyCounts.ActiveRuns.Count,
                            readyCounts.ReviewerSessions.Count,
                            readyCounts.DecisionClaims.Count,
                            readyCounts.WorkerCommands.Count);
                    }
                }

                if (readyToJoin && latest is not null)
                {
                    // A retried drain must get a usable budget. Joining a Draining row renews its
                    // deadline to max(existing, now + requested timeout) and records the new actor
                    // and reason; otherwise WaitForDrainAsync would read a stranded deadline and
                    // immediately write TimedOut, denying a deploy even after the work drained.
                    var renewedDeadline = latest.State == MaintenanceDrainState.Draining
                        ? now.AddSeconds(timeout)
                        : (DateTimeOffset?)null;
                    var recorded = await PauseDrainCandidatesAsync(
                        latest.Id,
                        actor,
                        request.Reason,
                        renewedDeadline,
                        cancellationToken);
                    if (recorded)
                    {
                        if (renewedDeadline is { } deadline)
                        {
                            logger.LogInformation(
                                "Deployment drain {DrainId} joined by {Actor}; deadline renewed to at least {Deadline:O} with a {Timeout}s budget (was {PreviousDeadline:O}).",
                                latest.Id,
                                actor,
                                deadline,
                                timeout,
                                latest.DeadlineAt);
                        }

                        return await BuildStatusAsync(latest.Id, cancellationToken);
                    }

                    // Another waiter or process finished the row between the read and the join.
                    // Fall through and open a fresh attempt instead of returning a finished drain.
                    logger.LogInformation(
                        "Deployment drain {DrainId} was finished while a retry joined it; opening a fresh drain.",
                        latest.Id);
                }

                var counts = await LoadActiveWorkAsync(cancellationToken);
                var row = await drains.CreateAsync(
                    actor,
                    instance.Id,
                    now,
                    now.AddSeconds(timeout),
                    counts.ActiveRuns.Count,
                    counts.ReviewerSessions.Count,
                    cancellationToken);

                // From here a durable drain row exists. A later failure must leave claims blocked:
                // the status endpoint then reports the honest Draining row instead of an Idle app
                // whose gate silently blocks every claim.
                keepClaimsBlocked = true;

                logger.LogInformation(
                    "Deployment drain {DrainId} started by {Actor} with a {Timeout}s budget; {ActiveRuns} active run(s), {Reviews} reviewer session(s), {DecisionClaims} review decision(s) and {WorkerCommands} live worker command(s) still live.",
                    row.Id,
                    actor,
                    timeout,
                    counts.ActiveRuns.Count,
                    counts.ReviewerSessions.Count,
                    counts.DecisionClaims.Count,
                    counts.WorkerCommands.Count);

                await PauseDrainCandidatesAsync(
                    row.Id,
                    actor,
                    request.Reason,
                    renewedDeadline: null,
                    cancellationToken);
                return await BuildStatusAsync(row.Id, cancellationToken);
            }
            catch
            {
                // The database write failed. Reopen only the gate this call closed, and only after
                // confirming that no drain row was in fact committed (a dropped response or a
                // cancelled await can happen after the insert). A pre-existing drain keeps it shut.
                if (!keepClaimsBlocked)
                {
                    keepClaimsBlocked = await HasDrainStartedByThisInstanceAsync();
                    if (!keepClaimsBlocked)
                    {
                        gate.AllowClaims();
                    }
                }

                throw;
            }
        }
        finally
        {
            if (claimsHeld)
            {
                runPool!.ExitClaimGate();
            }

            _mutex.Release();
        }
    }

    /// <summary>
    /// Waits until the drain has no active run, reviewer session, review decision claim or live
    /// worker command, or its deadline elapses. The returned state is always durable: Ready only
    /// with zero live work, TimedOut with the remaining work, or a state another caller already
    /// committed.
    /// </summary>
    public async Task<MaintenanceStatusView> WaitForDrainAsync(
        Guid drainId,
        CancellationToken cancellationToken = default)
    {
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(25, options.Value.PollMilliseconds));

        while (true)
        {
            MaintenanceStatusView status;
            await _mutex.WaitAsync(cancellationToken);
            try
            {
                var row = await drains.GetAsync(drainId, cancellationToken);
                if (row is null)
                {
                    // The row disappeared; report the newest drain like the old waiting path did.
                    return await GetStatusLockedAsync(cancellationToken);
                }

                // Share the status reconcile so a waiter and a polling deployer cannot disagree or
                // both write a transition for the same Draining row.
                row = await ReconcileDrainingLockedAsync(row, cancellationToken);
                status = await BuildStatusAsync(row, cancellationToken);
            }
            finally
            {
                _mutex.Release();
            }

            if (status.State != nameof(MaintenanceDrainState.Draining))
            {
                return status;
            }

            await Task.Delay(pollDelay, time, cancellationToken);
        }
    }

    /// <summary>
    /// Resumes the loops this deploy paused and marks the drain Resumed. Used after a successful
    /// deploy when the new process did not recover the drain itself, and by a human/CI that
    /// completed the deploy. Idempotent.
    /// </summary>
    public Task<MaintenanceStatusView> ResumeAsync(
        string actor,
        CancellationToken cancellationToken = default) =>
        EndDrainAsync(actor, aborted: false, cancellationToken);

    /// <summary>
    /// Cancels the deploy and resumes the loops this drain paused. The report records any work
    /// that was still live, so an aborted deploy is never silent. Idempotent.
    /// </summary>
    public Task<MaintenanceStatusView> AbortAsync(
        string actor,
        CancellationToken cancellationToken = default) =>
        EndDrainAsync(actor, aborted: true, cancellationToken);

    /// <summary>
    /// Startup recovery for a new app process. If the newest drain was created by a different
    /// process and is Draining, Ready or TimedOut, this process resumes the loops it paused and
    /// marks the drain Resumed. Orphan loops left paused by a crash are repaired as well, but a
    /// drain owned by the current process is never touched.
    /// </summary>
    public async Task<MaintenanceStatusView> RecoverAfterRestartAsync(
        CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var latest = await drains.GetLatestAsync(cancellationToken);
            var now = time.GetUtcNow();
            var isOtherProcess = latest is not null
                && !string.Equals(latest.InstanceId, instance.Id, StringComparison.Ordinal);

            // A drain owned by this process is still active; a startup recovery call (only the
            // hosted service in a real host) must not open the gate under it.
            var ownActiveDrain = latest is not null
                && !isOtherProcess
                && latest.State is MaintenanceDrainState.Draining
                    or MaintenanceDrainState.Ready
                    or MaintenanceDrainState.TimedOut;

            if (isOtherProcess
                && latest!.State is MaintenanceDrainState.Draining
                    or MaintenanceDrainState.Ready
                    or MaintenanceDrainState.TimedOut)
            {
                // Hold claims while paused loops are being resumed.
                gate.BlockClaims();
                var resumed = await ResumeDeployPausedLoopsAsync("startup", cancellationToken);
                var message = latest.State switch
                {
                    MaintenanceDrainState.Draining =>
                        $"The app restarted while a drain was still in progress; resumed {resumed} loop(s). Active runs from the previous process were not retried by the drain.",
                    MaintenanceDrainState.Ready =>
                        $"New app process resumed {resumed} loop(s) paused for the deploy.",
                    _ =>
                        $"The previous drain timed out; the new app process resumed {resumed} loop(s). Any remaining work is reported below."
                };

                await drains.MarkResumedAsync(latest.Id, "startup", now, message, cancellationToken);
                logger.LogInformation(
                    "Deployment drain {DrainId} was recovered by new instance {InstanceId}: {Message}",
                    latest.Id,
                    instance.Id,
                    message);
                latest = await drains.GetAsync(latest.Id, cancellationToken);
            }
            else if (latest is null
                     || latest.State is MaintenanceDrainState.Resumed or MaintenanceDrainState.Aborted)
            {
                // A crash can leave a deploy-paused loop without a usable drain row. Resuming it is
                // safe because no drain in this process owns it; human pauses have another reason.
                var resumed = await ResumeDeployPausedLoopsAsync("startup", cancellationToken);
                if (resumed > 0)
                {
                    logger.LogWarning(
                        "Resumed {Count} loop(s) left paused by an earlier deploy without an active drain row.",
                        resumed);
                }
            }

            if (!ownActiveDrain)
            {
                gate.AllowClaims();
                signal.Signal();
                events.NotifyChanged();
            }

            return await BuildStatusAsync(latest, cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task<MaintenanceStatusView> EndDrainAsync(
        string actor,
        bool aborted,
        CancellationToken cancellationToken)
    {
        actor = NormalizeActor(actor);

        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var latest = await drains.GetLatestAsync(cancellationToken);
            var counts = await LoadActiveWorkAsync(cancellationToken);
            var now = time.GetUtcNow();

            var resumed = await ResumeDeployPausedLoopsAsync(actor, cancellationToken);
            MaintenanceDrain? row = latest;

            if (latest is not null)
            {
                var target = aborted
                    ? MaintenanceDrainState.Aborted
                    : MaintenanceDrainState.Resumed;
                var message = aborted
                    ? BuildAbortMessage(actor, resumed, counts)
                    : $"Deploy complete; resumed {resumed} loop(s) paused for the deploy.";

                var changed = await drains.TryTransitionAsync(
                    latest.Id,
                    [
                        MaintenanceDrainState.Draining,
                        MaintenanceDrainState.Ready,
                        MaintenanceDrainState.TimedOut
                    ],
                    target,
                    now,
                    message,
                    resumedBy: actor,
                    cancellationToken: cancellationToken);

                // A second abort/resume is idempotent; the recorded state and report stay as they
                // were. Either way the fresh row is what the caller sees.
                row = await drains.GetAsync(latest.Id, cancellationToken);

                if (!changed)
                {
                    logger.LogInformation(
                        "Deployment drain {DrainId} was already {State}; the {Target} request kept the recorded outcome.",
                        latest.Id,
                        latest.State,
                        target);
                }
            }

            gate.AllowClaims();
            signal.Signal();
            events.NotifyChanged();

            logger.LogInformation(
                "Deployment drain ended: aborted={Aborted}, actor={Actor}, resumed {Count} loop(s), {ActiveRuns} active run(s), {Reviews} reviewer session(s), {DecisionClaims} review decision(s), {WorkerCommands} live worker command(s).",
                aborted,
                actor,
                resumed,
                counts.ActiveRuns.Count,
                counts.ReviewerSessions.Count,
                counts.DecisionClaims.Count,
                counts.WorkerCommands.Count);

            return await BuildStatusAsync(row, cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task<bool> PauseDrainCandidatesAsync(
        Guid drainId,
        string actor,
        string? reason,
        DateTimeOffset? renewedDeadline,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var candidates = await loops.FindDrainCandidatesAsync(cancellationToken);
        foreach (var projectId in candidates)
        {
            await loops.PauseForDeployAsync(projectId, actor, now, cancellationToken);
        }

        var paused = await loops.FindDeployPausedAsync(cancellationToken);
        var counts = await LoadActiveWorkAsync(cancellationToken);
        var detail = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Reason: {reason.Trim()}";
        var renewal = renewedDeadline is { } deadline
            ? string.Create(
                CultureInfo.InvariantCulture,
                $" Drain joined by {actor}; deadline renewed to at least {deadline:O}.")
            : string.Empty;
        var live = string.Create(
            CultureInfo.InvariantCulture,
            $"{counts.ActiveRuns.Count} active run(s), {counts.ReviewerSessions.Count} reviewer session(s), {counts.DecisionClaims.Count} review decision(s) and {counts.WorkerCommands.Count} live worker command(s)");
        var message = CapMessage(paused.Count == 0
            ? $"No running project loop was paused; the claim gate blocks new work for the deploy. Still live: {live}.{renewal}{detail}"
            : $"Paused {paused.Count} project loop(s) for the deploy; {live} still live.{renewal}{detail}");

        var recorded = await drains.RecordPausedProjectsAsync(
            drainId,
            paused,
            counts.ActiveRuns.Count,
            counts.ReviewerSessions.Count,
            message,
            renewedDeadline,
            renewedDeadline is null ? null : actor,
            cancellationToken);

        // The durable pause is committed; wake the supervisor so a sleeping tick observes it.
        signal.Signal();
        events.NotifyChanged();
        return recorded;
    }

    private async Task<int> ResumeDeployPausedLoopsAsync(
        string actor,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var paused = await loops.FindDeployPausedAsync(cancellationToken);
        var resumed = 0;

        foreach (var projectId in paused)
        {
            var result = await loops.ResumeAfterDeployAsync(projectId, actor, now, cancellationToken);
            if (result.Succeeded)
            {
                resumed++;
            }
        }

        if (resumed > 0)
        {
            logger.LogInformation(
                "Resumed {Count} project loop(s) paused for a deployment (actor {Actor}).",
                resumed,
                actor);
        }

        return resumed;
    }

    private async Task<MaintenanceStatusView> BuildStatusAsync(
        Guid drainId,
        CancellationToken cancellationToken)
    {
        var row = await drains.GetAsync(drainId, cancellationToken);
        return await BuildStatusAsync(row, cancellationToken);
    }

    private async Task<MaintenanceStatusView> BuildStatusAsync(
        MaintenanceDrain? row,
        CancellationToken cancellationToken)
    {
        var counts = await LoadActiveWorkAsync(cancellationToken);
        var claimsBlocked = gate.ClaimsBlocked;

        if (row is null)
        {
            // Idle means work can be claimed. A closed gate with no row is a stranded gate, so the
            // state must say Blocked; only the separate boolean used to tell the truth.
            return claimsBlocked
                ? MaintenanceStatusView.Blocked(
                    StrandedGateMessage,
                    counts.ActiveRuns.Count,
                    counts.ReviewerSessions.Count,
                    counts.DecisionClaims.Count,
                    counts.WorkerCommands.Count,
                    counts.ActiveRuns,
                    counts.ReviewerSessions,
                    counts.DecisionClaims,
                    counts.WorkerCommands)
                : MaintenanceStatusView.Idle(
                    counts.ActiveRuns.Count,
                    counts.ReviewerSessions.Count,
                    counts.DecisionClaims.Count,
                    counts.WorkerCommands.Count,
                    counts.ActiveRuns,
                    counts.ReviewerSessions,
                    counts.DecisionClaims,
                    counts.WorkerCommands);
        }

        // The row records the projects this drain paused when it started. That snapshot stops being
        // true as soon as a resume/abort restores a loop, so the report reads the live loops and
        // keeps the durable snapshot separately as history.
        var livePausedProjectIds = await loops.FindDeployPausedAsync(cancellationToken);

        // Resumed/Aborted says the deploy ended and claims are open. If this process's gate is
        // still closed (another process finished the row, or a failed reopen left it behind), the
        // recorded outcome and the live gate contradict each other; report the gate, keep the
        // drain metadata, and let a resume/abort/restart reopen claims.
        var state = row.State.ToString();
        var message = row.Message;
        if (claimsBlocked
            && row.State is (MaintenanceDrainState.Resumed or MaintenanceDrainState.Aborted))
        {
            state = nameof(MaintenanceStatusState.Blocked);
            message = string.Create(
                CultureInfo.InvariantCulture,
                $"{FinishedDrainGateMessage} Recorded outcome: {row.Message}");
        }

        return new MaintenanceStatusView(
            state,
            row.Id,
            row.Actor,
            row.InstanceId,
            row.StartedAt,
            row.DeadlineAt,
            row.UpdatedAt,
            row.CompletedAt,
            row.ResumedAt,
            row.ResumedBy,
            message,
            claimsBlocked,
            counts.ActiveRuns.Count,
            counts.ReviewerSessions.Count,
            counts.DecisionClaims.Count,
            counts.WorkerCommands.Count,
            row.InitialActiveRunCount,
            row.InitialReviewerSessionCount,
            counts.ActiveRuns,
            counts.ReviewerSessions,
            counts.DecisionClaims,
            counts.WorkerCommands,
            livePausedProjectIds,
            MaintenanceStatusView.BuildRemainingWork(
                counts.ActiveRuns,
                counts.ReviewerSessions,
                counts.DecisionClaims,
                counts.WorkerCommands),
            row.PausedProjectIds);
    }

    private async Task<DrainCounts> LoadActiveWorkAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();

        var activeRuns = await db.Runs
            .AsNoTracking()
            .Where(run => ActiveRunStatuses.Contains(run.Status))
            .OrderBy(run => run.StartedAt)
            .ThenBy(run => run.Id)
            .Select(run => new MaintenanceActiveRun(
                run.Id,
                run.TaskId,
                run.Task.Title,
                run.Task.ProjectId,
                run.Task.Project.Name,
                run.Status,
                run.StartedAt))
            .ToListAsync(cancellationToken);

        // A supervisor claim is registered in memory before the Run row is inserted (the executor
        // resolves the project, agent and model first). Include that in-flight claim so the drain
        // cannot report Ready in the gap and let the restart kill an agent turn that has not been
        // persisted yet. The synthetic entry has no run id; BuildRemainingWork labels it as a
        // pending claim.
        if (runPool is not null && runPool.ActiveCount() > 0)
        {
            var persistedTaskIds = activeRuns.Select(run => run.TaskId).ToHashSet();
            var pendingTaskIds = runPool.ActiveTaskIds
                .Where(taskId => !persistedTaskIds.Contains(taskId))
                .Distinct()
                .ToArray();

            if (pendingTaskIds.Length > 0)
            {
                var pending = await db.TaskItems
                    .AsNoTracking()
                    .Where(task => pendingTaskIds.Contains(task.Id))
                    .Select(task => new
                    {
                        task.Id,
                        task.Title,
                        task.ProjectId,
                        ProjectName = task.Project.Name
                    })
                    .ToListAsync(cancellationToken);

                var claimedAt = time.GetUtcNow();
                foreach (var task in pending)
                {
                    activeRuns.Add(new MaintenanceActiveRun(
                        Guid.Empty,
                        task.Id,
                        task.Title,
                        task.ProjectId,
                        task.ProjectName,
                        RunStatus.Starting,
                        claimedAt));
                }

                activeRuns = activeRuns
                    .OrderBy(run => run.StartedAt)
                    .ThenBy(run => run.RunId)
                    .ThenBy(run => run.TaskId)
                    .ToList();
            }
        }

        // Mirrors the reviewer gap: the latest run succeeded, no verdict is recorded yet and no
        // decision exists. A verdict already recorded means the reviewer session ended; a run
        // waiting for the human decision is durable and does not hold the deploy. The Review row
        // itself is durable too: it only holds this deploy while a scheduler can still advance it.
        // The drain pauses every Running loop, so only a loop that is still Running or a reviewer
        // attempt a process still owns counts. A residual Review row in a stopped/paused project
        // would otherwise keep the drain waiting until the full timeout (S22) even though the next
        // app process resumes it and no current pipeline can.
        var liveAttemptRunIds = (await db.ReviewAttempts
                .AsNoTracking()
                .Where(attempt =>
                    (attempt.Status == ReviewAttemptStatus.Pending ||
                     attempt.Status == ReviewAttemptStatus.Prompted) &&
                    attempt.LeaseExpiresAt > now)
                .Select(attempt => attempt.RunId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var reviewRows = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Status == WorkItemStatus.Review)
            .Select(task => new
            {
                task.Id,
                task.Title,
                task.ProjectId,
                ProjectName = task.Project.Name,
                LoopStatus = task.Project.Loop == null
                    ? LoopStatus.Stopped
                    : task.Project.Loop.Status,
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
                            approval.Kind == ReviewSchema.DecisionKind)
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var owedReviews = reviewRows
            .Where(row => row.LatestRun is
            {
                Status: RunStatus.Succeeded,
                HasDecision: false,
                HasReview: false
            })
            .ToList();

        var reviewerSessions = owedReviews
            .Where(row => row.LoopStatus == LoopStatus.Running ||
                          liveAttemptRunIds.Contains(row.LatestRun!.Id))
            .OrderBy(row => row.Title)
            .ThenBy(row => row.Id)
            .Select(row => new MaintenanceReviewSession(
                row.Id,
                row.Title,
                row.ProjectId,
                row.ProjectName,
                row.LatestRun!.Id))
            .ToList();

        // An approve holds the durable decision claim through the merge and the worktree prune, so
        // a live claim is exactly an in-flight human/autonomous decision, integration or prune.
        // A claim whose expiry is missing or in the past is stranded, not live: the decision owner
        // is gone and the next decision may reclaim it.
        var decisionClaims = await db.TaskItems
            .AsNoTracking()
            .Where(task =>
                task.DecisionClaimToken != null &&
                task.DecisionClaimUntil != null &&
                task.DecisionClaimUntil > now)
            .OrderBy(task => task.DecisionClaimUntil)
            .ThenBy(task => task.Id)
            .Select(task => new MaintenanceDecisionClaim(
                task.Id,
                task.Title,
                task.ProjectId,
                task.Project.Name,
                task.Status,
                task.DecisionClaimUntil!.Value))
            .ToListAsync(cancellationToken);

        // A worker command can mutate a checkout, so the app-wide drain counts every non-terminal
        // row a worker can still execute. Pending follows the W2 claim rule (a future deadline, or
        // a legacy row without one); Running follows the W1 lease rule (a future lease, or a legacy
        // row the heartbeat still renews). Expired rows are ignored even if the maintenance sweep
        // has not settled them yet, so a stale row cannot strand the drain.
        var workerCommands = await db.WorkerCommands
            .AsNoTracking()
            .Where(command =>
                (command.Status == WorkerCommandStatus.Pending &&
                 (command.ExpiresAt == null || command.ExpiresAt > now)) ||
                (command.Status == WorkerCommandStatus.Running &&
                 (command.LeaseUntil == null || command.LeaseUntil > now)))
            .OrderBy(command => command.CreatedAt)
            .ThenBy(command => command.Id)
            .Select(command => new MaintenanceWorkerCommand(
                command.Id,
                command.Kind,
                command.Status,
                command.Worker.Name,
                command.ExpiresAt,
                command.LeaseUntil))
            .ToListAsync(cancellationToken);

        return new DrainCounts(activeRuns, reviewerSessions, decisionClaims, workerCommands);
    }

    private int ResolveTimeout(int? requestedSeconds)
    {
        var maximum = Math.Max(1, options.Value.MaxDrainTimeoutSeconds);
        var value = requestedSeconds ?? options.Value.DrainTimeoutSeconds;
        return Math.Clamp(value, 1, maximum);
    }

    /// <summary>
    /// Best-effort check after a failed drain write. It confirms that this process did not leave a
    /// committed drain row behind before the claim gate is reopened; an unreadable database answers
    /// false because there is no row to report either, and keeping claims blocked would otherwise
    /// outlive the failure.
    /// </summary>
    private async Task<bool> HasDrainStartedByThisInstanceAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var latest = await drains.GetLatestAsync(timeout.Token);
            return latest is
                   {
                       State: MaintenanceDrainState.Draining
                           or MaintenanceDrainState.Ready
                           or MaintenanceDrainState.TimedOut
                   }
                   && string.Equals(latest.InstanceId, instance.Id, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string BuildTimeoutMessage(
        MaintenanceDrain row,
        DrainCounts counts,
        DateTimeOffset now)
    {
        var waited = now - row.StartedAt;
        var remaining = MaintenanceStatusView.BuildRemainingWork(
            counts.ActiveRuns,
            counts.ReviewerSessions,
            counts.DecisionClaims,
            counts.WorkerCommands);

        return CapMessage(string.Create(
            CultureInfo.InvariantCulture,
            $"Drain timed out after {waited.TotalSeconds:0}s with {counts.ActiveRuns.Count} active run(s), {counts.ReviewerSessions.Count} reviewer session(s), {counts.DecisionClaims.Count} review decision(s) and {counts.WorkerCommands.Count} live worker command(s) remaining. Loops stay paused; the deploy must not restart the app. Remaining: {string.Join("; ", remaining)}"));
    }

    private static string BuildAbortMessage(
        string actor,
        int resumed,
        DrainCounts counts) =>
        CapMessage(string.Create(
            CultureInfo.InvariantCulture,
            $"Deploy aborted by {actor}; resumed {resumed} loop(s) paused for the deploy. Still reported: {counts.ActiveRuns.Count} active run(s), {counts.ReviewerSessions.Count} reviewer session(s), {counts.DecisionClaims.Count} review decision(s) and {counts.WorkerCommands.Count} live worker command(s). Remaining: {string.Join("; ", MaintenanceStatusView.BuildRemainingWork(counts.ActiveRuns, counts.ReviewerSessions, counts.DecisionClaims, counts.WorkerCommands))}"));

    /// <summary>Keeps a persisted report within the 2000-character column.</summary>
    private static string CapMessage(string message) =>
        message.Length <= MaxPersistedMessageLength
            ? message
            : message[..(MaxPersistedMessageLength - 3)] + "...";

    private sealed record DrainCounts(
        IReadOnlyList<MaintenanceActiveRun> ActiveRuns,
        IReadOnlyList<MaintenanceReviewSession> ReviewerSessions,
        IReadOnlyList<MaintenanceDecisionClaim> DecisionClaims,
        IReadOnlyList<MaintenanceWorkerCommand> WorkerCommands)
    {
        /// <summary>Every counted kind of live work must be gone before the drain can be Ready.</summary>
        public bool HasLiveWork =>
            ActiveRuns.Count > 0 ||
            ReviewerSessions.Count > 0 ||
            DecisionClaims.Count > 0 ||
            WorkerCommands.Count > 0;
    }
}
