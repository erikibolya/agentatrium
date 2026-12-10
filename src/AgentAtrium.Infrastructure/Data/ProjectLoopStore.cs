using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and mutates the durable supervisor loop row for a project. Creation is idempotent: the
/// insert uses <c>ON CONFLICT ("ProjectId") DO NOTHING</c>, so two supervisors that race for the
/// same project both end up with the one row the unique index allows.
/// </summary>
/// <remarks>
/// <para>
/// The store never tracks an entity across calls. <see cref="GetOrCreateAsync"/> returns a
/// <b>detached</b> row and every transition is a conditional UPDATE keyed by the status the store
/// just read, so a caller can never overwrite a transition another actor committed first. Reload
/// the row after a transition (or use the returned row) to observe the persisted state.
/// </para>
/// <para>
/// Human transitions are <see cref="StartAsync"/> (Stopped → Running), <see cref="PauseAsync"/>
/// (Running → Paused), <see cref="ResumeAsync"/> (Paused → Running) and <see cref="StopAsync"/>
/// (Running or Paused → Stopped). The supervisor's own queue-empty stop remains
/// <see cref="TryStopAsync"/>, which only matches a still-Running row.
/// </para>
/// </remarks>
public sealed class ProjectLoopStore
{
    /// <summary>The wall-clock budget used when no explicit duration is configured.</summary>
    public static readonly TimeSpan DefaultMaxLoopDuration = TimeSpan.FromHours(8);

    /// <summary>Longest actor the durable loop row accepts; shared with the deploy drain.</summary>
    public const int MaxActorLength = 32;

    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly TimeProvider _time;
    private readonly TimeSpan _maxLoopDuration;

    public ProjectLoopStore(IDbContextFactory<AtriumDbContext> factory, TimeProvider time)
        : this(factory, time, DefaultMaxLoopDuration)
    {
    }

    /// <param name="maxLoopDuration">
    /// Wall-clock budget for a started loop. The application binds it from
    /// <c>Supervisor:MaxLoopHours</c>; tests may shorten it.
    /// </param>
    public ProjectLoopStore(
        IDbContextFactory<AtriumDbContext> factory,
        TimeProvider time,
        TimeSpan maxLoopDuration)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(time);

        if (maxLoopDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLoopDuration),
                maxLoopDuration,
                "The loop duration must be positive.");
        }

        _factory = factory;
        _time = time;
        _maxLoopDuration = maxLoopDuration;
    }

    /// <summary>The wall-clock budget applied by <see cref="StartAsync"/>.</summary>
    public TimeSpan MaxLoopDuration => _maxLoopDuration;

    /// <summary>
    /// Returns the loop row for <paramref name="projectId"/>, inserting a Stopped row first when
    /// none exists.
    /// </summary>
    /// <returns>
    /// A <b>detached</b> entity. The context that read it is disposed before this method returns,
    /// so mutating the result and expecting an automatic save loses the change. Reload the row
    /// after a transition to observe it.
    /// </returns>
    public async Task<ProjectLoop> GetOrCreateAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);

        // One statement under READ COMMITTED: the loser of a race blocks on the unique index and
        // then does nothing, so no exception and no duplicate row. The following read always sees
        // the row because the conflicting insert committed before it is released.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProjectLoops" ("Id", "ProjectId", "Status", "UpdatedAt", "UpdatedBy")
            VALUES ({Guid.CreateVersion7()}, {projectId}, {LoopStatus.Stopped.ToString()}, {_time.GetUtcNow()}, {ProjectLoopActors.Supervisor})
            ON CONFLICT ("ProjectId") DO NOTHING
            """,
            cancellationToken);

        return await db.ProjectLoops
            .AsNoTracking()
            .SingleAsync(x => x.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// Reads the loop row without creating one. This is the read-only path for the MCP surface:
    /// a project that has never run has no row, and reading it must not write one.
    /// </summary>
    public async Task<ProjectLoop?> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);

        return await db.ProjectLoops
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// Starts a <see cref="LoopStatus.Stopped"/> loop: sets <c>StartedAt</c>,
    /// <c>DeadlineAt = now + MaxLoopDuration</c>, clears the stop reason/detail, resets the
    /// heartbeat, and records the actor and time.
    /// </summary>
    /// <returns>
    /// <see cref="ProjectLoopTransitionOutcome.Changed"/> on success;
    /// <see cref="ProjectLoopTransitionOutcome.InvalidState"/> when the loop was not Stopped;
    /// <see cref="ProjectLoopTransitionOutcome.Conflict"/> when another actor changed it first.
    /// </returns>
    public Task<ProjectLoopTransitionResult> StartAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);
        var deadline = now + _maxLoopDuration;

        return ApplyAsync(
            projectId,
            [LoopStatus.Stopped],
            async _ =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await StartLoopAsync(db, projectId, actor, now, deadline, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Starts a <see cref="LoopStatus.Stopped"/> loop and records the platform-maintenance recovery
    /// audit row in the same database transaction. A crash can therefore never leave a Running loop
    /// without its recovery evidence, and a failed audit insert rolls the transition back.
    /// </summary>
    /// <remarks>
    /// The audit key is expected to be derived from the pre-start loop state. A key that already
    /// exists is a no-op for the audit insert (another app instance recorded it) but the loop still
    /// starts, so a retried tick stays idempotent.
    /// </remarks>
    public Task<ProjectLoopTransitionResult> StartWithAuditAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        PlatformMaintenanceAction audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentException.ThrowIfNullOrWhiteSpace(audit.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(audit.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(audit.IdempotencyKey);
        if (audit.ProjectId != projectId)
        {
            throw new ArgumentException(
                "The audit row must belong to the loop's project.",
                nameof(audit));
        }

        actor = ValidateActor(actor);
        var deadline = now + _maxLoopDuration;

        return ApplyAsync(
            projectId,
            [LoopStatus.Stopped],
            async _ =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                // Production enables Npgsql transient-failure retries, so a user-initiated
                // transaction must run through the execution strategy. The conditional UPDATE and
                // the ON CONFLICT audit insert are both safe to replay.
                var strategy = db.Database.CreateExecutionStrategy();
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                    var affected = await StartLoopAsync(db, projectId, actor, now, deadline, cancellationToken);
                    if (affected == 1)
                    {
                        await RecordRecoveryAuditAsync(db, audit, cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return affected;
                });
            },
            cancellationToken);
    }

    private static Task<int> StartLoopAsync(
        AtriumDbContext db,
        Guid projectId,
        string actor,
        DateTimeOffset now,
        DateTimeOffset deadline,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ProjectLoops"
            SET "Status" = {LoopStatus.Running.ToString()},
                "StartedAt" = {now},
                "DeadlineAt" = {deadline},
                "StopReason" = NULL,
                "StopDetail" = NULL,
                "LastHeartbeatAt" = NULL,
                "UpdatedAt" = {now},
                "UpdatedBy" = {actor}
            WHERE "ProjectId" = {projectId}
              AND "Status" = {LoopStatus.Stopped.ToString()}
            """,
            cancellationToken);

    private static Task RecordRecoveryAuditAsync(
        AtriumDbContext db,
        PlatformMaintenanceAction audit,
        CancellationToken cancellationToken) =>
        // One statement under the same transaction as the loop UPDATE. ON CONFLICT keeps a
        // duplicate key from a concurrent instance from aborting the transition.
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "PlatformMaintenanceActions"
                ("Id", "Kind", "ProjectId", "WorkerId", "WorkerCommandId", "Reason", "Detail", "IdempotencyKey", "CreatedAt")
            VALUES ({audit.Id}, {audit.Kind}, {audit.ProjectId}, NULL, NULL, {audit.Reason}, {audit.Detail}, {audit.IdempotencyKey}, {audit.CreatedAt})
            ON CONFLICT ("IdempotencyKey") DO NOTHING
            """,
            cancellationToken);

    /// <summary>
    /// Pauses a <see cref="LoopStatus.Running"/> loop. The deadline is kept so a later resume can
    /// shift it by the paused duration; the reason becomes
    /// <see cref="LoopStopReason.PausedByHuman"/> and the actor/time are recorded.
    /// </summary>
    public Task<ProjectLoopTransitionResult> PauseAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return ApplyAsync(
            projectId,
            [LoopStatus.Running],
            async _ =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Paused.ToString()},
                        "StopReason" = {LoopStopReason.PausedByHuman.ToString()},
                        "StopDetail" = {$"Paused by {actor}."},
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Running.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Resumes a <see cref="LoopStatus.Paused"/> loop. Time spent paused does not consume the
    /// wall-clock budget: the deadline is shifted forward by the paused duration (the time since
    /// <see cref="ProjectLoop.UpdatedAt"/> was written by the pause). When the row has no deadline,
    /// one is set to <c>now + MaxLoopDuration</c>. The stop reason/detail are cleared and the
    /// actor/time are recorded.
    /// </summary>
    public async Task<ProjectLoopTransitionResult> ResumeAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return await ApplyAsync(
            projectId,
            [LoopStatus.Paused],
            async current =>
            {
                var deadline = ResumeDeadline(current, now, _maxLoopDuration);
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Running.ToString()},
                        "DeadlineAt" = {deadline},
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Paused.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Pauses a <see cref="LoopStatus.Running"/> loop because the project's working-hours schedule
    /// reached the end of a window. The deadline is kept so the next window's resume can shift it
    /// by the paused duration. Only new claims stop; in-flight runs and reviewers finish. The
    /// reason is <see cref="LoopStopReason.PausedBySchedule"/> and the actor/time are recorded.
    /// </summary>
    public Task<ProjectLoopTransitionResult> PauseByScheduleAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return ApplyAsync(
            projectId,
            [LoopStatus.Running],
            async _ =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Paused.ToString()},
                        "StopReason" = {LoopStopReason.PausedBySchedule.ToString()},
                        "StopDetail" = {"Outside working hours; in-flight runs and reviews finish before the loop resumes at the next window."},
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Running.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Resumes a <see cref="LoopStatus.Paused"/> loop but only when its reason is
    /// <see cref="LoopStopReason.PausedBySchedule"/>. A human pause, a deploy pause and every
    /// safety stop are never overridden by the working-hours scheduler.
    /// </summary>
    public Task<ProjectLoopTransitionResult> ResumeByScheduleAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return ApplyAsync(
            projectId,
            [LoopStatus.Paused],
            async current =>
            {
                if (current.StopReason != LoopStopReason.PausedBySchedule)
                {
                    return 0;
                }

                var deadline = ResumeDeadline(current, now, _maxLoopDuration);
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Running.ToString()},
                        "DeadlineAt" = {deadline},
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Paused.ToString()}
                      AND "StopReason" = {LoopStopReason.PausedBySchedule.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Pauses a <see cref="LoopStatus.Running"/> loop for an app deployment. The reason is
    /// <see cref="LoopStopReason.PausedForDeploy"/> so a later process can tell this pause from a
    /// human pause and resume it after the new image is healthy.
    /// </summary>
    public Task<ProjectLoopTransitionResult> PauseForDeployAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return ApplyAsync(
            projectId,
            [LoopStatus.Running],
            async _ =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Paused.ToString()},
                        "StopReason" = {LoopStopReason.PausedForDeploy.ToString()},
                        "StopDetail" = {$"Paused for an app deploy by {actor}."},
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Running.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Resumes a <see cref="LoopStatus.Paused"/> loop, but only when it carries
    /// <see cref="LoopStopReason.PausedForDeploy"/>. A human pause is never overridden by the
    /// deployment startup path.
    /// </summary>
    public Task<ProjectLoopTransitionResult> ResumeAfterDeployAsync(
        Guid projectId,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);

        return ApplyAsync(
            projectId,
            [LoopStatus.Paused],
            async current =>
            {
                if (current.StopReason != LoopStopReason.PausedForDeploy)
                {
                    return 0;
                }

                var deadline = ResumeDeadline(current, now, _maxLoopDuration);
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Running.ToString()},
                        "DeadlineAt" = {deadline},
                        "StopReason" = NULL,
                        "StopDetail" = NULL,
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {LoopStatus.Paused.ToString()}
                      AND "StopReason" = {LoopStopReason.PausedForDeploy.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Returns the project ids whose loop is Running or paused by an unfinished deploy. The drain
    /// pauses the Running ones and keeps the already-deploy-paused ones in its report.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> FindDrainCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectLoops
            .AsNoTracking()
            .Where(loop => loop.Status == LoopStatus.Running
                || (loop.Status == LoopStatus.Paused
                    && loop.StopReason == LoopStopReason.PausedForDeploy))
            .OrderBy(loop => loop.ProjectId)
            .Select(loop => loop.ProjectId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the project ids whose loop is paused by a deployment drain, including loops left
    /// behind by a drain row that never finished (for example a crash before the resume).
    /// </summary>
    public async Task<IReadOnlyList<Guid>> FindDeployPausedAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectLoops
            .AsNoTracking()
            .Where(loop => loop.Status == LoopStatus.Paused
                && loop.StopReason == LoopStopReason.PausedForDeploy)
            .OrderBy(loop => loop.ProjectId)
            .Select(loop => loop.ProjectId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Stops a Running or Paused loop with <see cref="LoopStopReason.StoppedByHuman"/> and the
    /// supplied human-readable <paramref name="detail"/>. The start time and deadline are kept as
    /// history and the actor/time are recorded.
    /// </summary>
    public Task<ProjectLoopTransitionResult> StopAsync(
        Guid projectId,
        string actor,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        actor = ValidateActor(actor);
        ArgumentNullException.ThrowIfNull(detail);

        return ApplyAsync(
            projectId,
            [LoopStatus.Running, LoopStatus.Paused],
            async current =>
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                return await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "ProjectLoops"
                    SET "Status" = {LoopStatus.Stopped.ToString()},
                        "StopReason" = {LoopStopReason.StoppedByHuman.ToString()},
                        "StopDetail" = {detail},
                        "UpdatedAt" = {now},
                        "UpdatedBy" = {actor}
                    WHERE "ProjectId" = {projectId}
                      AND "Status" = {current.Status.ToString()}
                    """,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Stops a <see cref="LoopStatus.Running"/> loop with <paramref name="reason"/> and
    /// <paramref name="detail"/>, recording <paramref name="now"/> and the supervisor actor.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this call moved the row from Running to Stopped;
    /// <see langword="false"/> when the row was already stopped or paused, when it does not exist,
    /// or when another writer changed it first.
    /// </returns>
    /// <remarks>
    /// The transition is a single conditional UPDATE (<c>WHERE "Status" = 'Running'</c>), so it is
    /// idempotent: a second call changes nothing. A human transition committed first is never
    /// overwritten; the supervisor never overwrites a row that is no longer Running. The update is
    /// deliberately not expressed through the detached entity from
    /// <see cref="GetOrCreateAsync"/>; reload the row afterwards.
    /// </remarks>
    public async Task<bool> TryStopAsync(
        Guid projectId,
        LoopStopReason reason,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);

        var affected = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ProjectLoops"
            SET "Status" = {LoopStatus.Stopped.ToString()},
                "StopReason" = {reason.ToString()},
                "StopDetail" = {detail},
                "UpdatedAt" = {now},
                "UpdatedBy" = {ProjectLoopActors.Supervisor}
            WHERE "ProjectId" = {projectId}
              AND "Status" = {LoopStatus.Running.ToString()}
            """,
            cancellationToken);

        return affected == 1;
    }

    /// <summary>
    /// Reads the row, refuses states outside <paramref name="allowed"/>, and then runs a
    /// conditional UPDATE keyed by the status that was read. A zero-row update means another actor
    /// won the race, not that the transition should be retried silently.
    /// </summary>
    private async Task<ProjectLoopTransitionResult> ApplyAsync(
        Guid projectId,
        LoopStatus[] allowed,
        Func<ProjectLoop, Task<int>> update,
        CancellationToken cancellationToken)
    {
        var current = await GetOrCreateAsync(projectId, cancellationToken);
        if (!allowed.Contains(current.Status))
        {
            return new ProjectLoopTransitionResult(
                ProjectLoopTransitionOutcome.InvalidState,
                current);
        }

        var affected = await update(current);
        var after = await ReadAsync(projectId, cancellationToken) ?? current;

        return new ProjectLoopTransitionResult(
            affected == 1
                ? ProjectLoopTransitionOutcome.Changed
                : ProjectLoopTransitionOutcome.Conflict,
            after);
    }

    private async Task<ProjectLoop?> ReadAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectLoops
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.ProjectId == projectId, cancellationToken);
    }

    private static string ValidateActor(string actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var trimmed = actor.Trim();

        if (trimmed.Length > MaxActorLength)
        {
            throw new ArgumentException(
                $"The actor must be at most {MaxActorLength} characters.",
                nameof(actor));
        }

        return trimmed;
    }

    /// <summary>
    /// Resume keeps the remaining running budget: the original deadline moves forward by the time
    /// spent paused. A row without a deadline starts a fresh budget. All time comes from the
    /// caller's clock so tests are deterministic.
    /// </summary>
    private static DateTimeOffset ResumeDeadline(
        ProjectLoop loop,
        DateTimeOffset now,
        TimeSpan maxLoopDuration)
    {
        if (loop.DeadlineAt is not { } deadline)
        {
            return now + maxLoopDuration;
        }

        var pausedFor = now - loop.UpdatedAt;
        if (pausedFor < TimeSpan.Zero)
        {
            pausedFor = TimeSpan.Zero;
        }

        return deadline + pausedFor;
    }
}
