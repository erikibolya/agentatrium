using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The worker registry against PostgreSQL: tokens are hashed, heartbeat presence is authoritative,
/// repositories are validated, and revocation is immediate.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerRegistryServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset ClockNow =
        new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CreateAsync_ReturnsTheTokenOnceAndStoresOnlyItsHash()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);

        var result = await service.CreateAsync("erik-pc");

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.Token);
        Assert.Equal("erik-pc", result.Worker!.Name);
        Assert.False(result.Worker.Online);

        await using var db = Database.CreateDbContext();
        var row = await db.Workers.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerTokens.Hash(result.Token!), row.TokenHash);
        Assert.DoesNotContain(result.Token!, row.TokenHash);
        Assert.Equal("[]", row.RepositoriesJson);
        Assert.Empty(result.Worker.Repositories);
    }

    [Fact]
    public async Task HeartbeatAsync_UpdatesPresenceAndRepositoriesAndOnlineWindow()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "0.1.0",
                [
                    new WorkerRepositoryInfo("AgentAtrium", "AgentAtrium", @"D:\dev\AgentAtrium"),
                    new WorkerRepositoryInfo("../escape", "bad", "/bad")
                ]));

        Assert.NotNull(response);
        Assert.Equal("erik-pc", response!.Name);
        Assert.Equal(created.Worker!.Id, response.WorkerId);

        var online = await service.GetAllAsync();
        var worker = Assert.Single(online);
        Assert.True(worker.Online);
        Assert.Equal("ERIK-PC", worker.MachineName);
        Assert.Equal("Windows 11", worker.OperatingSystem);
        Assert.Equal("0.1.0", worker.AppVersion);
        var repository = Assert.Single(worker.Repositories);
        Assert.Equal("AgentAtrium", repository.Key);
        Assert.Equal(@"D:\dev\AgentAtrium", repository.Path);

        clock.Advance(TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds + 1));
        var offline = await service.GetAllAsync();
        Assert.False(Assert.Single(offline).Online);
    }

    [Fact]
    public async Task HeartbeatAsync_RejectsUnknownAndRevokedTokens()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        Assert.Null(await service.HeartbeatAsync(
            "not-the-token",
            new WorkerHeartbeatRequest(null, null, null, [])));

        var revoked = await service.RevokeAsync(created.Worker!.Id);
        Assert.True(revoked.Succeeded);
        Assert.NotNull(revoked.Worker!.RevokedAt);

        Assert.Null(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [])));

        var all = await service.GetAllAsync();
        Assert.Equal("Revoked", Assert.Single(all).Status);
    }

    [Fact]
    public async Task CreateAsync_RejectsADuplicateName()
    {
        var service = CreateService(new ManualTimeProvider(ClockNow));
        Assert.True((await service.CreateAsync("erik-pc")).Succeeded);

        var duplicate = await service.CreateAsync("ERIK-PC");

        Assert.False(duplicate.Succeeded);
        Assert.Contains("already exists", duplicate.Error, StringComparison.OrdinalIgnoreCase);
    }

    private WorkerRegistryService CreateService(TimeProvider time) =>
        new(Database.CreateFactory(), time);
}
