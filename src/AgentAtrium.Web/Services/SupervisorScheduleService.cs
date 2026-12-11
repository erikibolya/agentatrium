using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>Bounded timer and manual-override settings for the project working hours.</summary>
public sealed class SupervisorScheduleOptions
{
    public const string SectionName = "SupervisorSchedule";

    /// <summary>How often the schedule pass runs. Default 45 seconds.</summary>
    public int PollSeconds { get; set; } = 45;

    /// <summary>Delay before the first pass so startup recovery and migrations settle. Default 10.</summary>
    public int InitialDelaySeconds { get; set; } = 10;

    /// <summary>
    /// How long a human Start or Run now outside the configured windows keeps the loop running
    /// before the schedule may pause it again. Default 60 minutes.
    /// </summary>
    public int ManualOverrideMinutes { get; set; } = 60;
}

/// <summary>What one schedule pass did. The counts are diagnostics, not durable state.</summary>
public sealed record SupervisorScheduleTickResult(
    int Checked,
    int Started,
    int Paused,
    int Resumed,
    bool Skipped)
{
    public static SupervisorScheduleTickResult Skip { get; } = new(0, 0, 0, 0, Skipped: true);
}

/// <summary>
/// Applies each project's working hours to the durable loop row. It is a deterministic database
/// poll, never a model call: inside an enabled window it starts a stopped loop that has work, and
/// outside every window it pauses a running loop with
/// <see cref="LoopStopReason.PausedBySchedule"/>. The pause only stops new claims; runs and reviews
/// already in flight finish. There is no kill switch in this phase.
/// </summary>
/// <remarks>
/// <para>
/// The service never overrides a human pause/stop, a deploy pause, a budget, repeated-failure or
/// no-progress stop. It also refuses to act while the deployment drain blocks claims or while this
/// app instance is a passive supervisor. A disabled schedule releases its own pause so turning the
/// schedule off cannot strand a project.
/// </para>
/// <para>
/// A human Start/Run now outside the windows writes a bounded
/// <see cref="ProjectSupervisorSchedule.ManualOverrideUntil"/>; while it is in the future the
/// schedule treats the project as inside a window for the pause decision. All transitions use the
/// existing conditional loop-store methods, so a concurrent human action wins.
/// </para>
/// </remarks>
public sealed class SupervisorScheduleService(
    SupervisorScheduleStore schedules,
    ProjectLoopStore loops,
    ITaskQueue queue,
    IDbContextFactory<AtriumDbContext> factory,
    SupervisorSignal signal,
    SupervisorEvents events,
    IOptions<SupervisorScheduleOptions> options,
    TimeProvider time,
    ILogger<SupervisorScheduleService> logger,
    MaintenanceGate? maintenance = null,
    SupervisorLeaseService? lease = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (settings.InitialDelaySeconds > 0)
        {
            await Task.Delay(
                TimeSpan.FromSeconds(settings.InitialDelaySeconds),
                time,
                stoppingToken);
        }

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)),
            time);

        do
        {
            await TryRunTickAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task TryRunTickAsync(CancellationToken stoppingToken)
    {
        try
        {
            var result = await RunOnceAsync(stoppingToken);
            if (result.Started > 0 || result.Paused > 0 || result.Resumed > 0)
            {
                logger.LogInformation(
                    "Working hours checked {Checked} project(s), started {Started}, paused {Paused} and resumed {Resumed} loop(s).",
                    result.Checked,
                    result.Started,
                    result.Paused,
                    result.Resumed);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A database outage or a malformed legacy row must not kill the host. The next tick
            // retries; every transition is conditional and durable.
            logger.LogError(
                ex,
                "The working-hours schedule pass failed; the host stays alive and retries on the next timer tick.");
        }
    }

    /// <summary>
    /// Runs one schedule pass. Public so a test or a host-only tick can drive it without a timer.
    /// </summary>
    public async Task<SupervisorScheduleTickResult> RunOnceAsync(
        CancellationToken cancellationToken = default)
    {
        // A deployment drain already owns loop state: do not start or pause anything until it
        // ends. The durable loops are paused by the drain as PausedForDeploy, which this service
        // never resumes anyway.
        if (maintenance?.ClaimsBlocked == true)
        {
            return SupervisorScheduleTickResult.Skip;
        }

        // Only the active supervisor schedules. A passive app instance may serve the UI but must
        // not race the owner for a loop transition.
        if (lease is { IsOwner: false })
        {
            return SupervisorScheduleTickResult.Skip;
        }

        var now = time.GetUtcNow();
        var configured = await schedules.ListForActiveProjectsAsync(cancellationToken);
        var started = 0;
        var paused = 0;
        var resumed = 0;

        foreach (var schedule in configured)
        {
            var loop = await loops.GetAsync(schedule.ProjectId, cancellationToken);
            var status = loop?.Status ?? LoopStatus.Stopped;
            var reason = loop?.StopReason;

            if (!schedule.Enabled)
            {
                // Turning the schedule off releases only its own pause. A human or deploy pause
                // and every safety stop remain untouched.
                if (status == LoopStatus.Paused && reason == LoopStopReason.PausedBySchedule &&
                    await TryResumeAsync(schedule.ProjectId, now, cancellationToken))
                {
                    resumed++;
                }

                continue;
            }

            if (schedule.Windows is null || schedule.Windows.Count == 0)
            {
                logger.LogWarning(
                    "Project {ProjectId} has working hours enabled without any window; the schedule left its loop untouched.",
                    schedule.ProjectId);
                continue;
            }

            bool active;
            try
            {
                active = SupervisorScheduleCalculator.IsActiveAt(
                    now,
                    schedule.Windows,
                    schedule.TimeZoneId);
            }
            catch (ArgumentException ex)
            {
                logger.LogWarning(
                    ex,
                    "Project {ProjectId} has unreadable working hours; the schedule left its loop untouched.",
                    schedule.ProjectId);
                continue;
            }

            var effective = active || schedule.IsManualOverrideActive(now);
            if (effective)
            {
                if (status == LoopStatus.Paused && reason == LoopStopReason.PausedBySchedule)
                {
                    if (await TryResumeAsync(schedule.ProjectId, now, cancellationToken))
                    {
                        resumed++;
                    }

                    continue;
                }

                // Only a stopped loop with no safety stop may be started, and only when its next
                // tick has a branch that can progress. A human stop, budget, deadline, repeated
                // failure or no-progress stop is a deliberate attention state.
                if (status == LoopStatus.Stopped &&
                    (reason is null or LoopStopReason.QueueEmpty) &&
                    await ProjectWorkAvailability.HasProgressableWorkAsync(
                        factory,
                        queue,
                        schedule.ProjectId,
                        now,
                        cancellationToken))
                {
                    var result = await loops.StartAsync(
                        schedule.ProjectId,
                        ProjectLoopActors.Scheduler,
                        now,
                        cancellationToken);
                    if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
                    {
                        started++;
                        logger.LogInformation(
                            "Working hours started project {ProjectId} inside its window.",
                            schedule.ProjectId);
                    }
                }

                continue;
            }

            // Outside every window. Only a Running loop is paused; an already-schedule-paused loop
            // is a no-op. In-flight runs and reviewers are not cancelled: the pause stops new
            // claims and the current pipelines finish.
            if (status == LoopStatus.Running)
            {
                var result = await loops.PauseByScheduleAsync(
                    schedule.ProjectId,
                    ProjectLoopActors.Scheduler,
                    now,
                    cancellationToken);
                if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
                {
                    paused++;
                    logger.LogInformation(
                        "Working hours paused project {ProjectId} outside its window; in-flight work will finish.",
                        schedule.ProjectId);
                }
            }
        }

        if (started > 0 || paused > 0 || resumed > 0)
        {
            // The row is durable before the worker is woken, so the next tick sees the new state.
            signal.Signal();
            events.NotifyChanged();
        }

        return new SupervisorScheduleTickResult(configured.Count, started, paused, resumed, Skipped: false);
    }

    private async Task<bool> TryResumeAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = await loops.ResumeByScheduleAsync(
            projectId,
            ProjectLoopActors.Scheduler,
            now,
            cancellationToken);
        if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
        {
            logger.LogInformation(
                "Working hours resumed project {ProjectId} inside its window.",
                projectId);
            return true;
        }

        return false;
    }
}
