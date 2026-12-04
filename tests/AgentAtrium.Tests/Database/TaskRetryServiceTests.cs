using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The board's retry action is a durable, conditional task transition. A blocked task returns to
/// the queue with a fresh attempt budget; the previous stop reason stays in the run timeline.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskRetryServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task RetryBlocked_MovesTheTaskToReadyResetsTheBudgetAndEmitsTheEvent()
    {
        var graph = await SeedGraphAsync();
        var run = await AddFailedRunAsync(graph, attempt: 3);
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.StopReason = TaskStopReason.VerifyFailed;
                task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.";
            });

        var service = CreateService();
        var result = await service.RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(graph.Task.Id, result.TaskId);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.Attempts);
        Assert.Equal(3, task.MaxAttempts);
        Assert.Equal(Now, task.AvailableAt);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);

        // The retry itself starts no run and does not move the agent: it is availability state.
        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Runs.CountAsync(candidate => candidate.TaskId == graph.Task.Id));
        Assert.Equal(graph.Task.Id, run.TaskId);

        var retried = await db.RunEvents.AsNoTracking()
            .SingleAsync(row => row.RunId == run.Id && row.Type == TaskRetryService.RetriedEventType);
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.Equal(graph.Task.Id, payload.RootElement.GetProperty("taskId").GetGuid());
        Assert.Equal("Blocked", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Ready", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("actor").GetString());
        Assert.Equal("VerifyFailed", payload.RootElement.GetProperty("previousStopReason").GetString());
        Assert.Contains("needs a human", payload.RootElement.GetProperty("previousStopDetail").GetString()!);
    }

    [Fact]
    public async Task RetryBlocked_LeavesTheIdleAgentUntouched()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.MaxAttempts;
            });
        await UpdateAgentAsync(graph.Agent.Id, AgentState.Idle, null);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
    }

    [Fact]
    public async Task RetryBlocked_RefusesATaskThatIsNotBlockedAndLeavesItUntouched()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(graph.Task.Id, task => task.Status = WorkItemStatus.Review);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("Only a blocked task can be retried", result.Error, StringComparison.Ordinal);
        Assert.Equal(WorkItemStatus.Review, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task RetryBlocked_Twice_IsAConflictInsteadOfADoubleRetry()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.Timeout;
            });
        var service = CreateService();

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id)).Succeeded);

        var second = await service.RetryBlockedAsync(graph.Task.Id);

        Assert.False(second.Succeeded);
        Assert.Contains("Only a blocked task can be retried", second.Error, StringComparison.Ordinal);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task RetryBlocked_ForAMissingTask_ReturnsARealError()
    {
        var result = await CreateService().RetryBlockedAsync(Guid.NewGuid());

        Assert.False(result.Succeeded);
        Assert.Contains("no longer exists", result.Error, StringComparison.Ordinal);
    }

    private TaskRetryService CreateService()
    {
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        return new TaskRetryService(
            factory,
            new RunEventStore(factory, time),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time,
            NullLogger<TaskRetryService>.Instance);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<Run> AddFailedRunAsync(TaskGraph graph, int attempt)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Failed,
            Attempt = attempt,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-5),
            FailureReason = RunFailureReason.VerifyFailed.ToString(),
            CostUsd = 0.4m
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task UpdateTaskAsync(Guid taskId, Action<TaskItem> update)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == taskId);
        update(task);
        await db.SaveChangesAsync();
    }

    private async Task UpdateAgentAsync(Guid agentId, AgentState state, string? currentTask)
    {
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.SingleAsync(candidate => candidate.Id == agentId);
        agent.State = state;
        agent.CurrentTask = currentTask;
        await db.SaveChangesAsync();
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task<AgentInstance> ReadAgentAsync(Guid agentId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
    }
}
