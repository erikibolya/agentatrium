using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Data;

public sealed class DatabaseInitializer(
    IDbContextFactory<AtriumDbContext> factory,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            await AtriumSeeder.SeedAsync(db, cancellationToken);
            logger.LogInformation("AgentAtrium database is ready.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database is unavailable; the board will report the read failure until it is back.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
