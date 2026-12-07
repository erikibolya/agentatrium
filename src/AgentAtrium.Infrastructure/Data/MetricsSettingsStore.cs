using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and writes the single <see cref="MetricsSettings"/> row. A missing row uses the documented
/// defaults instead of inventing a threshold at the call site; an invalid update is rejected before
/// anything is written.
/// </summary>
public sealed class MetricsSettingsStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time)
{
    public async Task<MetricsSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.MetricsSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == MetricsSettings.SingletonId, cancellationToken);

        return row ?? MetricsSettings.Defaults();
    }

    /// <summary>Persists the thresholds and returns the row as re-read from the database.</summary>
    public async Task<MetricsSettingsResult> SaveAsync(
        MetricsSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        var validation = MetricsSettingsValidation.Validate(update);
        if (validation is not null)
        {
            return new MetricsSettingsResult(null, validation);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.MetricsSettings
            .SingleOrDefaultAsync(candidate => candidate.Id == MetricsSettings.SingletonId, cancellationToken);

        if (row is null)
        {
            row = new MetricsSettings { Id = MetricsSettings.SingletonId };
            db.MetricsSettings.Add(row);
        }

        row.MinCompletedTasks = update.MinCompletedTasks;
        row.LookbackDays = update.LookbackDays;
        row.SustainedWindowDays = update.SustainedWindowDays;
        row.UtilizationThresholdPercent = update.UtilizationThresholdPercent;
        row.QueueWaitThresholdMinutes = update.QueueWaitThresholdMinutes;
        row.ExtraAgents = update.ExtraAgents;
        row.AgentCostPerPeriodUsd = update.AgentCostPerPeriodUsd;
        row.ValuePerCompletedTaskUsd = update.ValuePerCompletedTaskUsd;
        row.UpdatedAt = time.GetUtcNow();
        row.UpdatedBy = MetricsSettingsActors.Human;

        await db.SaveChangesAsync(cancellationToken);

        await using var read = await factory.CreateDbContextAsync(cancellationToken);
        var saved = await read.MetricsSettings
            .AsNoTracking()
            .SingleAsync(candidate => candidate.Id == MetricsSettings.SingletonId, cancellationToken);

        return new MetricsSettingsResult(saved, null);
    }
}

/// <summary>A settings write result. The view is always the persisted row, never the request body.</summary>
public sealed record MetricsSettingsResult(MetricsSettings? Settings, string? Error)
{
    public bool Succeeded => Settings is not null && string.IsNullOrWhiteSpace(Error);
}
