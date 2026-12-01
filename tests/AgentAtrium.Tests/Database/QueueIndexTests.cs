using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class QueueIndexTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task QueueIndexes_ExistWithTheirPartialPredicates()
    {
        var taskIndexes = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "TaskItems");

        Assert.True(taskIndexes.TryGetValue("ix_tasks_claim", out var claim), "ix_tasks_claim is missing.");
        Assert.Contains("\"ProjectId\", \"Priority\", \"CreatedAt\", \"AvailableAt\"", claim, StringComparison.Ordinal);
        Assert.Contains("WHERE", claim, StringComparison.Ordinal);
        Assert.Contains("'Ready'", claim, StringComparison.Ordinal);

        Assert.True(taskIndexes.TryGetValue("ix_tasks_lease", out var lease), "ix_tasks_lease is missing.");
        Assert.Contains("\"LeaseUntil\"", lease, StringComparison.Ordinal);
        Assert.Contains("IS NOT NULL", lease, StringComparison.Ordinal);

        var runIndexes = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "Runs");

        Assert.True(runIndexes.TryGetValue("ux_runs_active_task", out var activeTask), "ux_runs_active_task is missing.");
        Assert.Contains("'Starting'", activeTask, StringComparison.Ordinal);
        Assert.Contains("'Running'", activeTask, StringComparison.Ordinal);
        Assert.Contains("'WaitingForApproval'", activeTask, StringComparison.Ordinal);
        Assert.Contains("WHERE", activeTask, StringComparison.Ordinal);

        Assert.True(runIndexes.TryGetValue("ux_runs_task_attempt", out var taskAttempt), "ux_runs_task_attempt is missing.");
        Assert.Contains("\"TaskId\", \"Attempt\"", taskAttempt, StringComparison.Ordinal);
        Assert.DoesNotContain("WHERE", taskAttempt, StringComparison.Ordinal);

        Assert.True(runIndexes.TryGetValue("ix_runs_active", out var activeRuns), "ix_runs_active is missing.");
        Assert.Contains("\"Status\", \"StartedAt\"", activeRuns, StringComparison.Ordinal);
        Assert.Contains("WHERE", activeRuns, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RunStatus.Starting)]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.WaitingForApproval)]
    public async Task ActiveRunIndex_RejectsASecondActiveRunForTheSameTask(RunStatus secondStatus)
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1
            });
            await db.SaveChangesAsync();
        }

        await using (var second = Database.CreateDbContext())
        {
            second.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = secondStatus,
                Attempt = 2
            });

            var error = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            Assert.Equal("ux_runs_active_task", postgres.ConstraintName);
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(1, await verify.Runs.CountAsync());
    }

    [Fact]
    public async Task AttemptIndex_RejectsTwoAttemptsWithTheSameNumberAndAllowsTheNextOne()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1
            });
            await db.SaveChangesAsync();
        }

        await using (var duplicate = Database.CreateDbContext())
        {
            duplicate.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Starting,
                Attempt = 1
            });

            var error = await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            Assert.Equal("ux_runs_task_attempt", postgres.ConstraintName);
        }

        await using (var retry = Database.CreateDbContext())
        {
            retry.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Starting,
                Attempt = 2
            });
            await retry.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(2, await verify.Runs.CountAsync());
    }
}
