using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The persisted parent-goal projection. These tests seed real child rows and assert that the one
/// reconciler, the board read model and the supervisor tick all agree on the parent's status.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class GoalStatusReconcilerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Clock = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private GoalStatusReconciler CreateReconciler(DateTimeOffset? now = null) =>
        new(
            Database.CreateFactory(),
            new ManualTimeProvider(now ?? Clock),
            NullLogger<GoalStatusReconciler>.Instance);

    [Fact]
    public async Task ReconcileForTaskAsync_WhenTheLastChildReachesDone_ClosesTheParentWithCompletedAt()
    {
        var graph = await SeedGoalAsync(WorkItemStatus.Backlog, [WorkItemStatus.Done, WorkItemStatus.Running]);
        var last = graph.Children[1];

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == last.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        var changes = await CreateReconciler().ReconcileForTaskAsync(last.Id);

        var change = Assert.Single(changes);
        Assert.Equal(graph.Goal.Id, change.GoalId);
        Assert.Equal(WorkItemStatus.Backlog, change.From);
        Assert.Equal(WorkItemStatus.Done, change.To);
        Assert.Equal(Clock, change.CompletedAt);

        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.Equal(Clock, parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileForTaskAsync_WhileAChildIsOpen_ReopensAStaleDoneParent()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Done,
            [WorkItemStatus.Ready, WorkItemStatus.Done],
            completedAt: Clock.AddHours(-1));

        var changes = await CreateReconciler().ReconcileForTaskAsync(graph.Children[0].Id);

        var change = Assert.Single(changes);
        Assert.Equal(WorkItemStatus.Done, change.From);
        Assert.Equal(WorkItemStatus.Backlog, change.To);
        Assert.Null(change.CompletedAt);

        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Backlog, parent.Status);
        Assert.Null(parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileGoalAsync_WhenOnlyCancelledChildrenRemain_ClosesTheParent()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Backlog,
            [WorkItemStatus.Done, WorkItemStatus.Cancelled, WorkItemStatus.Cancelled]);

        var change = await CreateReconciler().ReconcileGoalAsync(graph.Goal.Id);

        Assert.NotNull(change);
        Assert.Equal(WorkItemStatus.Done, change!.To);
        Assert.Equal(Clock, change.CompletedAt);

        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.Equal(Clock, parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileAllAsync_WhenTheLastOpenChildIsDeleted_ClosesTheParent()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Backlog,
            [WorkItemStatus.Done, WorkItemStatus.Running]);
        var openChild = graph.Children[1];

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.TaskItems.SingleAsync(task => task.Id == openChild.Id);
            db.TaskItems.Remove(row);
            await db.SaveChangesAsync();
        }

        var changes = await CreateReconciler().ReconcileAllAsync();

        var change = Assert.Single(changes);
        Assert.Equal(graph.Goal.Id, change.GoalId);
        Assert.Equal(WorkItemStatus.Done, change.To);
        Assert.Equal(Clock, change.CompletedAt);

        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.Equal(Clock, parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileForTaskAsync_WhenAChildIsReopened_ReopensTheParentAndClosesItAgain()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Done,
            [WorkItemStatus.Done],
            completedAt: Clock.AddHours(-1));
        var child = graph.Children[0];

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == child.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Ready));
        }

        var reopened = await CreateReconciler().ReconcileForTaskAsync(child.Id);
        Assert.Single(reopened);
        Assert.Equal(WorkItemStatus.Backlog, (await ReadTaskAsync(graph.Goal.Id)).Status);

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == child.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        var closed = await CreateReconciler().ReconcileForTaskAsync(child.Id);
        Assert.Single(closed);
        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.NotNull(parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileForTaskAsync_WhenANewChildIsCreatedUnderADoneGoal_ReopensTheParent()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Done,
            [WorkItemStatus.Done],
            completedAt: Clock.AddHours(-1));

        var created = new TaskItem
        {
            ProjectId = graph.Project.Id,
            Title = "new step",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Ready,
            ParentTaskId = graph.Goal.Id,
            CreatedAt = Clock,
            AvailableAt = Clock
        };

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(created);
            await db.SaveChangesAsync();
        }

        var changes = await CreateReconciler().ReconcileForTaskAsync(created.Id);

        var change = Assert.Single(changes);
        Assert.Equal(graph.Goal.Id, change.GoalId);
        Assert.Equal(WorkItemStatus.Done, change.From);
        Assert.Equal(WorkItemStatus.Backlog, change.To);

        var parent = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Backlog, parent.Status);
        Assert.Null(parent.CompletedAt);
    }

    [Fact]
    public async Task ReconcileAllAsync_RepeatedTicksAreIdempotentAndDoNotBumpCompletedAt()
    {
        var graph = await SeedGoalAsync(WorkItemStatus.Backlog, [WorkItemStatus.Done, WorkItemStatus.Done]);
        var reconciler = CreateReconciler();

        var first = await reconciler.ReconcileAllAsync();
        Assert.Single(first);
        var parentAfterFirst = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parentAfterFirst.Status);
        Assert.Equal(Clock, parentAfterFirst.CompletedAt);

        var second = await reconciler.ReconcileAllAsync();
        Assert.Empty(second);

        var parentAfterSecond = await ReadTaskAsync(graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, parentAfterSecond.Status);
        Assert.Equal(parentAfterFirst.CompletedAt, parentAfterSecond.CompletedAt);
    }

    [Fact]
    public async Task ReconcileGoalAsync_WithNoChildren_LeavesTheTaskAlone()
    {
        var project = TestData.NewProject($"goal-no-children-{Guid.NewGuid():N}");
        var task = TestData.NewTask(project, "plain task", status: WorkItemStatus.Done);

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.Add(task);
            await db.SaveChangesAsync();
        }

        var change = await CreateReconciler().ReconcileGoalAsync(task.Id);

        Assert.Null(change);
        Assert.Equal(WorkItemStatus.Done, (await ReadTaskAsync(task.Id)).Status);
    }

    [Fact]
    public async Task BoardRead_AfterReconciliation_ShowsThePersistedParentStatusAndChildCounts()
    {
        var graph = await SeedGoalAsync(
            WorkItemStatus.Backlog,
            [WorkItemStatus.Done, WorkItemStatus.Cancelled]);

        var change = await CreateReconciler().ReconcileGoalAsync(graph.Goal.Id);
        Assert.NotNull(change);

        var snapshot = await CreateDashboardService().GetSnapshotAsync();
        Assert.NotNull(snapshot);
        var goalCard = Assert.Single(snapshot.Tasks, task => task.Id == graph.Goal.Id);
        Assert.Equal(WorkItemStatus.Done, goalCard.Status);
        Assert.Equal(1, goalCard.ChildTaskCount);
        Assert.Equal(1, goalCard.ChildTasksDone);

        var listed = await new TaskQueryService(Database.CreateFactory()).ListAsync(
            new TaskListQuery(ProjectId: graph.Project.Id));
        var read = Assert.Single(listed.Items, item => item.Id == graph.Goal.Id);
        Assert.Equal(nameof(WorkItemStatus.Done), read.Status);
    }

    private DashboardService CreateDashboardService() =>
        new(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System),
            access: null);

    private async Task<GoalGraph> SeedGoalAsync(
        WorkItemStatus parentStatus,
        WorkItemStatus[] childStatuses,
        DateTimeOffset? completedAt = null)
    {
        var project = TestData.NewProject($"goal-{Guid.NewGuid():N}");
        var goal = TestData.NewTask(project, "goal", status: parentStatus);
        goal.CompletedAt = completedAt;
        var children = childStatuses
            .Select((status, index) =>
            {
                var child = TestData.NewTask(project, $"child-{index}", status: status);
                child.ParentTaskId = goal.Id;
                return child;
            })
            .ToArray();

        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        db.TaskItems.Add(goal);
        db.TaskItems.AddRange(children);
        await db.SaveChangesAsync();

        return new GoalGraph(project, goal, children);
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private sealed record GoalGraph(Project Project, TaskItem Goal, TaskItem[] Children);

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
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }
}
