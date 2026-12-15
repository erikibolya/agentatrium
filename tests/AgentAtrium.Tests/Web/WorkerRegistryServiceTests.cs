using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Tests.Worker;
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
    public async Task HeartbeatAsync_PersistsTheBuildCommitAndReportsHeartbeatAgeAndStaleState()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "1.0.0",
                [],
                BuildCommit: "abc1234")));

        var online = Assert.Single(await service.GetAllAsync());
        Assert.Equal("abc1234", online.BuildCommit);
        Assert.Equal(nameof(WorkerHealthState.Online), online.Health);
        Assert.False(online.Stale);
        Assert.NotNull(online.HeartbeatAge);

        clock.Advance(TimeSpan.FromSeconds(91));
        var stale = Assert.Single(await service.GetAllAsync());
        Assert.Equal(nameof(WorkerHealthState.Stale), stale.Health);
        Assert.True(stale.Stale);
        Assert.True(stale.Online, "A stale worker is still inside the online presence window.");

        clock.Advance(TimeSpan.FromSeconds(91));
        var offline = Assert.Single(await service.GetAllAsync());
        Assert.Equal(nameof(WorkerHealthState.Offline), offline.Health);
        Assert.False(offline.Online);
    }

    [Fact]
    public async Task HeartbeatAsync_PersistsTheIntervalAndDoesNotMarkASlowWorkerStale()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("slow-pc");
        Assert.True(created.Succeeded);

        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "SLOW-PC",
                "Windows 11",
                "1.0.0",
                [],
                HeartbeatSeconds: 120)));

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(120, (await db.Workers.AsNoTracking().SingleAsync()).HeartbeatSeconds);
        }

        // 150 seconds is inside the 120-second worker's next beat, so it is still Online. The old
        // fixed 90-second window would have called it Stale for the rest of every cycle.
        clock.Advance(TimeSpan.FromSeconds(150));
        var online = Assert.Single(await service.GetAllAsync());
        Assert.Equal(nameof(WorkerHealthState.Online), online.Health);
        Assert.False(online.Stale);

        // The presence window is now also derived from the interval (360 s), so the old fixed
        // 180-second cutoff no longer marks the healthy worker offline.
        clock.Advance(TimeSpan.FromSeconds(180));
        var stillOnline = Assert.Single(await service.GetAllAsync());
        Assert.True(stillOnline.Online);
        Assert.Equal(nameof(WorkerHealthState.Online), stillOnline.Health);

        clock.Advance(TimeSpan.FromSeconds(31));
        var offline = Assert.Single(await service.GetAllAsync());
        Assert.Equal(nameof(WorkerHealthState.Offline), offline.Health);
    }

    [Fact]
    public async Task HeartbeatAsync_DerivesThePresenceWindowFromASlowHeartbeat()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("slow-pc");
        Assert.True(created.Succeeded);

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "SLOW-PC",
                "Windows 11",
                "1.0.0",
                [],
                HeartbeatSeconds: 300));

        Assert.NotNull(response);
        Assert.Equal(900, response!.OnlineSeconds);
        Assert.Equal(WorkerTokens.MaxHeartbeatSeconds, response.MaxHeartbeatSeconds);

        // 200 seconds would be past the old fixed 180-second window.
        clock.Advance(TimeSpan.FromSeconds(200));
        var online = Assert.Single(await service.GetAllAsync());
        Assert.True(online.Online);
        Assert.Equal(nameof(WorkerHealthState.Online), online.Health);

        // Exactly three intervals is still inside the window; one more second is offline.
        clock.Advance(TimeSpan.FromSeconds(700));
        Assert.Equal(nameof(WorkerHealthState.Online), Assert.Single(await service.GetAllAsync()).Health);
        clock.Advance(TimeSpan.FromSeconds(1));
        var offline = Assert.Single(await service.GetAllAsync());
        Assert.False(offline.Online);
        Assert.Equal(nameof(WorkerHealthState.Offline), offline.Health);
    }

    [Fact]
    public async Task HeartbeatAsync_LegacyWorkerWithoutAnIntervalKeeps180Seconds()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("legacy-pc");
        Assert.True(created.Succeeded);

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("LEGACY-PC", "Windows 11", "1.0.0", []));

        Assert.NotNull(response);
        Assert.Equal(WorkerTokens.OnlineSeconds, response!.OnlineSeconds);
        Assert.Equal(WorkerTokens.MaxHeartbeatSeconds, response.MaxHeartbeatSeconds);

        clock.Advance(TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds));
        Assert.True(Assert.Single(await service.GetAllAsync()).Online);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(Assert.Single(await service.GetAllAsync()).Online);
    }

    [Fact]
    public async Task HeartbeatAsync_ClampsAHostileIntervalAndReportsTheEnforcedMaximum()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("hostile-pc");
        Assert.True(created.Succeeded);

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "HOSTILE-PC",
                "Windows 11",
                "1.0.0",
                [],
                HeartbeatSeconds: 1_000_000));

        Assert.NotNull(response);
        Assert.Equal(WorkerTokens.MaxHeartbeatSeconds, response!.MaxHeartbeatSeconds);
        Assert.Equal(
            WorkerTokens.MaxHeartbeatSeconds * WorkerTokens.HeartbeatWindowMultiplier,
            response.OnlineSeconds);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(WorkerTokens.MaxHeartbeatSeconds, (await db.Workers.AsNoTracking().SingleAsync()).HeartbeatSeconds);
        }

        // The clamped interval still produces a bounded window, not an immortal worker.
        clock.Advance(TimeSpan.FromSeconds(response.OnlineSeconds));
        Assert.True(Assert.Single(await service.GetAllAsync()).Online);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(Assert.Single(await service.GetAllAsync()).Online);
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
    public async Task RevokeAsync_FailsPendingCommandsWithTheRevokedReasonAndAuditsThem()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [])));

        var pendingId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = pendingId,
                WorkerId = created.Worker!.Id,
                Kind = "test.echo",
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = ClockNow,
                ExpiresAt = ClockNow.AddMinutes(10)
            });
            await db.SaveChangesAsync();
        }

        var revoked = await service.RevokeAsync(created.Worker!.Id);

        Assert.True(revoked.Succeeded);
        Assert.NotNull(revoked.Worker!.RevokedAt);
        await using var after = Database.CreateDbContext();
        var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == pendingId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, row.FailureReason);
        Assert.Equal(ClockNow, row.CompletedAt);
        Assert.Null(row.LeaseUntil);
        Assert.Contains("revoked", row.Error, StringComparison.OrdinalIgnoreCase);

        var audit = await after.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformMaintenanceActionKinds.WorkerCommandRevoked, audit.Kind);
        Assert.Equal(created.Worker.Id, audit.WorkerId);
        Assert.Equal(pendingId, audit.WorkerCommandId);
        Assert.Equal(nameof(WorkerCommandFailureReason.WorkerRevoked), audit.Reason);
    }

    [Fact]
    public async Task HeartbeatAsync_ReportsTheActiveRosterAsTheWorkerLaneCapacity()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var role = new Role
            {
                Name = $"lane-role-{suffix}",
                AgentName = "lane-agent",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            var active = new Project
            {
                Name = $"lane-active-{suffix}",
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            var archived = new Project
            {
                Name = $"lane-archived-{suffix}",
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev",
                ArchivedAt = ClockNow
            };
            db.AddRange(role, active, archived);
            for (var index = 0; index < 2; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    Project = active,
                    Role = role,
                    DisplayName = $"Active {index}",
                    Initials = $"A{index}",
                    Color = "#ffffff",
                    DeskIndex = index
                });
            }

            db.Agents.Add(new AgentInstance
            {
                Project = archived,
                Role = role,
                DisplayName = "Archived agent",
                Initials = "AR",
                Color = "#ffffff",
                DeskIndex = 0
            });

            // An expired externalist is history, not live capacity, and must not widen the lane.
            db.Agents.Add(new AgentInstance
            {
                Project = active,
                Role = role,
                DisplayName = "Expired externalist",
                Initials = "EX",
                Color = "#ffffff",
                DeskIndex = 2,
                TemporaryUntil = ClockNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, []));

        Assert.NotNull(response);
        // The archived project is history and must not widen the worker's lane.
        Assert.Equal(2, response!.AgentCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_StoresTheReportedRunReviewLiveLaneCapacity()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], OpenCodeLaneCapacity: 7));

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(7, (await db.Workers.AsNoTracking().SingleAsync()).OpenCodeLaneCapacity);
        }

        // An older worker reports 0 ("not reported"). It must not erase the last known width.
        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, []));

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(7, (await db.Workers.AsNoTracking().SingleAsync()).OpenCodeLaneCapacity);
        }
    }

    [Fact]
    public async Task HeartbeatAsync_PersistsTheHardwareProfileAndTheRecommendation()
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
                [],
                Hardware: FakeHardware()));

        Assert.NotNull(response);
        Assert.Equal(12, response!.RecommendedSessionCapacity);
        Assert.Equal(12, response.EffectiveSessionCapacity);
        // One active agent on an empty roster: the server never sends a lane wider than the cap.
        Assert.Equal(1, response.AgentCapacity);

        var worker = Assert.Single(await service.GetAllAsync());
        Assert.NotNull(worker.Hardware);
        Assert.Equal(8, worker.Hardware!.PhysicalCores);
        Assert.Equal(12, worker.RecommendedSessionCapacity);
        Assert.Equal(12, worker.EffectiveSessionCapacity);
        Assert.Null(worker.SessionCapacityOverride);
    }

    [Fact]
    public async Task SetCapacityOverrideAsync_BeatsTheRecommendationAndCanBeCleared()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));

        var lowered = await service.SetCapacityOverrideAsync(created.Worker!.Id, 2);

        Assert.True(lowered.Succeeded, lowered.Error);
        Assert.Equal(2, lowered.Worker!.EffectiveSessionCapacity);
        Assert.Equal(12, lowered.Worker.RecommendedSessionCapacity);
        Assert.Equal(2, lowered.Worker.SessionCapacityOverride);

        // A later heartbeat must not overwrite the operator's safe limit.
        var heartbeat = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));
        Assert.Equal(2, heartbeat!.EffectiveSessionCapacity);

        var cleared = await service.SetCapacityOverrideAsync(created.Worker.Id, null);

        Assert.True(cleared.Succeeded, cleared.Error);
        Assert.Null(cleared.Worker!.SessionCapacityOverride);
        Assert.Equal(12, cleared.Worker.EffectiveSessionCapacity);
    }

    [Fact]
    public async Task SetCapacityOverrideAsync_RejectsAnOffsetAboveTheRecommendation()
    {
        var service = CreateService(new ManualTimeProvider(ClockNow));
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));

        var tooHigh = await service.SetCapacityOverrideAsync(created.Worker!.Id, 13);

        Assert.False(tooHigh.Succeeded);
        Assert.Contains("between 1 and 12", tooHigh.Error, StringComparison.OrdinalIgnoreCase);

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Null(stored.SessionCapacityOverride);
        Assert.Equal(12, stored.EffectiveSessionCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_ClampsALegacyOverrideAboveTheRecommendation()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        // Simulate a row written by an older build that allowed a 64-session override.
        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == created.Worker!.Id);
            worker.HardwareProfileJson = System.Text.Json.JsonSerializer.Serialize(FakeHardware());
            worker.RecommendedSessionCapacity = 6;
            worker.SessionCapacityOverride = 64;
            worker.EffectiveSessionCapacity = 64;
            await db.SaveChangesAsync();
        }

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));

        Assert.NotNull(response);
        Assert.Equal(12, response!.RecommendedSessionCapacity);
        Assert.Equal(12, response.EffectiveSessionCapacity);
        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Equal(64, stored.SessionCapacityOverride);
        Assert.Equal(12, stored.EffectiveSessionCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_LoweredOverrideSurvivesAConcurrentRecommendationChange()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        var initial = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));
        Assert.Equal(12, initial!.RecommendedSessionCapacity);

        // Pause the next heartbeat after its worker row has been read, then commit the operator's
        // lower cap before the heartbeat persists its new recommendation. Without the conditional
        // update this is the exact lost-update window: the heartbeat would write effective 6 over
        // the operator's 2.
        var gate = new HeartbeatReadGateInterceptor();
        var racing = new WorkerRegistryService(
            Database.CreateRetryingFactory(options => options.AddInterceptors(gate)),
            clock);

        gate.Arm();
        var heartbeat = racing.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: SlowHardware()));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var lowered = await service.SetCapacityOverrideAsync(created.Worker!.Id, 2);
            Assert.True(lowered.Succeeded, lowered.Error);
        }
        finally
        {
            gate.Release();
        }

        var response = await heartbeat.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(response);
        // The hardware recommendation still moved to the new profile, but the operator cap is the
        // effective value and was not overwritten by the heartbeat.
        Assert.Equal(6, response!.RecommendedSessionCapacity);
        Assert.Equal(2, response.EffectiveSessionCapacity);

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Equal(2, stored.SessionCapacityOverride);
        Assert.Equal(6, stored.RecommendedSessionCapacity);
        Assert.Equal(2, stored.EffectiveSessionCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_UpdatesAChangedRecommendationWithoutAnOverride()
    {
        var service = CreateService(new ManualTimeProvider(ClockNow));
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: SlowHardware()));

        Assert.NotNull(response);
        Assert.Equal(6, response!.RecommendedSessionCapacity);
        Assert.Equal(6, response.EffectiveSessionCapacity);

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Null(stored.SessionCapacityOverride);
        Assert.Equal(6, stored.RecommendedSessionCapacity);
        Assert.Equal(6, stored.EffectiveSessionCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_WithoutAProfileReportsAndStoresTheConservativeDefault()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        // A four-agent roster would previously widen the worker lane to four. Without a profile
        // the conservative default is two, and it is the same value the page and claim use.
        await using (var db = Database.CreateDbContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var role = new Role
            {
                Name = $"unprobed-role-{suffix}",
                AgentName = "unprobed-agent",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            var project = new Project
            {
                Name = $"unprobed-{suffix}",
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            db.AddRange(role, project);
            for (var index = 0; index < 4; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    Project = project,
                    Role = role,
                    DisplayName = $"Agent {index}",
                    Initials = $"A{index}",
                    Color = "#ffffff",
                    DeskIndex = index
                });
            }

            await db.SaveChangesAsync();
        }

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, []));

        Assert.NotNull(response);
        Assert.Null(response!.RecommendedSessionCapacity);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, response.EffectiveSessionCapacity);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, response.AgentCapacity);

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Null(stored.Hardware);
        Assert.Null(stored.RecommendedSessionCapacity);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, stored.EffectiveSessionCapacity);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, stored.SessionCapacity);
    }

    [Fact]
    public async Task HeartbeatAsync_KeepsTheKnownProfileForAnOlderWorkerWithoutHardware()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: FakeHardware()));

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(null, null, null, []));

        Assert.Equal(12, response!.RecommendedSessionCapacity);
        Assert.Equal(12, response.EffectiveSessionCapacity);
    }

    private static WorkerHardwareProfile FakeHardware() => new(
        LogicalCores: 16,
        PhysicalCores: 8,
        TotalRamBytes: 32L * 1024 * 1024 * 1024,
        AvailableRamBytes: 32L * 1024 * 1024 * 1024,
        GpuName: null,
        GpuVramBytes: null,
        OperatingSystem: "Windows 11",
        Architecture: "X64",
        CapturedAt: ClockNow);

    /// <summary>A smaller machine: 4 physical cores and 16 GiB recommend six sessions.</summary>
    private static WorkerHardwareProfile SlowHardware() => new(
        LogicalCores: 8,
        PhysicalCores: 4,
        TotalRamBytes: 16L * 1024 * 1024 * 1024,
        AvailableRamBytes: 16L * 1024 * 1024 * 1024,
        GpuName: null,
        GpuVramBytes: null,
        OperatingSystem: "Windows 11",
        Architecture: "X64",
        CapturedAt: ClockNow);

    [Fact]
    public async Task CreateAsync_RejectsADuplicateName()
    {
        var service = CreateService(new ManualTimeProvider(ClockNow));
        Assert.True((await service.CreateAsync("erik-pc")).Succeeded);

        var duplicate = await service.CreateAsync("ERIK-PC");

        Assert.False(duplicate.Succeeded);
        Assert.Contains("already exists", duplicate.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HeartbeatAsync_DetectsBuildDriftAgainstThePlatformCommit()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock, new FixedBuildIdentity("abc1234"));
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "1.0.0", [], BuildCommit: "abc1234")));

        var current = Assert.Single(await service.GetAllAsync());
        Assert.Equal("abc1234", current.ExpectedBuildCommit);
        Assert.Equal(nameof(WorkerBuildState.Current), current.BuildState);
        Assert.False(current.IsStaleWorker);

        // The same worker rebuilt from another revision is the typed StaleWorker state.
        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "1.0.0", [], BuildCommit: "def5678")));

        var stale = Assert.Single(await service.GetAllAsync());
        Assert.Equal("abc1234", stale.ExpectedBuildCommit);
        Assert.Equal("def5678", stale.BuildCommit);
        Assert.Equal(nameof(WorkerBuildState.Stale), stale.BuildState);
        Assert.Equal(nameof(WorkerBuildDriftReason.CommitMismatch), stale.BuildDriftReason);
        Assert.True(stale.IsStaleWorker);

        // An older worker that cannot report a commit is Unknown, never a fabricated mismatch.
        Assert.NotNull(await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "1.0.0", [], BuildCommit: null)));

        var unknown = Assert.Single(await service.GetAllAsync());
        Assert.Equal(nameof(WorkerBuildState.Unknown), unknown.BuildState);
        Assert.Equal(nameof(WorkerBuildDriftReason.WorkerCommitMissing), unknown.BuildDriftReason);
        Assert.False(unknown.IsStaleWorker);
    }

    [Fact]
    public async Task HeartbeatAsync_StoresTheReportedFullSuiteCapSeparatelyFromSessions()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        var response = await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                null,
                null,
                null,
                [],
                Hardware: FakeHardware(),
                TestSuiteCapacity: 3));

        Assert.NotNull(response);
        Assert.Equal(12, response!.EffectiveSessionCapacity);
        Assert.Equal(3, response.EffectiveTestSuiteCapacity);

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Equal(12, stored.SessionCapacity);
        Assert.Equal(3, stored.ReportedTestSuiteCapacity);
        Assert.Equal(3, stored.TestSuiteCapacity);
    }

    [Fact]
    public async Task SetTestSuiteCapacityOverride_ChangesOnlyTheSuiteCapAndNeverTheSessionCap()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        await service.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                null,
                null,
                null,
                [],
                Hardware: FakeHardware(),
                TestSuiteCapacity: 4));

        var updated = await service.SetTestSuiteCapacityOverrideAsync(created.Worker!.Id, 2);

        Assert.True(updated.Succeeded, updated.Error);
        Assert.Equal(4, updated.Worker!.ReportedTestSuiteCapacity);
        Assert.Equal(2, updated.Worker.TestSuiteCapacityOverride);
        Assert.Equal(2, updated.Worker.TestSuiteCapacity);

        await using var db = Database.CreateDbContext();
        var row = await db.Workers.AsNoTracking().SingleAsync();
        // The coding/run limit is untouched: the suite cap is a separate question.
        Assert.Equal(12, row.EffectiveSessionCapacity);
        Assert.Equal(2, row.EffectiveTestSuiteCapacity);

        var cleared = await service.SetTestSuiteCapacityOverrideAsync(created.Worker.Id, null);
        Assert.True(cleared.Succeeded, cleared.Error);
        Assert.Null(cleared.Worker!.TestSuiteCapacityOverride);
        Assert.Equal(4, cleared.Worker.TestSuiteCapacity);
    }

    [Fact]
    public async Task SetTestSuiteCapacityOverride_RejectsAValueBelowOneOrAboveTheBound()
    {
        var clock = new ManualTimeProvider(ClockNow);
        var service = CreateService(clock);
        var created = await service.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);

        var low = await service.SetTestSuiteCapacityOverrideAsync(created.Worker!.Id, 0);
        var high = await service.SetTestSuiteCapacityOverrideAsync(
            created.Worker.Id,
            WorkerTestSuiteCapacity.HardCeiling + 1);

        Assert.False(low.Succeeded);
        Assert.False(high.Succeeded);
    }

    private WorkerRegistryService CreateService(
        TimeProvider time,
        IPlatformBuildIdentity? buildIdentity = null) =>
        new(Database.CreateFactory(), time, buildIdentity: buildIdentity);
}
