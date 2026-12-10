using System.Text.Json;
using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and writes the one durable working-hours row per project. The store never caches project
/// state; the hosted scheduler and every settings write see the latest row.
/// </summary>
/// <remarks>
/// <para>
/// Saving is an idempotent upsert keyed by the unique <c>ProjectId</c>, so two administrators who
/// race the first save both end with one row. Disabling the schedule clears
/// <c>ManualOverrideUntil</c>: an off schedule has nothing to override and a later enable must not
/// inherit a stale human override.
/// </para>
/// <para>
/// The manual override is only extended while the schedule is enabled and the current instant is
/// outside every window. It never creates a schedule row for a project that has none.
/// </para>
/// </remarks>
public sealed class SupervisorScheduleStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time)
{
    /// <summary>Reads the row without creating it; a project may not have configured hours yet.</summary>
    public async Task<ProjectSupervisorSchedule?> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// Returns whether the project is currently allowed to start new work. A missing or disabled
    /// schedule is unrestricted; an enabled schedule is restricted to its windows plus an active
    /// manual override. A malformed enabled row fails closed: the schedule cannot describe a safe
    /// window, so keep-alive and platform maintenance must not start work behind it.
    /// </summary>
    public async Task<bool> IsWithinEffectiveWindowAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.ProjectId == projectId, cancellationToken);

        if (schedule is null || !schedule.Enabled)
        {
            return true;
        }

        if (schedule.Windows is null || schedule.Windows.Count == 0)
        {
            // An enabled schedule with no readable window is a configuration error, not an
            // unrestricted project. The scheduler reports it; work must not start behind it.
            return false;
        }

        if (schedule.IsManualOverrideActive(now))
        {
            return true;
        }

        try
        {
            return SupervisorScheduleCalculator.IsActiveAt(
                now,
                schedule.Windows,
                schedule.TimeZoneId);
        }
        catch (ArgumentException)
        {
            // The scheduler reports the invalid row; work must not start outside an unreadable
            // schedule. A human save repairs it.
            return false;
        }
    }

    /// <summary>
    /// Lists configured schedules for non-archived projects. A project without a row is disabled
    /// and is not returned; the scheduler has nothing to do for it.
    /// </summary>
    public async Task<IReadOnlyList<ProjectSupervisorSchedule>> ListForActiveProjectsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .Where(row => row.Project.ArchivedAt == null)
            .OrderBy(row => row.ProjectId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Persists a validated working-hours update with one upsert. The caller validates first; the
    /// store still refuses an invalid shape defensively so no unvalidated row can be written by a
    /// future caller that forgot the rules.
    /// </summary>
    public async Task<ProjectSupervisorSchedule> SaveAsync(
        Guid projectId,
        SupervisorScheduleUpdate update,
        string actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var validation = SupervisorScheduleRules.Validate(update);
        if (!validation.IsValid)
        {
            throw new ArgumentException(
                $"The working-hours update is invalid: {validation.Error}.",
                nameof(update));
        }

        var windows = update.Windows.ToList();
        var windowsJson = JsonSerializer.Serialize(windows, SupervisorScheduleJson.Options);
        var id = Guid.CreateVersion7();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProjectSupervisorSchedules"
                ("Id", "ProjectId", "Enabled", "TimeZoneId", "WindowsJson", "FinishInProgress",
                 "ManualOverrideUntil", "CreatedAt", "UpdatedAt", "UpdatedBy")
            VALUES
                ({id}, {projectId}, {update.Enabled}, {update.TimeZoneId},
                 CAST({windowsJson} AS jsonb), {update.FinishInProgress},
                 NULL, {now}, {now}, {actor})
            ON CONFLICT ("ProjectId") DO UPDATE SET
                "Enabled" = EXCLUDED."Enabled",
                "TimeZoneId" = EXCLUDED."TimeZoneId",
                "WindowsJson" = EXCLUDED."WindowsJson",
                "FinishInProgress" = EXCLUDED."FinishInProgress",
                "ManualOverrideUntil" = CASE
                    WHEN EXCLUDED."Enabled" THEN "ProjectSupervisorSchedules"."ManualOverrideUntil"
                    ELSE NULL
                END,
                "UpdatedAt" = EXCLUDED."UpdatedAt",
                "UpdatedBy" = EXCLUDED."UpdatedBy"
            """,
            cancellationToken);

        return await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .SingleAsync(row => row.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// Extends <c>ManualOverrideUntil</c> to at least <c>now + minutes</c> when the schedule is
    /// enabled and <paramref name="now"/> is outside every window. Returns true when this call
    /// wrote an override. It never creates a row for a project with no configured schedule.
    /// </summary>
    public async Task<bool> TrySetManualOverrideOutsideWindowsAsync(
        Guid projectId,
        DateTimeOffset now,
        int minutes,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (minutes <= 0)
        {
            return false;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.ProjectId == projectId, cancellationToken);
        if (schedule is null || !schedule.Enabled)
        {
            return false;
        }

        if (schedule.Windows is null || schedule.Windows.Count == 0)
        {
            return false;
        }

        bool active;
        try
        {
            active = SupervisorScheduleCalculator.IsActiveAt(
                now,
                schedule.Windows,
                schedule.TimeZoneId);
        }
        catch (ArgumentException)
        {
            // A row with an unreadable timezone cannot describe a window; do not invent an
            // override for it. The settings panel and scheduler report the validation problem.
            return false;
        }

        if (active)
        {
            return false;
        }

        var until = now.AddMinutes(minutes);
        if (schedule.ManualOverrideUntil is { } existing && existing > until)
        {
            until = existing;
        }

        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ProjectSupervisorSchedules"
            SET "ManualOverrideUntil" = {until},
                "UpdatedAt" = {now},
                "UpdatedBy" = {actor}
            WHERE "ProjectId" = {projectId}
              AND "Enabled" = TRUE
            """,
            cancellationToken);

        return rows == 1;
    }

    /// <summary>
    /// Clears an override after an explicit human Pause or Stop. A missing row or an already clear
    /// override is a no-op.
    /// </summary>
    public async Task<bool> ClearManualOverrideAsync(
        Guid projectId,
        DateTimeOffset now,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ProjectSupervisorSchedules"
            SET "ManualOverrideUntil" = NULL,
                "UpdatedAt" = {now},
                "UpdatedBy" = {actor}
            WHERE "ProjectId" = {projectId}
              AND "ManualOverrideUntil" IS NOT NULL
            """,
            cancellationToken);

        return rows == 1;
    }

    /// <summary>The current instant from the injected clock, exposed for convenience tests.</summary>
    public DateTimeOffset UtcNow => time.GetUtcNow();
}
