using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and writes the durable deployment-drain rows. The newest row is the one the maintenance
/// status endpoint and the next app process read; state transitions are conditional so two
/// deployers cannot both declare the drain ready/aborted.
/// </summary>
public sealed class MaintenanceDrainStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time)
{
    /// <summary>Inserts a new Draining row. The caller pauses loops after the row exists.</summary>
    public async Task<MaintenanceDrain> CreateAsync(
        string actor,
        string instanceId,
        DateTimeOffset now,
        DateTimeOffset deadline,
        int activeRunCount,
        int reviewerSessionCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        var row = new MaintenanceDrain
        {
            Id = Guid.CreateVersion7(),
            State = MaintenanceDrainState.Draining,
            Actor = actor,
            InstanceId = instanceId,
            StartedAt = now,
            DeadlineAt = deadline,
            UpdatedAt = now,
            InitialActiveRunCount = activeRunCount,
            InitialReviewerSessionCount = reviewerSessionCount,
            PausedProjectIds = []
        };

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.MaintenanceDrains.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return row;
    }

    /// <summary>The newest drain row, or null when the app has never drained.</summary>
    public async Task<MaintenanceDrain?> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.MaintenanceDrains
            .AsNoTracking()
            .OrderByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<MaintenanceDrain?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.MaintenanceDrains
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == id, cancellationToken);
    }

    /// <summary>
    /// Records the project ids this drain paused and the initial report counts. A repeated drain
    /// request that joins a still-Draining row also passes <paramref name="renewedDeadline"/> and
    /// <paramref name="renewedBy"/>: the deadline is extended (never shortened) and the joining
    /// actor is recorded, so a retry does not inherit a stranded attempt's expired budget.
    /// Returns false when the row is no longer Draining; the caller must then open a fresh attempt
    /// instead of reviving a finished one.
    /// </summary>
    public async Task<bool> RecordPausedProjectsAsync(
        Guid id,
        IReadOnlyList<Guid> projectIds,
        int activeRunCount,
        int reviewerSessionCount,
        string? message,
        DateTimeOffset? renewedDeadline = null,
        string? renewedBy = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.MaintenanceDrains.SingleAsync(candidate => candidate.Id == id, cancellationToken);

        if (renewedDeadline is { } deadline)
        {
            // A row another waiter or process already finished must not be revived with a new
            // actor and deadline; the coordinator opens a fresh drain instead.
            if (row.State != MaintenanceDrainState.Draining)
            {
                return false;
            }

            // A retried deploy may request a shorter budget than the drain already has; the
            // effective budget is max(existing, now + requested timeout).
            row.DeadlineAt = deadline > row.DeadlineAt ? deadline : row.DeadlineAt;
            if (!string.IsNullOrWhiteSpace(renewedBy))
            {
                row.Actor = renewedBy;
            }
        }

        row.PausedProjectIds = projectIds.ToList();
        row.InitialActiveRunCount = activeRunCount;
        row.InitialReviewerSessionCount = reviewerSessionCount;
        row.Message = message;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Moves a row from one of <paramref name="expectedStates"/> to <paramref name="state"/>.
    /// Returns false when another writer already moved it, so a timeout cannot overwrite a ready
    /// report and a resume cannot overwrite an abort.
    /// </summary>
    public async Task<bool> TryTransitionAsync(
        Guid id,
        MaintenanceDrainState[] expectedStates,
        MaintenanceDrainState state,
        DateTimeOffset now,
        string? message,
        string? resumedBy = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var affected = await db.MaintenanceDrains
            .Where(row => row.Id == id && expectedStates.Contains(row.State))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.State, state)
                    .SetProperty(row => row.UpdatedAt, now)
                    .SetProperty(row => row.Message, message)
                    .SetProperty(
                        row => row.CompletedAt,
                        row => state == MaintenanceDrainState.Draining ? row.CompletedAt : now)
                    .SetProperty(
                        row => row.ResumedAt,
                        row => state == MaintenanceDrainState.Resumed
                            || state == MaintenanceDrainState.Aborted
                            ? now
                            : row.ResumedAt)
                    .SetProperty(
                        row => row.ResumedBy,
                        row => state == MaintenanceDrainState.Resumed
                            || state == MaintenanceDrainState.Aborted
                            ? resumedBy
                            : row.ResumedBy),
                cancellationToken);

        return affected == 1;
    }

    /// <summary>
    /// Sets the resume fields and the state in one save. Used when a new process resumes the loops
    /// of a drain whose old process ended (ready, timeout or crash mid-drain).
    /// </summary>
    public async Task MarkResumedAsync(
        Guid id,
        string resumedBy,
        DateTimeOffset now,
        string? message,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.MaintenanceDrains.SingleOrDefaultAsync(
            candidate => candidate.Id == id,
            cancellationToken);
        if (row is null)
        {
            return;
        }

        row.State = MaintenanceDrainState.Resumed;
        row.ResumedAt = now;
        row.ResumedBy = resumedBy;
        row.CompletedAt ??= now;
        row.Message = message ?? row.Message;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }
}
