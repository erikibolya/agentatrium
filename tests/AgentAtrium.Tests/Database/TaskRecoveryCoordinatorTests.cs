using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// R1 recovery: the eligibility policy, the failure-signature fence, the supplied-plan state
/// machine, remediation siblings and the human-retry path. There is no triage run in R1, so every
/// plan here is a fixture driven through <see cref="TaskRecoveryCoordinator"/>.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskRecoveryCoordinatorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private const string RetryPlanJson = """
        {
          "action": "retry",
          "summary": "Retry with the reviewer findings.",
          "guidance": "Fix the failing parser test and keep the new null check."
        }
        """;

    private const string RemediationPlanJson = """
        {
          "action": "remediate",
          "summary": "The verify command failed on the parser; repair it first.",
          "remediation": [
            {
              "title": "Repair the failing parser test",
              "role": "Programmer",
              "description": "Update the parser test to the new token shape and keep production code unchanged.",
              "acceptanceCriteria": "dotnet test AgentAtrium.slnx passes.",
              "priority": 1,
              "maxAttempts": 3
            }
          ]
        }
        """;

    // R-01: a protected stop is never auto-retried.
    [Theory]
    [InlineData(TaskStopReason.BudgetExhausted, LoopStopReason.None)]
    [InlineData(TaskStopReason.MaxAttempts, LoopStopReason.Deadline)]
    [InlineData(TaskStopReason.MaxAttempts, LoopStopReason.StoppedByHuman)]
    [InlineData(TaskStopReason.MaxAttempts, LoopStopReason.PausedByHuman)]
    public async Task ProtectedStop_IsSkippedAndNeverCallsRetry(
        TaskStopReason taskStopReason,
        LoopStopReason loopStopReason)
    {
        var graph = await SeedRecoveryGraphAsync(
            taskStopReason,
            loopStopReason == LoopStopReason.None ? null : loopStopReason);
        var coordinator = CreateCoordinator(out var retry);

        var result = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.False(result.Created);
        Assert.Null(result.RecoveryId);
        Assert.Equal(RecoveryEligibilityDecision.Skip, result.Decision);
        Assert.Equal(RecoveryEligibilityReason.ProtectedStop, result.Reason);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(0, await CountRecoveriesAsync(graph.BlockedTask.Id));
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    [Fact]
    public async Task BlockWithoutARun_EscalatesWithoutSpendingARetry()
    {
        var graph = await SeedRecoveryGraphAsync(withRun: false);
        var coordinator = CreateCoordinator(out var retry);

        var result = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.True(result.Created);
        Assert.Equal(TaskRecoveryStatus.Escalated, result.Status);
        Assert.Equal(RecoveryEligibilityReason.NoRunEvidence, result.Reason);
        Assert.Equal(0, retry.CallCount);

        var recovery = await ReadRecoveryAsync(result.RecoveryId!.Value);
        Assert.Equal(TaskRecoveryStatus.Escalated, recovery.Status);
        Assert.Equal(TaskRecoveryAction.Escalate, recovery.Action);
        Assert.NotNull(recovery.EscalatedAt);
        Assert.Contains("no run evidence", recovery.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    // R-03: the same failure signature cannot be recovered twice.
    [Fact]
    public async Task SecondBlockWithTheSameSignature_IsRefusedAndNeverCallsRetryAgain()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var first = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);
        Assert.True(first.Created);
        Assert.Equal(TaskRecoveryStatus.Pending, first.Status);

        var applied = await coordinator.ApplyPlanAsync(first.RecoveryId!.Value, RetryPlanJson);
        Assert.True(applied.Succeeded);
        Assert.True(applied.Retried);
        Assert.Equal(1, retry.CallCount);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);

        // The same evidence blocks again: same stop reason, same latest run and commit.
        await UpdateTaskAsync(
            graph.BlockedTask.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.AgentAttempts = 3;
                task.Attempts = 3;
                task.StopReason = TaskStopReason.VerifyFailed;
                task.StopDetail = "Attempt 4 failed with the same evidence.";
            });

        var second = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.False(second.Created);
        Assert.Equal(RecoveryEligibilityReason.DuplicateSignature, second.Reason);
        Assert.Equal(first.FailureSignature, second.FailureSignature);
        Assert.Equal(1, retry.CallCount);
        Assert.Equal(1, await CountRecoveriesAsync(graph.BlockedTask.Id));
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    [Fact]
    public async Task UniqueIndex_RejectsASecondRecoveryWithTheSameTaskAndSignature()
    {
        var graph = await SeedRecoveryGraphAsync();
        await using var db = Database.CreateDbContext();
        db.TaskRecoveries.Add(NewRecovery(graph, "VerifyFailed@same#same"));
        await db.SaveChangesAsync();

        db.TaskRecoveries.Add(NewRecovery(graph, "VerifyFailed@same#same"));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(1, await CountRecoveriesAsync(graph.BlockedTask.Id));
    }

    // R-06 (state): a malformed or oversized plan escalates and spends no retry.
    [Fact]
    public async Task MalformedPlan_EscalatesAndDoesNotCallRetry()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var result = await coordinator.ApplyPlanAsync(
            created.RecoveryId!.Value,
            """{"action":"retry","summary":""");

        Assert.False(result.Succeeded);
        Assert.Equal(TaskRecoveryStatus.Escalated, result.Status);
        Assert.Equal(TaskRecoveryAction.Escalate, result.Action);
        Assert.Equal(0, retry.CallCount);

        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.Equal(TaskRecoveryStatus.Escalated, recovery.Status);
        Assert.NotNull(recovery.EscalatedAt);
        Assert.Contains("rejected", recovery.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);

        await using var db = Database.CreateDbContext();
        Assert.True(await db.RunEvents.AnyAsync(
            row => row.RunId == graph.LatestRun!.Id
                && row.Type == TaskRecoveryCoordinator.EscalatedEventType));
    }

    [Fact]
    public async Task OversizedPlan_EscalatesAndDoesNotCallRetry()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var result = await coordinator.ApplyPlanAsync(
            created.RecoveryId!.Value,
            new string('x', 64_001));

        Assert.False(result.Succeeded);
        Assert.Equal(TaskRecoveryStatus.Escalated, result.Status);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    // R-08: the project kill switch and the per-task daily cap.
    [Fact]
    public async Task ProjectKillSwitch_SkipsRecoveryAndLeavesTheTaskBlocked()
    {
        var graph = await SeedRecoveryGraphAsync(autoRecoveryEnabled: false);
        var coordinator = CreateCoordinator(out var retry);

        var result = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.False(result.Created);
        Assert.Equal(RecoveryEligibilityReason.ProjectDisabled, result.Reason);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(0, await CountRecoveriesAsync(graph.BlockedTask.Id));
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    [Fact]
    public async Task DailyCap_SkipsRecoveryAfterTheConfiguredNumberOfRecoveries()
    {
        var graph = await SeedRecoveryGraphAsync(dailyCap: 1);
        await using (var db = Database.CreateDbContext())
        {
            db.TaskRecoveries.Add(NewRecovery(
                graph,
                "MaxAttempts@prior#prior",
                status: TaskRecoveryStatus.Escalated,
                createdAt: Now.AddHours(-2)));
            await db.SaveChangesAsync();
        }

        var coordinator = CreateCoordinator(out var retry);
        var result = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.False(result.Created);
        Assert.Equal(RecoveryEligibilityReason.DailyCapReached, result.Reason);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(1, await CountRecoveriesAsync(graph.BlockedTask.Id));
    }

    // R-10: a human Retry is never blocked by an active recovery.
    [Fact]
    public async Task HumanRetry_StillWorksWhileARecoveryIsPending()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);
        Assert.True(created.Created);
        Assert.Equal(TaskRecoveryStatus.Pending, created.Status);

        var human = await retry.RetryBlockedAsync(graph.BlockedTask.Id, actor: TaskRetryActors.Human);

        Assert.True(human.Succeeded);
        Assert.Equal(1, retry.CallCount);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.Equal(TaskRecoveryStatus.Pending, recovery.Status);
    }

    // R-12: a normal, unblocked task is unchanged.
    [Fact]
    public async Task NormalTask_IsSkippedAndUnchanged()
    {
        var graph = await SeedRecoveryGraphAsync(blocked: false);
        var before = await ReadTaskAsync(graph.BlockedTask.Id);
        var coordinator = CreateCoordinator(out var retry);

        var result = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        Assert.False(result.Created);
        Assert.Equal(RecoveryEligibilityReason.TaskNotBlocked, result.Reason);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(0, await CountRecoveriesAsync(graph.BlockedTask.Id));
        var after = await ReadTaskAsync(graph.BlockedTask.Id);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Description, after.Description);
        Assert.Equal(before.StopReason, after.StopReason);
    }

    [Fact]
    public async Task ValidRetryPlan_ResetsTheTaskWakesTheLoopAndEmitsTheEvents()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var result = await coordinator.ApplyPlanAsync(created.RecoveryId!.Value, RetryPlanJson);

        Assert.True(result.Succeeded);
        Assert.True(result.Retried);
        Assert.Equal(TaskRecoveryStatus.Applied, result.Status);
        Assert.Equal(TaskRecoveryAction.Retry, result.Action);
        Assert.Equal(1, retry.CallCount);
        Assert.Equal("Fix the failing parser test and keep the new null check.", retry.LastGuidance);

        var task = await ReadTaskAsync(graph.BlockedTask.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);
        // The plan's guidance is persisted on the retry fields, ready for the next claim to render
        // into the run prompt; the description itself is never rewritten.
        Assert.Equal("Fix the failing parser test and keep the new null check.", task.RetryGuidance);
        Assert.Equal(TaskRecoveryActors.Orchestrator, task.RetryGuidanceActor);
        Assert.True(task.RetryGuidancePending);

        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.Equal(TaskRecoveryStatus.Applied, recovery.Status);
        Assert.Equal(TaskRecoveryAction.Retry, recovery.Action);
        Assert.NotNull(recovery.RetryAt);
        Assert.NotNull(recovery.AppliedAt);
        Assert.Equal(RetryPlanJson, recovery.PlanJson);

        await using var db = Database.CreateDbContext();
        var eventTypes = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == graph.LatestRun!.Id)
            .Select(row => row.Type)
            .ToListAsync();
        Assert.Contains(TaskRecoveryCoordinator.CreatedEventType, eventTypes);
        Assert.Contains(TaskRecoveryCoordinator.PlanAcceptedEventType, eventTypes);
        Assert.Contains(TaskRecoveryCoordinator.RetryRequestedEventType, eventTypes);
        var retried = await db.RunEvents.AsNoTracking().SingleAsync(
            row => row.RunId == graph.LatestRun!.Id
                && row.Type == TaskRecoveryCoordinator.RetryRequestedEventType);
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.True(payload.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal(
            "Fix the failing parser test and keep the new null check.",
            payload.RootElement.GetProperty("guidance").GetString());
    }

    [Fact]
    public async Task RemediatePlan_CreatesSiblingTasksAndRetriesOnlyAfterTheyAreDone()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var applied = await coordinator.ApplyPlanAsync(created.RecoveryId!.Value, RemediationPlanJson);

        Assert.True(applied.Succeeded);
        Assert.False(applied.Retried);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);

        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.Equal(TaskRecoveryStatus.Applied, recovery.Status);
        Assert.Equal(TaskRecoveryAction.Remediate, recovery.Action);
        Assert.Single(recovery.RemediationTaskIds);

        var remediation = await ReadTaskAsync(recovery.RemediationTaskIds[0]);
        Assert.Equal(WorkItemStatus.Ready, remediation.Status);
        Assert.Equal(graph.BlockedTask.ParentTaskId, remediation.ParentTaskId);
        Assert.Equal(graph.ProgrammerRole.Id, remediation.RoleId);
        Assert.Equal("Repair the failing parser test", remediation.Title);
        Assert.Empty(remediation.DependsOnTaskIds);

        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.RunEvents.AnyAsync(
                row => row.RunId == graph.LatestRun!.Id
                    && row.Type == TaskRecoveryCoordinator.RemediationCreatedEventType));
        }

        // The original task is not retried while the remediation is still Ready.
        var waiting = await coordinator.FinishAsync(created.RecoveryId!.Value);
        Assert.False(waiting.Succeeded);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);

        await UpdateTaskAsync(remediation.Id, task => task.Status = WorkItemStatus.Done);

        var finished = await coordinator.FinishAsync(created.RecoveryId!.Value);

        Assert.True(finished.Succeeded);
        Assert.True(finished.Retried);
        Assert.Equal(1, retry.CallCount);
        Assert.Contains(recovery.RemediationTaskIds[0].ToString("N"), retry.LastGuidance, StringComparison.Ordinal);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);

        var after = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.NotNull(after.RetryAt);
    }

    [Fact]
    public async Task Remediation_WithATeamProgrammerPresent_ResolvesTheSharedProgrammer()
    {
        var graph = await SeedRecoveryGraphAsync();
        var foreignProgrammerId = await SeedForeignTeamRolesAsync();
        var coordinator = CreateCoordinator(out _);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var applied = await coordinator.ApplyPlanAsync(created.RecoveryId!.Value, RemediationPlanJson);

        Assert.True(applied.Succeeded, applied.Error);
        Assert.Equal(TaskRecoveryStatus.Applied, applied.Status);
        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        var remediation = await ReadTaskAsync(Assert.Single(recovery.RemediationTaskIds));
        Assert.Equal(graph.ProgrammerRole.Id, remediation.RoleId);
        Assert.NotEqual(foreignProgrammerId, remediation.RoleId);

        await using var db = Database.CreateDbContext();
        var role = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == remediation.RoleId);
        Assert.Null(role.TeamId);
    }

    [Fact]
    public async Task FailedRemediation_EscalatesWithoutRetryingTheOriginal()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);
        await coordinator.ApplyPlanAsync(created.RecoveryId!.Value, RemediationPlanJson);
        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        await UpdateTaskAsync(
            recovery.RemediationTaskIds[0],
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.MaxAttempts;
            });

        var result = await coordinator.FinishAsync(created.RecoveryId!.Value);

        Assert.False(result.Succeeded);
        Assert.Equal(TaskRecoveryStatus.Escalated, result.Status);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
    }

    [Fact]
    public async Task Cancel_StopsTheRecoveryAndLeavesTheTaskBlocked()
    {
        var graph = await SeedRecoveryGraphAsync();
        var coordinator = CreateCoordinator(out var retry);
        var created = await coordinator.CreateRecoveryAsync(graph.BlockedTask.Id);

        var result = await coordinator.CancelAsync(created.RecoveryId!.Value);

        Assert.True(result.Succeeded);
        Assert.Equal(TaskRecoveryStatus.Cancelled, result.Status);
        Assert.Equal(0, retry.CallCount);
        Assert.Equal(WorkItemStatus.Blocked, (await ReadTaskAsync(graph.BlockedTask.Id)).Status);
        var recovery = await ReadRecoveryAsync(created.RecoveryId!.Value);
        Assert.NotNull(recovery.CancelledAt);

        await using var db = Database.CreateDbContext();
        Assert.True(await db.RunEvents.AnyAsync(
            row => row.RunId == graph.LatestRun!.Id
                && row.Type == TaskRecoveryCoordinator.CancelledEventType));
    }

    private TaskRecoveryCoordinator CreateCoordinator(out CountingRetryService retry)
    {
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        var events = new RunEventStore(factory, time);
        var inner = new TaskRetryService(
            factory,
            events,
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            new ProjectLoopStore(factory, time),
            time,
            NullLogger<TaskRetryService>.Instance);
        retry = new CountingRetryService(inner);
        return new TaskRecoveryCoordinator(
            factory,
            retry,
            events,
            time,
            NullLogger<TaskRecoveryCoordinator>.Instance);
    }

    private async Task<RecoveryGraph> SeedRecoveryGraphAsync(
        TaskStopReason stopReason = TaskStopReason.VerifyFailed,
        LoopStopReason? loopStopReason = null,
        bool autoRecoveryEnabled = true,
        int dailyCap = 2,
        bool blocked = true,
        bool withRun = true)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"recovery-project-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            CreatedAt = Now,
            AutoRecoveryEnabled = autoRecoveryEnabled,
            RecoveryDailyCap = dailyCap
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var parent = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = $"Parent goal {suffix}",
            Description = "parent",
            AcceptanceCriteria = "parent",
            Status = WorkItemStatus.Backlog,
            CreatedAt = Now.AddMinutes(-40)
        };
        var blockedTask = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = $"Blocked task {suffix}",
            Description = "Original task text.",
            AcceptanceCriteria = "The original acceptance criteria.",
            Status = blocked ? WorkItemStatus.Blocked : WorkItemStatus.Ready,
            Priority = 2,
            Attempts = 3,
            AgentAttempts = 3,
            MaxAttempts = 3,
            StopReason = blocked ? stopReason : null,
            StopDetail = blocked ? "Attempt 3 failed." : null,
            ParentTaskId = parent.Id,
            CreatedAt = Now.AddMinutes(-30),
            AvailableAt = Now.AddMinutes(-30)
        };

        db.AddRange(project, programmer, agent, parent, blockedTask);
        if (loopStopReason is { } loopReason)
        {
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = project.Id,
                Status = LoopStatus.Stopped,
                StopReason = loopReason,
                StopDetail = "Seeded by TaskRecoveryCoordinatorTests.",
                UpdatedAt = Now,
                UpdatedBy = ProjectLoopActors.Supervisor
            });
        }

        Run? run = null;
        if (withRun)
        {
            run = new Run
            {
                TaskId = blockedTask.Id,
                AgentInstanceId = agent.Id,
                Status = RunStatus.Failed,
                Attempt = 3,
                FailureReason = stopReason.ToString(),
                StartedAt = Now.AddMinutes(-20),
                EndedAt = Now.AddMinutes(-15),
                CommitSha = "abc123def456",
                CostUsd = 0.25m
            };
            db.Runs.Add(run);
        }

        await db.SaveChangesAsync();
        return new RecoveryGraph(project, programmer, agent, parent, blockedTask, run);
    }

    private static TaskRecovery NewRecovery(
        RecoveryGraph graph,
        string signature,
        TaskRecoveryStatus status = TaskRecoveryStatus.Escalated,
        DateTimeOffset? createdAt = null) =>
        new()
        {
            ProjectId = graph.Project.Id,
            TaskId = graph.BlockedTask.Id,
            Status = status,
            FailureSignature = signature,
            StopReason = graph.BlockedTask.StopReason,
            StopDetail = graph.BlockedTask.StopDetail,
            Summary = "seeded by test",
            CreatedAt = createdAt ?? Now.AddMinutes(-5),
            UpdatedAt = createdAt ?? Now.AddMinutes(-5)
        };

    /// <summary>
    /// Creates another project with its own team and the Reviewer, Programmer and Designer team
    /// roles. The rows prove that a shared-only lookup cannot become ambiguous or borrow one.
    /// </summary>
    private async Task<Guid> SeedForeignTeamRolesAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = $"foreign-recovery-{Guid.NewGuid():N}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            CreatedAt = Now
        };
        var team = new Team
        {
            Project = project,
            Name = "Delivery",
            Slug = "delivery",
            Color = "#f472b6",
            IsDefault = true,
            CreatedAt = Now,
            UpdatedAt = Now
        };
        var roles = new[] { "Reviewer", "Programmer", "Designer" }
            .Select(name => new Role
            {
                Name = name,
                AgentName = $"foreign-{name.ToLowerInvariant()}",
                SystemPrompt = "A foreign team role.",
                PermissionsJson = "{}",
                Team = team
            })
            .ToList();

        db.Projects.Add(project);
        db.Teams.Add(team);
        db.Roles.AddRange(roles);
        await db.SaveChangesAsync();
        return roles.Single(role => role.Name == "Programmer").Id;
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task<TaskRecovery> ReadRecoveryAsync(Guid recoveryId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskRecoveries.AsNoTracking().SingleAsync(row => row.Id == recoveryId);
    }

    private async Task<int> CountRecoveriesAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskRecoveries.CountAsync(row => row.TaskId == taskId);
    }

    private async Task UpdateTaskAsync(Guid taskId, Action<TaskItem> update)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == taskId);
        update(task);
        await db.SaveChangesAsync();
    }

    private sealed record RecoveryGraph(
        Project Project,
        Role ProgrammerRole,
        AgentInstance Agent,
        TaskItem ParentTask,
        TaskItem BlockedTask,
        Run? LatestRun);

    /// <summary>Counts retry calls while delegating to the real retry service.</summary>
    private sealed class CountingRetryService(ITaskRetryService inner) : ITaskRetryService
    {
        public int CallCount { get; private set; }
        public string? LastGuidance { get; private set; }

        public Task<TaskRetryResult> RetryBlockedAsync(
            Guid taskId,
            string? guidance = null,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastGuidance = guidance;
            return inner.RetryBlockedAsync(taskId, guidance, actor, cancellationToken);
        }

        public Task<TaskRetryResult> CancelBlockedAsync(
            Guid taskId,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default) =>
            inner.CancelBlockedAsync(taskId, actor, cancellationToken);
    }
}
