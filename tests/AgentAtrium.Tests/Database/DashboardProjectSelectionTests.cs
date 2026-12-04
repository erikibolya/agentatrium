using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Tests.Database;

/// <summary>The board switcher reads a selected project and offers every persisted project.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class DashboardProjectSelectionTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetSnapshot_WithAProjectId_ReadsThatProjectAndListsAllProjects()
    {
        var first = TestData.NewProject($"dashboard-first-{Guid.NewGuid():N}");
        first.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var second = TestData.NewProject($"dashboard-second-{Guid.NewGuid():N}");
        second.CreatedAt = DateTimeOffset.UtcNow;

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.AddRange(first, second);
            db.TaskItems.AddRange(
                TestData.NewTask(first, "first-task"),
                TestData.NewTask(second, "second-task"));
            await db.SaveChangesAsync();
        }

        var service = new DashboardService(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

        var snapshot = await service.GetSnapshotAsync(second.Id);

        Assert.NotNull(snapshot);
        Assert.Equal(second.Id, snapshot.ProjectId);
        Assert.Equal("second-task", Assert.Single(snapshot.Tasks).Title);
        Assert.NotNull(snapshot.Projects);
        Assert.Equal(
            [first.Id, second.Id],
            snapshot.Projects!.Select(project => project.Id).ToArray());

        // No id keeps the historical behaviour: the oldest project is the default board.
        var defaultSnapshot = await service.GetSnapshotAsync();
        Assert.NotNull(defaultSnapshot);
        Assert.Equal(first.Id, defaultSnapshot.ProjectId);
    }

    [Fact]
    public async Task GetSnapshot_WithAnUnknownProjectId_ReturnsNull()
    {
        var service = new DashboardService(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

        Assert.Null(await service.GetSnapshotAsync(Guid.NewGuid()));
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            throw new OpenCodeSessionNotFoundException(sessionId);
    }
}
