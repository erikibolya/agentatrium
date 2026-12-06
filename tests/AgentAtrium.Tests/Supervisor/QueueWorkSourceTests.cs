using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The production work source over the real PostgreSQL queue: mapping is exact, an empty queue is
/// no work, and two sources never hand the loop the same task.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class QueueWorkSourceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "queue-worker";

    [Fact]
    public async Task TryGetNext_ClaimsAReadyTaskAndMapsTheClaim()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var source = CreateSource();

        var work = await source.TryGetNextAsync(graph.Project.Id, WorkerId);

        Assert.NotNull(work);
        Assert.Equal(graph.Task.Id, work!.TaskId);
        Assert.Equal(graph.Project.Id, work.ProjectId);
        Assert.Equal(graph.Task.Title, work.Title);
        Assert.NotNull(work.Claim);
        Assert.Equal(graph.Task.Id, work.Claim!.TaskId);
        Assert.Equal(graph.Project.Id, work.Claim.ProjectId);
        Assert.Equal(1, work.Claim.Attempt);
        Assert.Equal(WorkerId, work.Claim.LeaseOwner);
        Assert.True(work.Claim.LeaseUntil > DateTimeOffset.UtcNow);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
            Assert.Equal(WorkItemStatus.Running, task.Status);
            Assert.Equal(1, task.Attempts);
            Assert.Equal(WorkerId, task.LeaseOwner);
            Assert.Equal(work.Claim.LeaseUntil, task.LeaseUntil);
        }

        Assert.Null(await source.TryGetNextAsync(graph.Project.Id, WorkerId));
    }

    [Fact]
    public async Task TryGetNext_WithAnEmptyProject_ReturnsNull()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var source = CreateSource();
        Assert.NotNull(await source.TryGetNextAsync(graph.Project.Id, WorkerId));
        Assert.Null(await source.TryGetNextAsync(graph.Project.Id, WorkerId));
    }

    [Fact]
    public async Task TryGetNext_TwoSourcesOnTheSameProject_ReturnFiveDistinctClaims()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);

            var now = DateTimeOffset.UtcNow;
            for (var index = 1; index <= 4; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    ProjectId = graph.Project.Id,
                    RoleId = graph.Role.Id,
                    DisplayName = $"Queue Spare {index}",
                    Initials = $"QS{index}",
                    Color = "#ffffff",
                    DeskIndex = index
                });

                db.TaskItems.Add(new TaskItem
                {
                    ProjectId = graph.Project.Id,
                    RoleId = graph.Role.Id,
                    Title = $"extra-task-{index}",
                    Description = "test",
                    AcceptanceCriteria = "test",
                    Status = WorkItemStatus.Ready,
                    Priority = 3 + index,
                    CreatedAt = now.AddMinutes(index),
                    AvailableAt = now.AddMinutes(-1)
                });
            }

            await db.SaveChangesAsync();
        }

        var first = CreateSource();
        var second = CreateSource("queue-worker-b");
        var claimed = new List<Guid>();

        for (var index = 0; index < 5; index++)
        {
            var source = index % 2 == 0 ? first : second;
            var work = await source.TryGetNextAsync(graph.Project.Id, source == first ? WorkerId : "queue-worker-b");
            Assert.NotNull(work);
            claimed.Add(work!.TaskId);
        }

        Assert.Equal(5, claimed.Distinct().Count());
        Assert.Null(await first.TryGetNextAsync(graph.Project.Id, WorkerId));
        Assert.Null(await second.TryGetNextAsync(graph.Project.Id, "queue-worker-b"));

        await using var verify = Database.CreateDbContext();
        var tasks = await verify.TaskItems.AsNoTracking().ToListAsync();
        Assert.Equal(5, tasks.Count);
        Assert.All(tasks, task =>
        {
            Assert.Equal(WorkItemStatus.Running, task.Status);
            Assert.NotNull(task.LeaseOwner);
            Assert.Equal(1, task.Attempts);
        });
        Assert.Equal(
            tasks.Select(task => task.LeaseOwner).Distinct().OrderBy(owner => owner),
            new[] { WorkerId, "queue-worker-b" });
    }

    private QueueWorkSource CreateSource(string workerId = WorkerId) =>
        new(
            new DapperTaskQueue(Database.CreateFactory()),
            Options.Create(new SupervisorOptions
            {
                WorkerId = workerId,
                LeaseSeconds = 120
            }));
}
