using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task StartAsync_MigrationFailure_IsNotSwallowed()
    {
        var initializer = new DatabaseInitializer(
            new ThrowingContextFactory(),
            new ConfigurationBuilder().Build(),
            NullLogger<DatabaseInitializer>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => initializer.StartAsync(CancellationToken.None));

        Assert.Equal("database down", exception.Message);
    }

    private sealed class ThrowingContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => throw new InvalidOperationException("database down");

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<AtriumDbContext>(new InvalidOperationException("database down"));
    }
}
