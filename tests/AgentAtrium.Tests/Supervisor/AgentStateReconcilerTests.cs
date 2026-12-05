using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Agent availability is separate from the outcome of the last task. A finished run leaves the
/// agent Idle; a stale Error from an older build or a crash is repaired without touching an agent
/// that still owns an active run.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AgentStateReconcilerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reconcile_ClearsAStaleErrorAgentWithoutAnActiveRun()
    {
        var graph = await SeedGraphAsync();
        await UpdateAgentAsync(graph.Agent.Id, AgentState.Error, "A blocked task");

        var reconciled = await CreateReconciler().ReconcileAsync();

        Assert.Equal(1, reconciled);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Now, agent.StateChangedAt);
    }

    [Theory]
    [InlineData(RunStatus.Starting)]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.WaitingForApproval)]
    public async Task Reconcile_LeavesAnAgentThatStillOwnsAnActiveRunAlone(RunStatus activeStatus)
    {
        var graph = await SeedGraphAsync();
        await UpdateAgentAsync(graph.Agent.Id, AgentState.Error, "A blocked task");
        await AddRunAsync(graph, activeStatus);

        var reconciled = await CreateReconciler().ReconcileAsync();

        Assert.Equal(0, reconciled);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Error, agent.State);
        Assert.Equal("A blocked task", agent.CurrentTask);
    }

    [Theory]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Succeeded)]
    [InlineData(RunStatus.Cancelled)]
    public async Task Reconcile_ClearsAnErrorWhoseOnlyRunIsTerminal(RunStatus terminalStatus)
    {
        var graph = await SeedGraphAsync();
        await UpdateAgentAsync(graph.Agent.Id, AgentState.Error, "A blocked task");
        await AddRunAsync(graph, terminalStatus);

        var reconciled = await CreateReconciler().ReconcileAsync();

        Assert.Equal(1, reconciled);
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
    }

    [Theory]
    [InlineData(AgentState.Idle)]
    [InlineData(AgentState.Working)]
    [InlineData(AgentState.Done)]
    public async Task Reconcile_DoesNotChangeAMatchingAgentWithoutAnActiveRun(AgentState state)
    {
        var graph = await SeedGraphAsync();
        await UpdateAgentAsync(graph.Agent.Id, state, state == AgentState.Working ? "Some task" : null);

        var reconciled = await CreateReconciler().ReconcileAsync();

        Assert.Equal(0, reconciled);
        Assert.Equal(state, (await ReadAgentAsync(graph.Agent.Id)).State);
    }

    [Fact]
    public async Task Reconcile_ClearsEveryProjectInOnePass()
    {
        var first = await SeedGraphAsync();
        var second = await SeedGraphAsync();
        await UpdateAgentAsync(first.Agent.Id, AgentState.Error, null);
        await UpdateAgentAsync(second.Agent.Id, AgentState.Error, null);

        var reconciled = await CreateReconciler().ReconcileAsync();

        Assert.Equal(2, reconciled);
        Assert.Equal(AgentState.Idle, (await ReadAgentAsync(first.Agent.Id)).State);
        Assert.Equal(AgentState.Idle, (await ReadAgentAsync(second.Agent.Id)).State);
    }

    [Fact]
    public async Task Reconcile_IsIdempotent()
    {
        var graph = await SeedGraphAsync();
        await UpdateAgentAsync(graph.Agent.Id, AgentState.Error, null);
        var reconciler = CreateReconciler();

        Assert.Equal(1, await reconciler.ReconcileAsync());
        Assert.Equal(0, await reconciler.ReconcileAsync());
        Assert.Equal(AgentState.Idle, (await ReadAgentAsync(graph.Agent.Id)).State);
    }

    private AgentStateReconciler CreateReconciler()
    {
        var factory = Database.CreateFactory();
        return new AgentStateReconciler(
            factory,
            new ManualTimeProvider(Now),
            NullLogger<AgentStateReconciler>.Instance);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task UpdateAgentAsync(Guid agentId, AgentState state, string? currentTask)
    {
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.SingleAsync(candidate => candidate.Id == agentId);
        agent.State = state;
        agent.CurrentTask = currentTask;
        agent.StateChangedAt = Now.AddHours(-1);
        await db.SaveChangesAsync();
    }

    private async Task AddRunAsync(TaskGraph graph, RunStatus status)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = status,
            StartedAt = Now.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
    }

    private async Task<AgentInstance> ReadAgentAsync(Guid agentId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
    }
}
