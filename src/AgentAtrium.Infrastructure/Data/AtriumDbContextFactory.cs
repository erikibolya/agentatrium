using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AgentAtrium.Infrastructure.Data;

public sealed class AtriumDbContextFactory : IDesignTimeDbContextFactory<AtriumDbContext>
{
    public AtriumDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ATRIUM_DB")
            ?? "Host=localhost;Port=5433;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3";

        var options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new AtriumDbContext(options);
    }
}
