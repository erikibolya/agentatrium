using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>The durable supervisor settings as the board and the worker read them.</summary>
public sealed record SupervisorSettingsView(
    int MaxConcurrentRuns,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

/// <summary>
/// Result of writing one durable supervisor setting. A failed write always carries a message a
/// human can read and never changes the row.
/// </summary>
public sealed record SupervisorSettingsResult(
    bool Succeeded,
    SupervisorSettingsView? Settings,
    string? Message)
{
    public static SupervisorSettingsResult Success(SupervisorSettingsView settings) =>
        new(true, settings, null);

    public static SupervisorSettingsResult Failure(string message) =>
        new(false, null, message);
}

/// <summary>
/// Reads and writes the single <see cref="SupervisorSettings"/> row. The store is stateless and
/// every call opens its own context, so a restarted service provider reads the same persisted
/// value; the worker calls <see cref="GetAsync"/> on each wake so a change applies on the next
/// tick without a process restart.
/// </summary>
public sealed class SupervisorSettingsStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IOptions<SupervisorOptions> options,
    ILogger<SupervisorSettingsStore>? logger = null)
{
    /// <summary>
    /// Reads the effective setting. A missing row uses the configured fallback
    /// (<c>Supervisor:MaxConcurrentRuns</c>, default 2); a legacy out-of-range row is clamped so a
    /// repaired database cannot stop the worker.
    /// </summary>
    public async Task<SupervisorSettingsView> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var row = await db.SupervisorSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(
                settings => settings.Id == SupervisorConcurrencyLimits.SingletonId,
                cancellationToken);

        if (row is null)
        {
            return new SupervisorSettingsView(
                SupervisorConcurrencyLimits.Normalize(options.Value.MaxConcurrentRuns),
                null,
                null);
        }

        if (!SupervisorConcurrencyLimits.IsValid(row.MaxConcurrentRuns))
        {
            logger?.LogWarning(
                "Durable supervisor MaxConcurrentRuns {Limit} is outside {Min}..{Max}; using {Normalized}.",
                row.MaxConcurrentRuns,
                SupervisorConcurrencyLimits.Min,
                SupervisorConcurrencyLimits.Max,
                SupervisorConcurrencyLimits.Normalize(row.MaxConcurrentRuns));
        }

        return new SupervisorSettingsView(
            SupervisorConcurrencyLimits.Normalize(row.MaxConcurrentRuns),
            row.UpdatedAt,
            row.UpdatedBy);
    }

    /// <summary>Reads only the effective limit, which is what the worker needs on each wake.</summary>
    public async Task<int> GetMaxConcurrentRunsAsync(CancellationToken cancellationToken = default) =>
        (await GetAsync(cancellationToken)).MaxConcurrentRuns;

    /// <summary>
    /// Validates and persists the limit. The row is created on the first successful write; an
    /// invalid value returns <see cref="SupervisorSettingsResult.Failure"/> without touching the
    /// database.
    /// </summary>
    public async Task<SupervisorSettingsResult> SetMaxConcurrentRunsAsync(
        int maxConcurrentRuns,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!SupervisorConcurrencyLimits.IsValid(maxConcurrentRuns))
        {
            return SupervisorSettingsResult.Failure(
                SupervisorConcurrencyLimits.ValidationMessage(maxConcurrentRuns));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.SupervisorSettings.SingleOrDefaultAsync(
            settings => settings.Id == SupervisorConcurrencyLimits.SingletonId,
            cancellationToken);

        var now = time.GetUtcNow();
        if (row is null)
        {
            row = new SupervisorSettings
            {
                Id = SupervisorConcurrencyLimits.SingletonId,
                MaxConcurrentRuns = maxConcurrentRuns,
                UpdatedAt = now,
                UpdatedBy = actor
            };
            db.SupervisorSettings.Add(row);
        }
        else
        {
            row.MaxConcurrentRuns = maxConcurrentRuns;
            row.UpdatedAt = now;
            row.UpdatedBy = actor;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation(
            "Supervisor MaxConcurrentRuns changed to {Limit} by {Actor}.",
            maxConcurrentRuns,
            actor);

        return SupervisorSettingsResult.Success(
            new SupervisorSettingsView(row.MaxConcurrentRuns, row.UpdatedAt, row.UpdatedBy));
    }
}
