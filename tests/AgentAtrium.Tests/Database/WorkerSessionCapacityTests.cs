using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Worker;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The claim never starts more sessions than a worker's effective capacity, a second worker adds
/// its own independent room, and the pool width is the roster capped by the cluster's capacity.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class WorkerSessionCapacityTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task TryClaim_StopsAtTheWorkersEffectiveCapacityAndLeavesTheRestReady()
    {
        var seed = await SeedProjectAsync(agentCount: 3, workerCapacity: 2);
        var tasks = await SeedTasksAsync(seed, 3);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var third = await Queue.TryClaimAsync(seed.Project.Id, "worker-3", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);

        await using (var verify = Database.CreateDbContext())
        {
            var stored = await verify.TaskItems
                .AsNoTracking()
                .Where(task => task.ProjectId == seed.Project.Id)
                .ToListAsync();
            Assert.Equal(2, stored.Count(task => task.Status == WorkItemStatus.Running));
            var waiting = Assert.Single(stored.Where(task => task.Status == WorkItemStatus.Ready));
            Assert.Contains(waiting.Id, tasks.Select(task => task.Id));
        }

        var blocked = await Queue.GetWorkerCapacityBlockedReadyAsync(seed.Project.Id);
        Assert.NotNull(blocked);
        Assert.Equal(seed.WorkerName, blocked!.Worker);
        Assert.Equal(1, blocked.ReadyCount);
        Assert.Equal(2, blocked.EffectiveCapacity);
    }

    [Fact]
    public async Task TryClaim_TwoWorkersAddCapacityIndependently()
    {
        var first = await SeedProjectAsync(agentCount: 1, workerCapacity: 1, namePrefix: "alpha");
        var second = await SeedProjectAsync(agentCount: 2, workerCapacity: 2, namePrefix: "beta");
        await SeedTasksAsync(first, 2);
        await SeedTasksAsync(second, 3);

        var firstClaim = await Queue.TryClaimAsync(first.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var firstExtra = await Queue.TryClaimAsync(first.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var secondClaim = await Queue.TryClaimAsync(second.Project.Id, "worker-3", TimeSpan.FromMinutes(10));
        var secondExtra = await Queue.TryClaimAsync(second.Project.Id, "worker-4", TimeSpan.FromMinutes(10));
        var secondOverflow = await Queue.TryClaimAsync(second.Project.Id, "worker-5", TimeSpan.FromMinutes(10));

        Assert.NotNull(firstClaim);
        Assert.Null(firstExtra);
        Assert.NotNull(secondClaim);
        Assert.NotNull(secondExtra);
        Assert.Null(secondOverflow);
    }

    [Fact]
    public async Task HardwareAwareCapacity_SumsIndependentWorkersAndCapsAtTheRoster()
    {
        var project = await SeedProjectAsync(agentCount: 6, workerCapacity: 2, namePrefix: "capacity");
        await AddWorkerAsync("capacity-second", capacity: 3);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        // 2 + 3 = 5 worker sessions; the six-agent roster cannot run the sixth.
        Assert.Equal(5, await provider.GetCapacityAsync());

        await RevokeWorkerAsync(project.WorkerId);
        // The revoked worker no longer contributes: the remaining worker caps the pool at 3.
        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task HardwareAwareCapacity_MixedFleetKeepsAnUnprobedWorkerAtTheConservativeDefault()
    {
        var project = await SeedProjectAsync(agentCount: 6, workerCapacity: 2, namePrefix: "mixed-fleet");
        await AddWorkerAsync("mixed-fleet-legacy", capacity: null);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        // 2 (probed) + 2 (conservative default) = 4. The legacy worker is neither dropped from the
        // sum (which would cap the six-agent roster at 2) nor treated as unbounded (which would
        // leave it at 6).
        Assert.Equal(4, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task HardwareAwareCapacity_FallsBackToTheRosterWhenNoWorkerIsOnline()
    {
        var project = await SeedProjectAsync(agentCount: 3, workerCapacity: 2, namePrefix: "offline");
        await SetWorkerOfflineAsync(project.WorkerId);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        // No online worker can take a session; the server-local/legacy roster path is unchanged.
        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task Capacity_StoppedAndExpiredBoostsOpenNoSlotTheQueueRefuses()
    {
        var seed = await SeedProjectAsync(agentCount: 1, workerCapacity: 2, namePrefix: "phantom");
        var now = DateTimeOffset.UtcNow;

        // Both temporary agents stay "live" by their own TemporaryUntil, but the queue refuses
        // them: one boost is stopped and the other is active past its deadline.
        await AddTemporaryAgentAsync(
            seed,
            now.AddHours(1),
            TemporaryBoostStatus.Stopped,
            expiresAt: now.AddMinutes(-1),
            deskIndex: 100);
        await AddTemporaryAgentAsync(
            seed,
            now.AddHours(1),
            TemporaryBoostStatus.Active,
            expiresAt: now.AddMinutes(-1),
            deskIndex: 101);
        await SeedTasksAsync(seed, 3);

        var hardware = new HardwareAwareSupervisorCapacity(Database.CreateFactory());
        var hardwareCapacities = await hardware.GetProjectCapacitiesAsync([seed.Project.Id]);
        Assert.Equal(1, hardwareCapacities[seed.Project.Id]);
        Assert.Equal(hardwareCapacities.Values.Sum(), await hardware.GetCapacityAsync());

        var roster = new RosterSupervisorCapacity(Database.CreateFactory());
        var rosterCapacities = await roster.GetProjectCapacitiesAsync(null);
        Assert.Equal(1, rosterCapacities[seed.Project.Id]);
        Assert.Equal(rosterCapacities.Values.Sum(), await roster.GetCapacityAsync());

        // One permanent agent means exactly one claim: the phantom slots never appear.
        Assert.NotNull(await Queue.TryClaimAsync(seed.Project.Id, "phantom-1", TimeSpan.FromMinutes(10)));
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "phantom-2", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task TryClaim_AnAgentOnAFreeWorkerCanStillRunWhenAnotherWorkerIsFull()
    {
        // One project, but one agent is pinned to a genuinely full worker and one to a free worker.
        // The queue must use the free agent rather than wait for the pinned one.
        var seed = await SeedProjectAsync(agentCount: 2, workerCapacity: 1, namePrefix: "mixed");
        var freeWorker = await AddWorkerAsync("mixed-free", capacity: 1);
        Guid pinnedAgentId;
        Guid freeAgentId;

        await using (var db = Database.CreateDbContext())
        {
            var pinned = await db.Agents
                .Where(agent => agent.ProjectId == seed.Project.Id)
                .OrderBy(agent => agent.DeskIndex)
                .FirstAsync();
            pinned.WorkerId = seed.WorkerId;
            pinnedAgentId = pinned.Id;
            var free = await db.Agents
                .Where(agent => agent.ProjectId == seed.Project.Id)
                .OrderByDescending(agent => agent.DeskIndex)
                .FirstAsync();
            free.WorkerId = freeWorker.Id;
            freeAgentId = free.Id;

            // Really fill the pinned worker with a Running task. Without this row the test only
            // proves two idle agents can each claim, not that a full worker is skipped.
            var now = DateTimeOffset.UtcNow;
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = seed.Project.Id,
                RoleId = seed.RoleId,
                Title = $"already-running-{Guid.NewGuid():N}",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Running,
                Priority = 0,
                CreatedAt = now.AddMinutes(-20),
                AvailableAt = now.AddMinutes(-20),
                StartedAt = now.AddMinutes(-1),
                LeaseOwner = "seed",
                LeaseUntil = now.AddMinutes(10),
                ClaimedAgentId = pinned.Id
            });
            await db.SaveChangesAsync();
        }

        await SeedTasksAsync(seed, 2);

        var blockedBefore = await Queue.GetWorkerCapacityBlockedReadyAsync(seed.Project.Id);
        Assert.NotNull(blockedBefore);
        Assert.Equal(seed.WorkerName, blockedBefore!.Worker);
        Assert.Equal(1, blockedBefore.EffectiveCapacity);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-2", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        // The free agent was used, not the pinned agent whose worker is full.
        Assert.Equal(freeAgentId, first!.Task.ClaimedAgentId);
        Assert.NotEqual(pinnedAgentId, first.Task.ClaimedAgentId);
        // Now both machines are full, so the remaining task waits.
        Assert.Null(second);
    }

    [Fact]
    public async Task TryClaim_UsesTheConservativeDefaultForAWorkerWithoutAHardwareProfile()
    {
        var seed = await SeedProjectAsync(agentCount: 3, workerCapacity: null, namePrefix: "unprobed");
        await SeedTasksAsync(seed, 3);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var third = await Queue.TryClaimAsync(seed.Project.Id, "worker-3", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);

        var blocked = await Queue.GetWorkerCapacityBlockedReadyAsync(seed.Project.Id);
        Assert.NotNull(blocked);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, blocked!.EffectiveCapacity);

        // The page must show the same cap the queue enforced.
        var registry = await ReadWorkerViewAsync(seed.WorkerId);
        Assert.Equal(WorkerHardwareCapacity.DefaultWithoutProfile, registry.SessionCapacity);
    }

    [Fact]
    public async Task LoweredOverride_SurvivesAConcurrentHeartbeatAndTheClaimStopsAtIt()
    {
        var seed = await SeedProjectAsync(agentCount: 6, workerCapacity: 12, namePrefix: "capacity-race");
        var token = WorkerTokens.Create();
        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == seed.WorkerId);
            worker.TokenHash = WorkerTokens.Hash(token);
            worker.HardwareProfileJson = JsonSerializer.Serialize(FakeHardware());
            worker.HardwareProbedAt = DateTimeOffset.UtcNow;
            worker.RecommendedSessionCapacity = 12;
            worker.EffectiveSessionCapacity = 12;
            await db.SaveChangesAsync();
        }

        // The heartbeat reads the old override (none) while paused, then the operator lowers the cap
        // and the heartbeat resumes with a new hardware recommendation. The persisted effective cap
        // must stay at the operator's two sessions; the claim below proves the scheduler agrees.
        var gate = new HeartbeatReadGateInterceptor();
        var heartbeatService = new WorkerRegistryService(
            Database.CreateRetryingFactory(options => options.AddInterceptors(gate)),
            TimeProvider.System);
        var overrideService = new WorkerRegistryService(
            Database.CreateFactory(),
            TimeProvider.System);

        gate.Arm();
        var heartbeat = heartbeatService.HeartbeatAsync(
            token,
            new WorkerHeartbeatRequest(null, null, null, [], Hardware: SlowHardware()));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var lowered = await overrideService.SetCapacityOverrideAsync(seed.WorkerId, 2);
            Assert.True(lowered.Succeeded, lowered.Error);
        }
        finally
        {
            gate.Release();
        }

        var response = await heartbeat.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(response);
        Assert.Equal(6, response!.RecommendedSessionCapacity);
        Assert.Equal(2, response.EffectiveSessionCapacity);

        var view = await ReadWorkerViewAsync(seed.WorkerId);
        Assert.Equal(2, view.SessionCapacityOverride);
        Assert.Equal(6, view.RecommendedSessionCapacity);
        Assert.Equal(2, view.SessionCapacity);

        await SeedTasksAsync(seed, 3);
        Assert.NotNull(await Queue.TryClaimAsync(seed.Project.Id, "race-1", TimeSpan.FromMinutes(10)));
        Assert.NotNull(await Queue.TryClaimAsync(seed.Project.Id, "race-2", TimeSpan.FromMinutes(10)));
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "race-3", TimeSpan.FromMinutes(10)));

        var blocked = await Queue.GetWorkerCapacityBlockedReadyAsync(seed.Project.Id);
        Assert.NotNull(blocked);
        Assert.Equal(seed.WorkerName, blocked!.Worker);
        Assert.Equal(2, blocked.EffectiveCapacity);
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
        CapturedAt: DateTimeOffset.UtcNow);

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
        CapturedAt: DateTimeOffset.UtcNow);

    [Fact]
    public async Task TryClaim_ConcurrentClaimsNeverExceedTheWorkerCap()
    {
        var seed = await SeedProjectAsync(agentCount: 5, workerCapacity: 2, namePrefix: "concurrent");
        await SeedTasksAsync(seed, 5);

        // The queue is designed for concurrent claimants: two supervisor instances may race the
        // same worker. The transaction-scoped worker lock must keep the count honest.
        var claims = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(index => Queue.TryClaimAsync(
                seed.Project.Id,
                $"concurrent-{index}",
                TimeSpan.FromMinutes(10))));

        var claimed = claims.Count(claim => claim is not null);
        Assert.InRange(claimed, 1, 2);

        // Fill any remaining slot sequentially; the total must stop exactly at the cap.
        while (await Queue.TryClaimAsync(seed.Project.Id, "concurrent-fill", TimeSpan.FromMinutes(10)) is not null)
        {
            claimed++;
            Assert.True(claimed <= 2);
        }

        Assert.Equal(2, claimed);
        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.TaskItems.CountAsync(task =>
                task.ProjectId == seed.Project.Id && task.Status == WorkItemStatus.Running));
        Assert.Equal(
            3,
            await db.TaskItems.CountAsync(task =>
                task.ProjectId == seed.Project.Id && task.Status == WorkItemStatus.Ready));
    }

    [Fact]
    public async Task TryClaim_ComputesTheLeaseAfterWaitingForTheWorkerAdvisoryLock()
    {
        // A claimant that loses the worker lock race is blocked inside its transaction. The lease
        // must be read after that wait, or it is already expired when the claim commits.
        var seed = await SeedProjectAsync(agentCount: 1, workerCapacity: 1, namePrefix: "lease-lock");
        await SeedTasksAsync(seed, 1);

        await using var lockConnection = new NpgsqlConnection(Database.ConnectionString);
        await lockConnection.OpenAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0));",
            lockConnection,
            lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", seed.WorkerId.ToString("D"));
            await lockCommand.ExecuteNonQueryAsync();
        }

        var lease = TimeSpan.FromSeconds(1);
        var claimTask = Queue.TryClaimAsync(seed.Project.Id, "lease-lock-worker", lease);

        var releasedAt = DateTimeOffset.UtcNow;
        try
        {
            // Wait until the claim is really parked on the worker lock, then stay past the whole
            // lease. A timestamp taken before the wait would be expired at commit.
            await WaitForAdvisoryLockWaiterAsync();
            await Task.Delay(lease + TimeSpan.FromMilliseconds(750));
            releasedAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            // Always release the lock so the claim finishes even when an assertion above fails.
            await lockTransaction.CommitAsync();
        }

        var claim = Assert.IsType<TaskClaim>(await claimTask.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.NotNull(claim.Task.StartedAt);
        Assert.True(
            claim.Task.StartedAt.Value >= releasedAt,
            $"StartedAt {claim.Task.StartedAt:o} must be after the worker lock release at {releasedAt:o}.");
        Assert.True(
            claim.LeaseUntil > releasedAt,
            $"LeaseUntil {claim.LeaseUntil:o} was already expired when the claim committed after {releasedAt:o}.");
        Assert.InRange(
            claim.LeaseUntil - claim.Task.StartedAt.Value,
            lease - TimeSpan.FromMilliseconds(1),
            lease + TimeSpan.FromMilliseconds(1));

        // The returned lease is live, so recovery leaves the claim alone at its own expiry instant.
        Assert.Equal(0, await Queue.RecoverExpiredAsync(seed.Project.Id, claim.LeaseUntil));

        // Once genuinely expired, the normal recovery path requeues the task.
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == claim.TaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    task => task.LeaseUntil,
                    DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        Assert.Equal(1, await Queue.RecoverExpiredAsync(seed.Project.Id, DateTimeOffset.UtcNow));
        var recovered = await ReadTaskAsync(claim.TaskId);
        Assert.Equal(WorkItemStatus.Ready, recovered.Status);
        Assert.Null(recovered.LeaseOwner);
        Assert.Null(recovered.LeaseUntil);
    }

    [Fact]
    public async Task ProjectCapacities_CapTheRosterWithTheClusterRoomAcrossProjects()
    {
        // Two projects share one worker with three session slots. The per-project breakdown the
        // supervisor pool sums must add up to the cluster room, never to the whole roster.
        var alpha = await SeedProjectAsync(agentCount: 4, workerCapacity: 3, namePrefix: "alpha");
        var beta = await SeedProjectAsync(agentCount: 2, workerCapacity: 3, namePrefix: "beta");
        // The second seeded worker represents a second machine, so the cluster has 6 slots here.
        // Revoke it to keep the single three-slot worker as the only room.
        await RevokeWorkerAsync(beta.WorkerId);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());
        var capacities = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);

        Assert.True(capacities.ContainsKey(alpha.Project.Id));
        Assert.True(capacities.ContainsKey(beta.Project.Id));
        Assert.Equal(3, capacities.Values.Sum());
        Assert.InRange(capacities[alpha.Project.Id], 1, 4);
        Assert.InRange(capacities[beta.Project.Id], 0, 2);
        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task ProjectCapacities_KeepTheWholeRosterWhenTheClusterHasRoom()
    {
        var alpha = await SeedProjectAsync(agentCount: 2, workerCapacity: 8, namePrefix: "roomy-alpha");
        var beta = await SeedProjectAsync(agentCount: 1, workerCapacity: 8, namePrefix: "roomy-beta");

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());
        var capacities = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);

        Assert.Equal(2, capacities[alpha.Project.Id]);
        Assert.Equal(1, capacities[beta.Project.Id]);
        // 2 + 1 agents fit in the 16-slot cluster; no project is trimmed.
        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    private async Task<Seed> SeedProjectAsync(
        int agentCount,
        int? workerCapacity,
        string namePrefix = "capacity")
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();

        var worker = new WorkerNode
        {
            Name = $"{namePrefix}-{suffix}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = workerCapacity,
            RecommendedSessionCapacity = workerCapacity,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);

        var role = new Role
        {
            Name = $"{namePrefix}-role-{suffix}",
            AgentName = $"{namePrefix}-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Roles.Add(role);

        var project = new Project
        {
            Name = $"{namePrefix}-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            VerifyCommand = "true"
        };
        db.Projects.Add(project);

        for (var index = 0; index < agentCount; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = $"{namePrefix} agent {index}",
                Initials = $"{namePrefix[..1].ToUpperInvariant()}{index}",
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        await db.SaveChangesAsync();
        return new Seed(project, worker.Id, worker.Name, role.Id);
    }

    private async Task<List<TaskItem>> SeedTasksAsync(Seed seed, int count)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var tasks = new List<TaskItem>(count);
        for (var index = 0; index < count; index++)
        {
            tasks.Add(new TaskItem
            {
                ProjectId = seed.Project.Id,
                RoleId = seed.RoleId,
                Title = $"task-{index}-{Guid.NewGuid():N}",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Ready,
                Priority = index,
                CreatedAt = now.AddMinutes(-10 + index),
                AvailableAt = now.AddMinutes(-1),
                DependsOnTaskIds = []
            });
        }

        db.TaskItems.AddRange(tasks);
        await db.SaveChangesAsync();
        return tasks;
    }

    private async Task AddTemporaryAgentAsync(
        Seed seed,
        DateTimeOffset temporaryUntil,
        TemporaryBoostStatus status,
        DateTimeOffset? expiresAt,
        int deskIndex)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var boost = new TemporaryBoost
        {
            ProjectId = seed.Project.Id,
            Mode = TemporaryBoostMode.Duration,
            Status = status,
            RequestedAgents = 1,
            GrantedAgents = 1,
            ExpiresAt = expiresAt,
            CreatedAt = now.AddMinutes(-5),
            StatusChangedAt = now.AddMinutes(-1)
        };
        db.TemporaryBoosts.Add(boost);
        db.Agents.Add(new AgentInstance
        {
            ProjectId = seed.Project.Id,
            RoleId = seed.RoleId,
            DisplayName = $"Temporary {deskIndex}",
            Initials = "TP",
            Color = "#ffffff",
            DeskIndex = deskIndex,
            TemporaryUntil = temporaryUntil,
            TemporaryBoost = boost
        });
        await db.SaveChangesAsync();
    }

    private async Task<WorkerNode> AddWorkerAsync(string name, int? capacity)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = capacity,
            RecommendedSessionCapacity = capacity,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task RevokeWorkerAsync(Guid workerId)
    {
        await using var db = Database.CreateDbContext();
        await db.Workers
            .Where(worker => worker.Id == workerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                worker => worker.RevokedAt,
                DateTimeOffset.UtcNow));
    }

    private async Task SetWorkerOfflineAsync(Guid workerId)
    {
        await using var db = Database.CreateDbContext();
        await db.Workers
            .Where(worker => worker.Id == workerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                worker => worker.LastSeenAt,
                DateTimeOffset.UtcNow.AddSeconds(-(WorkerTokens.OnlineSeconds + 60))));
    }

    private async Task<WorkerView> ReadWorkerViewAsync(Guid workerId)
    {
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        return (await registry.GetAsync(workerId))!;
    }

    private async Task WaitForAdvisoryLockWaiterAsync()
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var probe = new NpgsqlConnection(Database.ConnectionString);
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COUNT(*)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND NOT granted
                  AND database = (SELECT oid FROM pg_database WHERE datname = current_database());
                """,
                probe);
            if ((long)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("The claim never parked on the worker advisory lock.");
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private sealed record Seed(Project Project, Guid WorkerId, string WorkerName, Guid RoleId);
}
