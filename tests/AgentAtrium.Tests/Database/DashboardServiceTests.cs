using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class DashboardServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetSnapshot_OrdersTheBoardByAscendingPriorityThenOldestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"dashboard-{Guid.NewGuid():N}");
        var low = TestData.NewTask(project, "low", priority: 3, createdAt: now.AddMinutes(-30));
        var highOld = TestData.NewTask(project, "high-old", priority: 1, createdAt: now.AddMinutes(-20));
        var highNew = TestData.NewTask(project, "high-new", priority: 1, createdAt: now.AddMinutes(-10));
        var middle = TestData.NewTask(project, "middle", priority: 2, createdAt: now.AddMinutes(-25));

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.AddRange(low, highOld, highNew, middle);
            await db.SaveChangesAsync();
        }

        var service = new DashboardService(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System),
            NullLogger<DashboardService>.Instance);

        var snapshot = await service.GetSnapshotAsync();

        Assert.False(snapshot.IsDemo);
        Assert.Equal(
            ["high-old", "high-new", "middle", "low"],
            snapshot.Tasks.Select(task => task.Title).ToArray());
        Assert.Equal([1, 1, 2, 3], snapshot.Tasks.Select(task => task.Priority).ToArray());
        Assert.All(snapshot.Tasks, task => Assert.NotEqual(default, task.CreatedAt));
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);
    }
}
