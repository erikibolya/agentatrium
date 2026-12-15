using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The in-process platform maintenance contract: only typed infrastructure and queue-empty stops
/// recover, genuine safety gates stay stopped with their typed reason, stale worker commands fail
/// once, and every action leaves one idempotent audit row.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class PlatformMaintenanceCoordinatorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InfrastructureStopWithInfrastructureRuns_RestartsAndAuditsOnce()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.OpenCodeUnavailable,
            WorkItemStatus.Ready);
        await AddTerminalRunsAsync(
            graph,
            RunFailureReason.Infrastructure,
            RunFailureReason.LeaseExpired);
        var coordinator = CreateCoordinator();

        var first = await coordinator.RunTickAsync();

        Assert.Equal(1, first.ProjectsChecked);
        Assert.Equal(1, first.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopRecovered, action.Kind);
        Assert.Equal(LoopStopReason.OpenCodeUnavailable.ToString(), action.Reason);

        var second = await coordinator.RunTickAsync();

        Assert.Equal(0, second.LoopsRecovered);
        Assert.Equal(1, await AuditCountAsync());
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
    }

    [Fact]
    public async Task QueueEmptyWithClaimableWork_Restarts()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var result = await coordinator.RunTickAsync();

        Assert.Equal(1, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(LoopStopReason.QueueEmpty.ToString(), action.Reason);
    }

    [Fact]
    public async Task DrainActive_QueueEmptyWithReadyWork_DoesNotRestartOrWriteTheRecoveryAudit()
    {
        // A4: platform maintenance must not start a loop while the deployment drain blocks claims.
        // Otherwise the loop reads Running on the board during the deploy while nothing can claim.
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        var coordinator = CreateCoordinator(gate);

        var blocked = await coordinator.RunTickAsync();

        Assert.True(blocked.SkippedForDrain);
        Assert.Equal(0, blocked.ProjectsChecked);
        Assert.Equal(0, blocked.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());

        // The drain ends: the next tick recovers exactly like the no-drain path.
        gate.AllowClaims();
        var resumed = await coordinator.RunTickAsync();

        Assert.False(resumed.SkippedForDrain);
        Assert.Equal(1, resumed.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopRecovered, action.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty.ToString(), action.Reason);
    }

    [Fact]
    public async Task DrainActive_InfrastructureStopWithInfrastructureRuns_DoesNotRestart()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.OpenCodeUnavailable,
            WorkItemStatus.Ready);
        await AddTerminalRunsAsync(graph, RunFailureReason.Infrastructure);
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        var coordinator = CreateCoordinator(gate);

        var result = await coordinator.RunTickAsync();

        Assert.True(result.SkippedForDrain);
        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());

        gate.AllowClaims();
        var resumed = await coordinator.RunTickAsync();

        Assert.Equal(1, resumed.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
    }

    [Fact]
    public async Task DrainActive_HealthReportsHeldByDrainInsteadOfReadyToRecover()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        var coordinator = CreateCoordinator(gate);

        var blocked = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.True(blocked.ClaimsBlocked);
        Assert.Equal(nameof(LoopMaintenanceDisposition.HeldByDrain), blocked.State);
        Assert.False(blocked.NeedsAttention);
        Assert.Equal(LoopStopReason.QueueEmpty.ToString(), blocked.Reason);
        Assert.Contains("drain", blocked.Detail, StringComparison.OrdinalIgnoreCase);

        gate.AllowClaims();
        var open = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.False(open.ClaimsBlocked);
        Assert.Equal(nameof(LoopMaintenanceDisposition.RestartQueueEmpty), open.State);
    }

    [Fact]
    public async Task QueueEmptyWithDependencyBlockedWork_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.ProjectId);
            var blocker = TestData.NewTask(project, "unfinished-dependency", status: WorkItemStatus.Backlog);
            db.TaskItems.Add(blocker);
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.TaskId);
            task.DependsOnTaskIds = [blocker.Id];
            await db.SaveChangesAsync();
        }

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithFutureBackoff_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.TaskId);
            task.AvailableAt = Now.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithUnstaffedRole_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var role = new Role
            {
                Name = "maintenance-unstaffed-role",
                AgentName = "maintenance-unstaffed-agent",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.TaskId);
            task.RoleId = role.Id;
            await db.SaveChangesAsync();
        }

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithWorkerCapacityBlockedWork_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.ProjectId);
            var worker = await db.Workers.SingleAsync(row => row.Id == project.DefaultWorkerId!.Value);
            worker.EffectiveSessionCapacity = 1;
            worker.RecommendedSessionCapacity = 1;

            var roleId = await db.Agents
                .Where(row => row.Id == graph.AgentId)
                .Select(row => row.RoleId)
                .SingleAsync();
            var busyAgent = new AgentInstance
            {
                ProjectId = graph.ProjectId,
                RoleId = roleId,
                DisplayName = "Maintenance Busy Agent",
                Initials = "MB",
                Color = "#000000",
                DeskIndex = 1,
                WorkerId = worker.Id
            };
            db.Agents.Add(busyAgent);

            // The ready task has an idle same-role agent; only the worker's full session cap holds
            // it back. One running task fills that cap.
            var busyTask = TestData.NewTask(project, "maintenance-busy-session", status: WorkItemStatus.Running);
            busyTask.RoleId = roleId;
            busyTask.ClaimedAgentId = busyAgent.Id;
            busyTask.StartedAt = Now.AddMinutes(-1);
            busyTask.LeaseOwner = "seed";
            busyTask.LeaseUntil = Now.AddMinutes(10);
            db.TaskItems.Add(busyTask);
            await db.SaveChangesAsync();
        }

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithArchivedProject_DoesNotStart()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.ProjectId);
            project.ArchivedAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.ProjectsChecked);
        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithAnActionableReview_Restarts()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Review);
        await AddRunAsync(graph, RunStatus.Succeeded);

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(1, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
    }

    [Fact]
    public async Task QueueEmptyWithANonActionableReview_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Review);
        await AddRunAsync(graph, RunStatus.Failed);

        var result = await CreateCoordinator().RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task InfrastructureStopWithNoProgressableWork_StaysStoppedAsAnIdleWait()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.OpenCodeUnavailable,
            WorkItemStatus.Done);
        await AddTerminalRunsAsync(graph, RunFailureReason.Infrastructure);

        var coordinator = CreateCoordinator();
        var result = await coordinator.RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(0, result.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);
        Assert.Equal(nameof(LoopMaintenanceDisposition.AwaitingWork), health.State);
        Assert.False(health.NeedsAttention);
    }

    [Fact]
    public async Task RepeatedFailureGate_StaysStoppedWithTypedReasonAndDoesNotDuplicateTheAudit()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            WorkItemStatus.Ready);
        await AddTerminalRunsAsync(
            graph,
            RunFailureReason.VerifyFailed,
            RunFailureReason.VerifyFailed,
            RunFailureReason.VerifyFailed);
        var coordinator = CreateCoordinator();

        var first = await coordinator.RunTickAsync();

        Assert.Equal(0, first.LoopsRecovered);
        Assert.Equal(1, first.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopNeedsAttention, action.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), action.Reason);

        // The board/API read reports a genuine gate as attention with its typed reason. Only this
        // disposition may raise the amber banner; a pause or an idle wait must not.
        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);
        Assert.Equal(nameof(LoopMaintenanceDisposition.NeedsAttention), health.State);
        Assert.True(health.NeedsAttention);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), health.AttentionReason);

        var second = await coordinator.RunTickAsync();

        Assert.Equal(0, second.LoopsRecovered);
        Assert.Equal(0, second.LoopsNeedingAttention);
        Assert.Equal(1, await AuditCountAsync());
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
    }

    [Theory]
    [InlineData(RunFailureReason.LeaseExpired)]
    [InlineData(RunFailureReason.LeaseLost)]
    public async Task RepeatedFailureStopWithOnlyLeaseInfrastructureRuns_RestartsInsteadOfNeedingAttention(
        RunFailureReason reason)
    {
        // Under the old classification a worker outage could stop a loop with RepeatedFailure
        // after lease expiries. The durable run evidence is infrastructure-only, so platform
        // maintenance must recover the loop instead of raising the attention banner.
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            WorkItemStatus.Ready);
        await AddTerminalRunsAsync(graph, reason, reason, reason);
        var coordinator = CreateCoordinator();

        var result = await coordinator.RunTickAsync();

        Assert.Equal(1, result.LoopsRecovered);
        Assert.Equal(0, result.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopRecovered, action.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), action.Reason);
    }

    [Fact]
    public async Task RepeatedFailureStopWithOnlyLegacyLockedDllVerifyRuns_RestartsInsteadOfNeedingAttention()
    {
        // Older workers recorded a stale test host holding a worktree DLL as VerifyFailed with the
        // MSBuild lock marker in the feedback. Platform maintenance shares the classifier with the
        // loop gate, so an infrastructure-only legacy history recovers the loop instead of showing
        // a human-attention banner.
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.RepeatedFailure,
            WorkItemStatus.Ready);
        await using (var db = Database.CreateDbContext())
        {
            var start = Now.AddMinutes(-30);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                db.Runs.Add(new Run
                {
                    TaskId = graph.TaskId,
                    AgentInstanceId = graph.AgentId,
                    Status = RunStatus.Failed,
                    FailureReason = RunFailureReason.VerifyFailed.ToString(),
                    Feedback = "error msb3026: Could not copy a worktree DLL; the file is being used by another process.",
                    Attempt = attempt,
                    StartedAt = start,
                    EndedAt = start.AddMinutes(1)
                });
                start = start.AddMinutes(2);
            }

            await db.SaveChangesAsync();
        }

        var coordinator = CreateCoordinator();
        var result = await coordinator.RunTickAsync();

        Assert.Equal(1, result.LoopsRecovered);
        Assert.Equal(0, result.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopRecovered, action.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure.ToString(), action.Reason);
    }

    [Fact]
    public async Task NoProgressGate_StaysStoppedWithTypedReason()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.NoProgress,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        await coordinator.RunTickAsync();

        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(LoopStopReason.NoProgress.ToString(), action.Reason);
    }

    [Theory]
    [InlineData(LoopStopReason.BudgetExhausted)]
    [InlineData(LoopStopReason.Deadline)]
    public async Task OtherSafetyGates_StayStoppedWithTheirTypedReason(LoopStopReason reason)
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            reason,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        await coordinator.RunTickAsync();

        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopNeedsAttention, action.Kind);
        Assert.Equal(reason.ToString(), action.Reason);
    }

    [Fact]
    public async Task HumanStop_StaysStoppedAsANormalStateWithoutAttentionOrAudit()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var first = await coordinator.RunTickAsync();

        Assert.Equal(0, first.LoopsRecovered);
        Assert.Equal(0, first.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());

        // A deliberate human stop is not a fault: the typed reason stays on the view, but it is a
        // neutral state and must never raise the amber attention banner.
        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);
        Assert.Equal(nameof(LoopMaintenanceDisposition.StoppedByHuman), health.State);
        Assert.False(health.NeedsAttention);
        Assert.Equal(LoopStopReason.StoppedByHuman.ToString(), health.Reason);
        Assert.Null(health.AttentionReason);
        Assert.Null(health.EffectiveAttentionReason);

        var second = await coordinator.RunTickAsync();

        Assert.Equal(0, second.LoopsRecovered);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task InfrastructureStopWithoutInfrastructureRuns_StaysStopped()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.UnexpectedError,
            WorkItemStatus.Ready);
        await AddSuccessfulRunAsync(graph);
        await AddTerminalRunsAsync(graph, RunFailureReason.VerifyFailed);
        var coordinator = CreateCoordinator();

        await coordinator.RunTickAsync();

        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(LoopStopReason.UnexpectedError.ToString(), action.Reason);
    }

    [Fact]
    public async Task ReviewMergeFailureWithNoClaimableWork_IsAttentionNotARestart()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Blocked,
            TaskStopReason.ReviewMergeFailed);
        var coordinator = CreateCoordinator();

        await coordinator.RunTickAsync();

        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        var action = Assert.Single(await AuditRowsAsync());
        Assert.Equal(PlatformMaintenanceActionKinds.LoopNeedsAttention, action.Kind);
        Assert.Equal(TaskStopReason.ReviewMergeFailed.ToString(), action.Reason);
    }

    [Fact]
    public async Task QueueEmptyWithoutWork_IsAnIdleWaitWithNoAudit()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Done);
        var coordinator = CreateCoordinator();

        var result = await coordinator.RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        Assert.Equal(0, result.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task QueueEmptyWithoutWork_ReportsAwaitingWorkWithoutAttentionOrReason()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Done);
        var coordinator = CreateCoordinator();

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.Equal(nameof(LoopMaintenanceDisposition.AwaitingWork), health.State);
        Assert.False(health.NeedsAttention);
        Assert.Equal(LoopStopReason.QueueEmpty.ToString(), health.Reason);
        Assert.Null(health.AttentionReason);
        Assert.Null(health.EffectiveAttentionReason);
        Assert.Contains("restart when work appears", health.Detail);
    }

    [Theory]
    [InlineData(LoopStopReason.PausedByHuman)]
    [InlineData(LoopStopReason.PausedForDeploy)]
    public async Task PausedLoop_ReportsPausedWithoutAttentionOrReason(LoopStopReason reason)
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Paused,
            reason,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.Equal(nameof(LoopMaintenanceDisposition.Paused), health.State);
        Assert.False(health.NeedsAttention);
        Assert.Equal(reason.ToString(), health.Reason);
        Assert.Null(health.AttentionReason);
        Assert.Null(health.EffectiveAttentionReason);
    }

    [Theory]
    [InlineData(LoopStopReason.PausedByHuman)]
    [InlineData(LoopStopReason.PausedForDeploy)]
    public async Task PausedLoopWithClaimableWork_StaysPausedAndWritesNoAuditOnEveryTick(LoopStopReason reason)
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Paused,
            reason,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var first = await coordinator.RunTickAsync();

        Assert.Equal(1, first.ProjectsChecked);
        Assert.Equal(0, first.LoopsRecovered);
        Assert.Equal(0, first.LoopsNeedingAttention);
        Assert.Equal(LoopStatus.Paused, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());

        var second = await coordinator.RunTickAsync();

        Assert.Equal(0, second.LoopsRecovered);
        Assert.Equal(LoopStatus.Paused, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task GetProjectHealth_ForAProjectWithoutALoopRow_DoesNotCreateOne()
    {
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            stopReason: null,
            WorkItemStatus.Done,
            createLoop: false);
        var coordinator = CreateCoordinator();

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.Equal(nameof(LoopMaintenanceDisposition.AwaitingWork), health.State);
        Assert.False(health.NeedsAttention);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.ProjectLoops.AnyAsync(loop => loop.ProjectId == graph.ProjectId));
    }

    [Fact]
    public async Task WorkerHealth_UsesTheReportedHeartbeatIntervalInsteadOfTheDefaultWindow()
    {
        var worker = await SeedWorkerAsync("slow-worker", Now.AddSeconds(-150), "abc1234", heartbeatSeconds: 120);
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Running,
            null,
            WorkItemStatus.Backlog,
            workerId: worker.Id,
            agentOverride: false);
        var coordinator = CreateCoordinator();

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        var reported = Assert.Single(health.Workers);
        Assert.Equal(nameof(WorkerHealthState.Online), reported.Health);
        Assert.False(reported.Stale);
        Assert.NotNull(reported.HeartbeatAge);
        Assert.InRange(reported.HeartbeatAge!.Value.TotalSeconds, 149, 152);
    }

    [Fact]
    public async Task AProjectWithoutAWorker_IsNotTouched()
    {
        var graph = await SeedProjectAsync(
            withWorker: false,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var result = await coordinator.RunTickAsync();

        Assert.Equal(0, result.ProjectsChecked);
        Assert.Equal(LoopStatus.Stopped, await LoopStatusAsync(graph.ProjectId));
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task TwoActiveWorkerProjects_AreBothCoveredInOnePass()
    {
        var infra = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.OpenCodeUnavailable,
            WorkItemStatus.Ready);
        await AddTerminalRunsAsync(infra, RunFailureReason.Infrastructure);
        var empty = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            WorkItemStatus.Ready);
        var coordinator = CreateCoordinator();

        var result = await coordinator.RunTickAsync();

        Assert.Equal(2, result.ProjectsChecked);
        Assert.Equal(2, result.LoopsRecovered);
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(infra.ProjectId));
        Assert.Equal(LoopStatus.Running, await LoopStatusAsync(empty.ProjectId));
    }

    [Fact]
    public async Task StaleCommands_FailWithTypedReasonsOnceAndLeaveALiveWorkerAlone()
    {
        var deadWorker = await SeedWorkerAsync("dead-worker", Now.AddMinutes(-10), "deadbeef");
        var liveWorker = await SeedWorkerAsync("live-worker", Now, "cafebabe");
        var project = await SeedProjectAsync(
            withWorker: false,
            LoopStatus.Running,
            null,
            WorkItemStatus.Backlog,
            workerId: deadWorker.Id);
        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.AddRange(
                NewCommand(deadWorker.Id, WorkerCommandStatus.Pending, Now.AddMinutes(-20), leaseUntil: null),
                NewCommand(deadWorker.Id, WorkerCommandStatus.Running, Now.AddMinutes(-15), Now.AddMinutes(-1)),
                NewCommand(liveWorker.Id, WorkerCommandStatus.Pending, Now.AddMinutes(-2), leaseUntil: null));
            await db.SaveChangesAsync();
        }

        var coordinator = CreateCoordinator();
        var first = await coordinator.RunTickAsync();

        Assert.Equal(2, first.StaleCommandsFailed);
        await using (var db = Database.CreateDbContext())
        {
            var commands = await db.WorkerCommands.AsNoTracking().OrderBy(row => row.CreatedAt).ToListAsync();
            Assert.All(commands.Take(2), command =>
            {
                Assert.Equal(WorkerCommandStatus.Failed, command.Status);
                Assert.NotNull(command.FailureReason);
                Assert.NotNull(command.Error);
            });
            Assert.Equal(WorkerCommandFailureReason.WorkerOffline, commands[0].FailureReason);
            Assert.Equal(WorkerCommandFailureReason.CommandLeaseExpired, commands[1].FailureReason);
            Assert.Equal(WorkerCommandStatus.Pending, commands[2].Status);
        }

        Assert.Equal(2, (await AuditRowsAsync()).Count);
        Assert.All(
            await AuditRowsAsync(),
            action => Assert.Equal(PlatformMaintenanceActionKinds.StaleWorkerCommandFailed, action.Kind));

        var second = await coordinator.RunTickAsync();

        Assert.Equal(0, second.StaleCommandsFailed);
        Assert.Equal(2, await AuditCountAsync());
        _ = project;
    }

    [Fact]
    public async Task WorkerHealth_ReportsTheBuildCommitHeartbeatAgeAndAssignment()
    {
        var worker = await SeedWorkerAsync("health-worker", Now.AddSeconds(-100), "abc1234");
        var graph = await SeedProjectAsync(
            withWorker: true,
            LoopStatus.Running,
            null,
            WorkItemStatus.Backlog,
            workerId: worker.Id,
            agentOverride: false);
        var coordinator = CreateCoordinator();

        var health = await coordinator.GetProjectHealthAsync(graph.ProjectId);

        Assert.Equal(nameof(LoopMaintenanceDisposition.Running), health.State);
        Assert.False(health.NeedsAttention);
        var reported = Assert.Single(health.Workers);
        Assert.Equal(worker.Id, reported.WorkerId);
        Assert.StartsWith("health-worker", reported.Name);
        Assert.Equal(nameof(WorkerHealthState.Stale), reported.Health);
        Assert.True(reported.Stale);
        Assert.Equal("abc1234", reported.BuildCommit);
        Assert.Equal("default", reported.Assignment);
        Assert.NotNull(reported.HeartbeatAge);
        Assert.InRange(reported.HeartbeatAge!.Value.TotalSeconds, 99, 102);
    }

    private PlatformMaintenanceCoordinator CreateCoordinator(MaintenanceGate? maintenanceGate = null)
    {
        var factory = Database.CreateFactory();
        var clock = new ManualTimeProvider(Now);
        var audits = new PlatformMaintenanceAuditStore(factory);
        return new PlatformMaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, clock),
            new WorkerCommandService(factory, clock, audits),
            audits,
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            Options.Create(new SupervisorOptions { MaxConsecutiveFailures = 3 }),
            NullLogger<PlatformMaintenanceCoordinator>.Instance,
            buildIdentity: null,
            queue: new DapperTaskQueue(factory, clock),
            maintenanceGate: maintenanceGate);
    }

    private async Task<ProjectGraph> SeedProjectAsync(
        bool withWorker,
        LoopStatus status,
        LoopStopReason? stopReason,
        WorkItemStatus taskStatus,
        TaskStopReason? taskStopReason = null,
        Guid? workerId = null,
        bool agentOverride = true,
        bool createLoop = true)
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"maint-project-{suffix}");
        if (withWorker && workerId is null)
        {
            var seededWorker = new WorkerNode
            {
                Name = $"maint-worker-{suffix}",
                TokenHash = Guid.NewGuid().ToString("N"),
                MachineName = "MAINT-PC",
                OperatingSystem = "Windows",
                AppVersion = "1.0.0",
                BuildCommit = "seed0000",
                LastSeenAt = Now,
                CreatedAt = Now.AddHours(-1)
            };
            db.Workers.Add(seededWorker);
            workerId = seededWorker.Id;
        }

        project.DefaultWorkerId = withWorker ? workerId : null;
        var role = new Role
        {
            Name = $"maint-role-{suffix}",
            AgentName = "maint-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Maintenance Agent",
            Initials = "MA",
            Color = "#ffffff",
            DeskIndex = 0,
            WorkerId = agentOverride ? workerId : null
        };
        var task = TestData.NewTask(project, $"maint-task-{suffix}", status: taskStatus);
        task.RoleId = role.Id;
        task.AvailableAt = Now.AddMinutes(-5);
        task.CreatedAt = Now.AddMinutes(-5);
        task.StopReason = taskStopReason;
        db.AddRange(project, role, agent, task);
        if (createLoop)
        {
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = project.Id,
                Status = status,
                StopReason = stopReason,
                UpdatedAt = Now.AddMinutes(-5),
                UpdatedBy = ProjectLoopActors.Human
            });
        }

        await db.SaveChangesAsync();
        return new ProjectGraph(project.Id, agent.Id, task.Id);
    }

    private async Task<WorkerNode> SeedWorkerAsync(
        string name,
        DateTimeOffset? lastSeenAt,
        string? buildCommit,
        int? heartbeatSeconds = null)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            TokenHash = Guid.NewGuid().ToString("N"),
            MachineName = name,
            OperatingSystem = "Windows",
            AppVersion = "1.0.0",
            BuildCommit = buildCommit,
            HeartbeatSeconds = heartbeatSeconds,
            LastSeenAt = lastSeenAt,
            CreatedAt = Now.AddHours(-1)
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private static WorkerCommand NewCommand(
        Guid workerId,
        WorkerCommandStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? leaseUntil) => new()
        {
            WorkerId = workerId,
            Kind = "test.echo",
            PayloadJson = "{}",
            Status = status,
            CreatedAt = createdAt,
            StartedAt = status == WorkerCommandStatus.Running ? createdAt : null,
            LeaseUntil = leaseUntil
        };

    private async Task AddRunAsync(ProjectGraph graph, RunStatus status)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.TaskId,
            AgentInstanceId = graph.AgentId,
            Status = status,
            FailureReason = status == RunStatus.Failed ? RunFailureReason.VerifyFailed.ToString() : null,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        });
        await db.SaveChangesAsync();
    }

    private async Task AddTerminalRunsAsync(ProjectGraph graph, params RunFailureReason[] reasons)
    {
        await using var db = Database.CreateDbContext();
        var start = Now.AddMinutes(-30);
        var attempt = 1;
        foreach (var reason in reasons)
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.TaskId,
                AgentInstanceId = graph.AgentId,
                Status = RunStatus.Failed,
                FailureReason = reason.ToString(),
                Attempt = attempt++,
                StartedAt = start,
                EndedAt = start.AddMinutes(1)
            });
            start = start.AddMinutes(2);
        }

        await db.SaveChangesAsync();
    }

    private async Task AddSuccessfulRunAsync(ProjectGraph graph)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.TaskId,
            AgentInstanceId = graph.AgentId,
            Status = RunStatus.Succeeded,
            Attempt = 9,
            StartedAt = Now.AddMinutes(-40),
            EndedAt = Now.AddMinutes(-39)
        });
        await db.SaveChangesAsync();
    }

    private async Task<LoopStatus> LoopStatusAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return (await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == projectId)).Status;
    }

    private async Task<IReadOnlyList<PlatformMaintenanceAction>> AuditRowsAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.PlatformMaintenanceActions.AsNoTracking().ToListAsync();
    }

    private async Task<int> AuditCountAsync() =>
        (await AuditRowsAsync()).Count;

    private sealed record ProjectGraph(Guid ProjectId, Guid AgentId, Guid TaskId);
}
