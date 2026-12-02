using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Web;

/// <summary>The reverse-RPC command queue: enqueue, claim, complete, timeout and offline.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerCommandServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task EnqueueAndNextAndComplete_RoundTripsThroughPostgres()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock);
        var workerId = await CreateWorkerAsync(registry);

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 42 },
            TimeSpan.FromSeconds(10));

        var command = await NextAsync(commands, workerId);
        Assert.NotNull(command);
        Assert.Equal("test.echo", command!.Kind);
        Assert.Contains("\"value\": 42", command.PayloadJson, StringComparison.Ordinal);

        Assert.True(await commands.CompleteAsync(
            workerId,
            command.Id,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        Assert.Equal("""{"value": 42}""", await wait);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task EnqueueAndWait_TimesOutAndMarksTheCommandFailed()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock);
        var workerId = await CreateWorkerAsync(registry);

        await Assert.ThrowsAsync<WorkerCommandTimeoutException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                "test.slow",
                new { },
                TimeSpan.FromMilliseconds(50)));

        await using var db = Database.CreateDbContext();
        var command = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Failed, command.Status);
        Assert.Contains("timed out", command.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnqueueAndWait_RejectsAnOfflineWorker()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock);
        var created = await registry.CreateAsync("offline-pc");
        Assert.True(created.Succeeded);

        await Assert.ThrowsAsync<WorkerUnavailableException>(() =>
            commands.EnqueueAndWaitAsync(
                created.Worker!.Id,
                "test.echo",
                new { },
                TimeSpan.FromSeconds(1)));
    }

    private static async Task<WorkerCommandView> NextAsync(
        WorkerCommandService commands,
        Guid workerId)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var command = await commands.NextAsync(workerId);
            if (command is not null)
            {
                return command;
            }

            await Task.Delay(20);
        }

        throw new Xunit.Sdk.XunitException("The worker command was not claimable.");
    }

    private static async Task<Guid> CreateWorkerAsync(WorkerRegistryService registry)
    {
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        return created.Worker!.Id;
    }
}
