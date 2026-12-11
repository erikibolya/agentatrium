using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Data;

public sealed class DatabaseInitializer(
    IDbContextFactory<AtriumDbContext> factory,
    IConfiguration configuration,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Deployment-specific seed values are validated before any database work. A malformed
        // model reference or blank agent name must stop startup with a clear message instead of
        // being logged as an unavailable database and silently seeding the local defaults.
        var seedOptions = AtriumSeedOptions.FromConfiguration(configuration);

        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            await AtriumSeeder.SeedAsync(db, seedOptions, cancellationToken);
            logger.LogInformation("AgentAtrium database is ready.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Start with the schema the process was built for, or do not start at all. Swallowing
            // this exception used to leave the host healthy on an old schema, so a failed
            // migration looked like a successful deploy. The container restart policy retries a
            // genuinely transient database outage; a broken migration stays visible instead of
            // being hidden behind a static /api/health response.
            logger.LogCritical(
                ex,
                "AgentAtrium database initialization failed; refusing to start with an unverified schema.");
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
