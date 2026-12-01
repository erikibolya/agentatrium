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
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database is unavailable; the board will report the read failure until it is back.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
