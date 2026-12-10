using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Proves the durable single-supervisor lease against the real PostgreSQL schema: one owner at a
/// time, crash takeover after expiry, graceful release, and the checkout-gate authority.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorLeaseTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly TimeProvider Time = TimeProvider.System;

    [Fact]
    public async Task TwoInstances_Racing_ForTheLease_ExactlyOneWins()
    {
        var stateA = new SupervisorState(Time);
        var stateB = new SupervisorState(Time);
        var first = CreateLease(stateA, "instance-a");
        var second = CreateLease(stateB, "instance-b");

        var results = await Task.WhenAll(
            first.TryAcquireAsync(),
            second.TryAcquireAsync());

        Assert.Single(results, acquired => acquired);

        var owner = results[0] ? first : second;
        var passive = results[0] ? second : first;
        Assert.True(owner.IsOwner);
        Assert.False(passive.IsOwner);
        Assert.Equal(owner.InstanceId, owner.Snapshot().OwnerId);
        Assert.Equal(owner.InstanceId, passive.Snapshot().OwnerId);
        Assert.False(passive.Snapshot().IsOwner);

        await using var db = Database.CreateDbContext();
        var row = await db.SupervisorLeases.SingleAsync();
        Assert.Equal(SupervisorLease.SingletonId, row.Id);
        Assert.Equal(owner.InstanceId, row.OwnerId);
        Assert.Null(row.ReleasedAt);
        Assert.True(row.LeaseExpiresAt > DateTimeOffset.UtcNow.AddSeconds(-5));

        // The status projection is shared with the worker snapshot.
        Assert.NotNull(owner.Snapshot().LeaseExpiresAt);
        Assert.Equal("owner", owner.Snapshot().State);
        Assert.Equal("passive", passive.Snapshot().State);
    }

    [Fact]
    public async Task ExpiredLease_IsTakenOver_AndTheOldOwnerCannotRenew()
    {
        var stateA = new SupervisorState(Time);
        var stateB = new SupervisorState(Time);
        var first = CreateLease(stateA, "crashed-instance");
        var second = CreateLease(stateB, "takeover-instance");

        Assert.True(await first.TryAcquireAsync());

        // Simulate a crash: the row stays, but its lease passes without a renewal.
        await using (var db = Database.CreateDbContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "SupervisorLeases"
                SET "LeaseExpiresAt" = now() - interval '1 second'
                WHERE "Id" = {SupervisorLease.SingletonId}
                """);
        }

        Assert.False(await first.RenewAsync());
        Assert.False(first.IsOwner);
        Assert.False(await second.RenewAsync());

        Assert.True(await second.TryAcquireAsync());
        Assert.True(second.IsOwner);
        Assert.Equal("takeover-instance", second.Snapshot().OwnerId);

        await using var verify = Database.CreateDbContext();
        var row = await verify.SupervisorLeases.SingleAsync();
        Assert.Equal("takeover-instance", row.OwnerId);
        Assert.NotNull(row.AcquiredAt);
        Assert.Null(row.ReleasedAt);
    }

    [Fact]
    public async Task GracefulRelease_ReleasesImmediately_AndLetsTheSecondInstanceAcquire()
    {
        var stateA = new SupervisorState(Time);
        var stateB = new SupervisorState(Time);
        var first = CreateLease(stateA, "graceful-instance");
        var second = CreateLease(stateB, "next-instance");

        Assert.True(await first.TryAcquireAsync());
        Assert.True(stateA.Snapshot().Lease?.IsOwner);

        await first.ReleaseAsync();

        Assert.False(first.IsOwner);
        Assert.False(stateA.Snapshot().Lease?.IsOwner);
        Assert.NotNull(stateA.Snapshot().Lease?.ReleasedAt);

        await using (var db = Database.CreateDbContext())
        {
            var released = await db.SupervisorLeases.SingleAsync();
            Assert.NotNull(released.ReleasedAt);
            Assert.True(released.LeaseExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(5));
        }

        Assert.True(await second.TryAcquireAsync());
        Assert.True(second.IsOwner);

        await using var verify = Database.CreateDbContext();
        var row = await verify.SupervisorLeases.SingleAsync();
        Assert.Equal("next-instance", row.OwnerId);
        Assert.Null(row.ReleasedAt);
    }

    [Fact]
    public async Task HostedLease_SecondStartIsPassive_AndFirstStopReleases()
    {
        var stateA = new SupervisorState(Time);
        var stateB = new SupervisorState(Time);
        var first = CreateLease(stateA, "hosted-a");
        var second = CreateLease(stateB, "hosted-b");

        try
        {
            await first.StartAsync(CancellationToken.None);
            await second.StartAsync(CancellationToken.None);

            Assert.True(first.IsOwner);
            Assert.False(second.IsOwner);
            Assert.False(stateB.Snapshot().Lease?.IsOwner);

            await first.StopAsync(CancellationToken.None);
            Assert.False(first.IsOwner);

            Assert.True(await second.TryAcquireAsync());
            Assert.True(second.IsOwner);
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PassiveInstance_CannotTakeTheCheckoutMutationGate()
    {
        var state = new SupervisorState(Time);
        var instance = CreateLease(state, "gate-instance");
        var gate = new ProjectCheckoutMutationGate(instance);

        Assert.False(gate.CanMutate);
        await Assert.ThrowsAsync<WorktreeMutationNotPermittedException>(
            () => gate.AcquireAsync());

        Assert.True(await instance.TryAcquireAsync());
        Assert.True(gate.CanMutate);
        using (var lease = await gate.AcquireAsync())
        {
            Assert.NotNull(lease);
        }

        await instance.ReleaseAsync();
        Assert.False(gate.CanMutate);
        await Assert.ThrowsAsync<WorktreeMutationNotPermittedException>(
            () => gate.AcquireAsync());
    }

    private SupervisorLeaseService CreateLease(
        SupervisorState state,
        string instanceId,
        int leaseSeconds = 60,
        int renewSeconds = 10)
    {
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = "lease-test-worker",
            SupervisorLeaseSeconds = leaseSeconds,
            SupervisorLeaseRenewSeconds = renewSeconds
        });

        return new SupervisorLeaseService(
            Database.CreateFactory(),
            options,
            new AtriumInstance(Time, instanceId),
            new SupervisorSignal(Time),
            state,
            Time,
            NullLogger<SupervisorLeaseService>.Instance);
    }
}
