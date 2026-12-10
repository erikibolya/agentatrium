using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Guidance;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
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
        var runs = await AddFailedRunsAsync(graph, 1, 2, 3);
        var run = runs[^1];
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                // A genuinely exhausted task: the claim sequence and the agent budget both reached
                // MaxAttempts, which is the state the queue blocks from.
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.AgentAttempts = 3;
                task.InfrastructureAttempts = 2;
                task.StopReason = TaskStopReason.VerifyFailed;
                task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.";
            });

        var service = CreateService();
        var result = await service.RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(graph.Task.Id, result.TaskId);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        // The claim sequence (and therefore the run attempt) is monotonic: the retry grants a fresh
        // agent budget without rewinding the attempt number the next run will use.
        Assert.Equal(3, task.Attempts);
        Assert.Equal(0, task.AgentAttempts);
        // A non-infrastructure block keeps the separate infrastructure count; only an
        // InfrastructureFailed block clears it.
        Assert.Equal(2, task.InfrastructureAttempts);
        Assert.Equal(3, task.MaxAttempts);
        Assert.Equal(Now, task.AvailableAt);
        Assert.Null(task.StopReason);
        Assert.Null(task.StopDetail);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);

        // The retry itself starts no run and does not move the agent: it is availability state.
        await using var db = Database.CreateDbContext();
        Assert.Equal(3, await db.Runs.CountAsync(candidate => candidate.TaskId == graph.Task.Id));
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
        // The audit names both the old and new budget, so a human can see exactly what the retry
        // changed. Attempts (the claim sequence) is unchanged; only the agent budget is extended.
        Assert.Equal(3, payload.RootElement.GetProperty("previousAttempts").GetInt32());
        Assert.Equal(3, payload.RootElement.GetProperty("previousAgentAttempts").GetInt32());
        Assert.Equal(3, payload.RootElement.GetProperty("previousMaxAttempts").GetInt32());
        Assert.Equal(3, payload.RootElement.GetProperty("newAttempts").GetInt32());
        Assert.Equal(0, payload.RootElement.GetProperty("newAgentAttempts").GetInt32());
        Assert.Equal(3, payload.RootElement.GetProperty("newMaxAttempts").GetInt32());
        Assert.False(payload.RootElement.GetProperty("loopRestarted").GetBoolean());
    }

    [Fact]
    public async Task RetryBlocked_StoresHumanGuidanceForTheNextAttemptAndTheRetryEvent()
    {
        var graph = await SeedGraphAsync();
        var run = (await AddFailedRunsAsync(graph, 1, 2, 3))[^1];
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.AgentAttempts = 3;
                task.StopReason = TaskStopReason.VerifyFailed;
                task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed).";
            });
        var descriptionBefore = (await ReadTaskAsync(graph.Task.Id)).Description;

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            guidance: "Fix the parser test and keep the new null check.");

        Assert.True(result.Succeeded);
        var task = await ReadTaskAsync(graph.Task.Id);
        // Guidance lives on its own pending fields and is injected into the next prompt; the task
        // description itself is never rewritten by a retry.
        Assert.Equal(
            "Fix the parser test and keep the new null check.",
            task.RetryGuidance);
        Assert.True(task.RetryGuidancePending);
        Assert.Equal(TaskRetryActors.Human, task.RetryGuidanceActor);
        Assert.Equal(descriptionBefore, task.Description);

        await using var db = Database.CreateDbContext();
        var retried = await db.RunEvents.AsNoTracking()
            .SingleAsync(row => row.RunId == run.Id && row.Type == TaskRetryService.RetriedEventType);
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.Equal(
            "Fix the parser test and keep the new null check.",
            payload.RootElement.GetProperty("guidance").GetString());
        Assert.True(payload.RootElement.GetProperty("guidancePending").GetBoolean());
    }

    [Fact]
    public async Task RetryBlocked_WithoutGuidance_LeavesTheDescriptionUnchanged()
    {
        var graph = await SeedGraphAsync();
        await AddFailedRunsAsync(graph, 1, 2, 3);
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.AgentAttempts = 3;
                task.StopReason = TaskStopReason.Timeout;
            });

        var before = (await ReadTaskAsync(graph.Task.Id)).Description;
        Assert.True((await CreateService().RetryBlockedAsync(graph.Task.Id, guidance: "   ")).Succeeded);

        Assert.Equal(before, (await ReadTaskAsync(graph.Task.Id)).Description);
    }

    [Fact]
    public async Task RetryBlocked_MakesAnExhaustedTaskClaimableAtTheNextAttempt()
    {
        var graph = await SeedGraphAsync();
        await AddFailedRunsAsync(graph, 1, 2, 3);
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.AgentAttempts = 3;
                task.StopReason = TaskStopReason.MaxAttempts;
                task.StopDetail = "The attempt budget is exhausted after 3 of 3 attempts.";
            });

        Assert.True((await CreateService().RetryBlockedAsync(graph.Task.Id)).Succeeded);

        // The claim gate reads AgentAttempts, so the retried task must be immediately claimable and
        // the claim must advance the monotonic sequence to attempt 4. Rewinding Attempts instead
        // would either leave the task unclaimable (agent budget still spent) or reuse attempt 1,
        // which collides with ux_runs_task_attempt when the next run row is written.
        var queue = new DapperTaskQueue(Database.CreateFactory(), new ManualTimeProvider(Now));
        var claim = await queue.TryClaimAsync(graph.Project.Id, "retry-test", TimeSpan.FromMinutes(5));

        Assert.NotNull(claim);
        Assert.Equal(graph.Task.Id, claim.TaskId);
        Assert.Equal(4, claim.Attempt);
        var claimedTask = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(4, claimedTask.Attempts);
        Assert.Equal(1, claimedTask.AgentAttempts);

        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = claim.Attempt,
            StartedAt = Now
        });
        await db.SaveChangesAsync();

        Assert.Equal(
            4,
            await db.Runs.CountAsync(candidate => candidate.TaskId == graph.Task.Id));
    }

    [Fact]
    public async Task RetryBlocked_RepairsANonPositiveMaximumSoTheRowIsClaimable()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                // Hand-repaired data: 0 would make AgentAttempts = 0 still unclaimable (0 >= 0).
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 2;
                task.AgentAttempts = 0;
                task.MaxAttempts = 0;
                task.StopReason = TaskStopReason.MaxAttempts;
            });

        Assert.True((await CreateService().RetryBlockedAsync(graph.Task.Id)).Succeeded);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(TaskAttemptBudget.DefaultMaxAttempts, task.MaxAttempts);

        var claim = await new DapperTaskQueue(Database.CreateFactory(), new ManualTimeProvider(Now))
            .TryClaimAsync(graph.Project.Id, "retry-test", TimeSpan.FromMinutes(5));
        Assert.NotNull(claim);
        Assert.Equal(graph.Task.Id, claim.TaskId);
        Assert.Equal(3, claim.Attempt);
        Assert.Equal(1, claim.Task.AgentAttempts);
    }

    [Fact]
    public async Task RetryBlocked_ClearsTheInfrastructureBudgetOnlyForAnInfrastructureBlock()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 5;
                task.AgentAttempts = 1;
                task.InfrastructureAttempts = 5;
                task.StopReason = TaskStopReason.InfrastructureFailed;
            });

        Assert.True((await CreateService().RetryBlockedAsync(graph.Task.Id)).Succeeded);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(0, task.InfrastructureAttempts);
        Assert.Equal(5, task.Attempts);
    }

    [Fact]
    public async Task RetryBlocked_ReopensAStaleDoneParent()
    {
        var graph = await SeedGraphAsync();
        await AddFailedRunsAsync(graph, 1);

        Guid parentId;
        await using (var db = Database.CreateDbContext())
        {
            var parent = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "parent goal",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Done,
                CreatedAt = Now.AddHours(-2),
                AvailableAt = Now.AddHours(-2),
                CompletedAt = Now.AddHours(-1)
            };
            db.TaskItems.Add(parent);

            var child = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            child.ParentTaskId = parent.Id;
            child.Status = WorkItemStatus.Blocked;
            child.Attempts = 1;
            child.AgentAttempts = 1;
            child.StopReason = TaskStopReason.VerifyFailed;
            child.StopDetail = "Seeded blocked child.";
            await db.SaveChangesAsync();
            parentId = parent.Id;
        }

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);

        var parentAfter = await ReadTaskAsync(parentId);
        Assert.Equal(WorkItemStatus.Backlog, parentAfter.Status);
        Assert.Null(parentAfter.CompletedAt);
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

    [Fact]
    public async Task RetryBlocked_WithGuidance_PersistsSanitizedNoteActorAndPendingState()
    {
        var graph = await SeedGraphAsync();
        var runs = await AddFailedRunsAsync(graph, 1);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            "Reuse the existing selector. token=super-secret-value");

        Assert.True(result.Succeeded);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Contains("Reuse the existing selector.", task.RetryGuidance, StringComparison.Ordinal);
        Assert.Contains("token=[redacted]", task.RetryGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", task.RetryGuidance, StringComparison.Ordinal);
        Assert.Equal(TaskRetryActors.Human, task.RetryGuidanceActor);
        Assert.True(task.RetryGuidancePending);
        Assert.Null(task.RetryGuidanceAppliedAt);
        Assert.Equal(Now, task.RetryGuidanceUpdatedAt);

        await using var db = Database.CreateDbContext();
        var retried = await db.RunEvents.AsNoTracking()
            .SingleAsync(row => row.RunId == runs[0].Id && row.Type == TaskRetryService.RetriedEventType);
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.Equal(task.RetryGuidance, payload.RootElement.GetProperty("guidance").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("guidanceActor").GetString());
        Assert.True(payload.RootElement.GetProperty("guidancePending").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("guidanceReplaced").GetBoolean());
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("previousGuidance").ValueKind);

        // The retry also writes a durable audit row independent of the run event.
        var audit = await db.RetryGuidanceAudits.AsNoTracking()
            .SingleAsync(row => row.TaskId == graph.Task.Id);
        Assert.Equal(runs[0].Id, audit.RunId);
        Assert.Equal(TaskRetryActors.Human, audit.Actor);
        Assert.Equal(task.RetryGuidance, audit.Guidance);
        Assert.Equal(TaskRetryActors.Human, audit.GuidanceActor);
        Assert.True(audit.GuidancePending);
        Assert.Null(audit.PreviousGuidance);
        Assert.False(audit.GuidanceReplaced);
        Assert.Equal(Now, audit.CreatedAt);
    }

    [Fact]
    public async Task RetryBlocked_WithGuidanceAndNoRun_PersistsTheNoteWithoutInventingARun()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            "No run exists yet, but the diagnosis still applies.");

        Assert.True(result.Succeeded);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal("No run exists yet, but the diagnosis still applies.", task.RetryGuidance);
        Assert.Equal(TaskRetryActors.Human, task.RetryGuidanceActor);
        Assert.True(task.RetryGuidancePending);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync(run => run.TaskId == graph.Task.Id));
        var audit = await db.RetryGuidanceAudits.AsNoTracking()
            .SingleAsync(row => row.TaskId == graph.Task.Id);
        Assert.Null(audit.RunId);
        Assert.Equal("No run exists yet, but the diagnosis still applies.", audit.Guidance);
        Assert.Equal(TaskRetryActors.Human, audit.Actor);
    }

    [Fact]
    public async Task RetryBlocked_SecondRetryWithANoteAndNoRun_KeepsBothGenerationsInTheDurableAudit()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);
        var service = CreateService();

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id, "First diagnosis.")).Succeeded);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id, "Second diagnosis.")).Succeeded);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal("Second diagnosis.", task.RetryGuidance);
        Assert.True(task.RetryGuidancePending);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync(run => run.TaskId == graph.Task.Id));
        Assert.Equal(
            2,
            await db.RetryGuidanceAudits.CountAsync(row => row.TaskId == graph.Task.Id));
        var firstAudit = await db.RetryGuidanceAudits.AsNoTracking()
            .SingleAsync(row => row.TaskId == graph.Task.Id && row.Guidance == "First diagnosis.");
        var secondAudit = await db.RetryGuidanceAudits.AsNoTracking()
            .SingleAsync(row => row.TaskId == graph.Task.Id && row.Guidance == "Second diagnosis.");
        Assert.Null(firstAudit.PreviousGuidance);
        Assert.Null(firstAudit.RunId);
        Assert.Null(secondAudit.RunId);
        // The runless replacement keeps the note it overwrote instead of only logging it.
        Assert.Equal("First diagnosis.", secondAudit.PreviousGuidance);
        Assert.Equal(TaskRetryActors.Human, secondAudit.PreviousGuidanceActor);
        Assert.True(secondAudit.PreviousGuidancePending);
        Assert.Equal(TaskRetryActors.Human, secondAudit.GuidanceActor);
        Assert.True(secondAudit.GuidanceReplaced);
    }

    [Theory]
    [InlineData("\u0000\u0001\u0002\u0003")]
    [InlineData("\u0007")]
    public async Task RetryBlocked_WithGuidanceThatHasNoReadableText_IsRejectedWithoutTouchingTheTask(
        string note)
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id, note);

        Assert.False(result.Succeeded);
        Assert.Contains("no readable text", result.Error, StringComparison.Ordinal);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Null(task.RetryGuidance);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.RetryGuidanceAudits.AnyAsync(row => row.TaskId == graph.Task.Id));
    }

    [Fact]
    public async Task RetryBlocked_WithoutGuidance_KeepsTheCurrentBehaviorAndLeavesGuidanceEmpty()
    {
        var graph = await SeedGraphAsync();
        await AddFailedRunsAsync(graph, 1);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.RetryGuidance);
        Assert.Null(task.RetryGuidanceActor);
        Assert.Null(task.RetryGuidanceUpdatedAt);
        Assert.False(task.RetryGuidancePending);
        Assert.Null(task.RetryGuidanceAppliedAt);
    }

    [Fact]
    public async Task RetryBlocked_WithTooLongGuidance_IsRejectedWithoutTouchingTheTask()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts);

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            new string('x', HumanGuidance.MaxLength + 1));

        Assert.False(result.Succeeded);
        Assert.Contains(HumanGuidance.MaxLength.ToString(), result.Error, StringComparison.Ordinal);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Null(task.RetryGuidance);
    }

    [Fact]
    public async Task RetryBlocked_WithGuidanceFromANonHumanActor_IsRejected()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts);

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            "Try the other branch.",
            actor: "agent");

        Assert.False(result.Succeeded);
        Assert.Contains("Only a human", result.Error, StringComparison.Ordinal);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Null(task.RetryGuidance);
    }

    [Fact]
    public async Task RetryBlocked_SecondRetryWithANote_ReplacesThePreviousNoteAndAuditsBoth()
    {
        var graph = await SeedGraphAsync();
        var runs = await AddFailedRunsAsync(graph, 1, 2);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);
        var service = CreateService();

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id, "First diagnosis.")).Succeeded);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id, "Second diagnosis.")).Succeeded);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal("Second diagnosis.", task.RetryGuidance);
        Assert.True(task.RetryGuidancePending);
        Assert.Equal(TaskRetryActors.Human, task.RetryGuidanceActor);

        await using var db = Database.CreateDbContext();
        var latestRunId = runs[^1].Id;
        var retried = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == latestRunId && row.Type == TaskRetryService.RetriedEventType)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstAsync();
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.Equal("First diagnosis.", payload.RootElement.GetProperty("previousGuidance").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("previousGuidanceActor").GetString());
        Assert.Equal(
            Now,
            payload.RootElement.GetProperty("previousGuidanceUpdatedAt").GetDateTimeOffset());
        Assert.True(payload.RootElement.GetProperty("previousGuidancePending").GetBoolean());
        Assert.Equal("Second diagnosis.", payload.RootElement.GetProperty("guidance").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("guidanceActor").GetString());
        Assert.True(payload.RootElement.GetProperty("guidanceReplaced").GetBoolean());
    }

    [Fact]
    public async Task RetryBlocked_SecondRetryWithoutANote_RetainsThePreviousNoteAndSaysSo()
    {
        var graph = await SeedGraphAsync();
        var runs = await AddFailedRunsAsync(graph, 1, 2);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);
        var service = CreateService();

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id, "Keep this note.")).Succeeded);
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.VerifyFailed);

        Assert.True((await service.RetryBlockedAsync(graph.Task.Id)).Succeeded);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal("Keep this note.", task.RetryGuidance);
        Assert.True(task.RetryGuidancePending);

        await using var db = Database.CreateDbContext();
        var latestRunId = runs[^1].Id;
        var retried = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == latestRunId && row.Type == TaskRetryService.RetriedEventType)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstAsync();
        using var payload = JsonDocument.Parse(retried.PayloadJson);
        Assert.Equal("Keep this note.", payload.RootElement.GetProperty("previousGuidance").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("previousGuidanceActor").GetString());
        Assert.Equal("Keep this note.", payload.RootElement.GetProperty("guidance").GetString());
        Assert.Equal(TaskRetryActors.Human, payload.RootElement.GetProperty("guidanceActor").GetString());
        Assert.False(payload.RootElement.GetProperty("guidanceReplaced").GetBoolean());
    }

    [Fact]
    public async Task RetryBlocked_WithGuidance_DoesNotLiftABudgetGate()
    {
        var graph = await SeedGraphAsync();
        await BlockTaskAsync(graph.Task.Id, TaskStopReason.MaxAttempts);
        await SeedLoopAsync(graph.Project.Id, LoopStopReason.BudgetExhausted);

        var result = await CreateService().RetryBlockedAsync(
            graph.Task.Id,
            "Please try again, but the budget is still the budget.");

        Assert.True(result.Succeeded);
        Assert.False(result.LoopRestarted);
        var loop = await ReadLoopAsync(graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, loop.StopReason);
    }

    [Fact]
    public async Task RetryBlocked_StartsALoopStoppedByTheRepeatedFailureGate()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.StopReason = TaskStopReason.MaxAttempts;
                task.StopDetail = "The last 3 terminal runs for the project all failed.";
            });
        await SeedLoopAsync(graph.Project.Id, LoopStopReason.RepeatedFailure);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.True(result.LoopRestarted);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);

        var loop = await ReadLoopAsync(graph.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Null(loop.StopDetail);
        Assert.Equal(Now, loop.StartedAt);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);
    }

    [Fact]
    public async Task RetryBlocked_RespectsAHumanStopOnTheLoop()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.MaxAttempts;
            });
        await SeedLoopAsync(graph.Project.Id, LoopStopReason.StoppedByHuman);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.False(result.LoopRestarted);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);

        var loop = await ReadLoopAsync(graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, loop.StopReason);
    }

    [Fact]
    public async Task RetryBlocked_DoesNotLiftABudgetGate()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.MaxAttempts;
            });
        await SeedLoopAsync(graph.Project.Id, LoopStopReason.BudgetExhausted);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.False(result.LoopRestarted);

        var loop = await ReadLoopAsync(graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, loop.StopReason);
    }

    [Fact]
    public async Task RetryBlocked_DoesNotLiftADeadlineGate()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.MaxAttempts;
            });
        await SeedLoopAsync(graph.Project.Id, LoopStopReason.Deadline);

        var result = await CreateService().RetryBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.False(result.LoopRestarted);

        var loop = await ReadLoopAsync(graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.Deadline, loop.StopReason);
    }

    [Fact]
    public async Task CancelBlocked_MovesTheTaskToCancelledKeepsTheAuditAndEmitsTheActor()
    {
        var graph = await SeedGraphAsync();
        var runs = await AddFailedRunsAsync(graph, 1, 2, 3);
        var run = runs[^1];
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.Attempts = 3;
                task.AgentAttempts = 3;
                task.StopReason = TaskStopReason.VerifyFailed;
                task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked.";
                task.RetryGuidance = "Keep the audit note.";
                task.RetryGuidanceActor = TaskRetryActors.Human;
                task.RetryGuidancePending = true;
            });

        var result = await CreateService().CancelBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(graph.Task.Id, result.TaskId);

        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Cancelled, task.Status);
        Assert.Equal(Now, task.CompletedAt);
        Assert.Null(task.StartedAt);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        // The stop reason and detail stay for audit; the cancellation note goes first.
        Assert.Equal(TaskStopReason.VerifyFailed, task.StopReason);
        Assert.StartsWith("Cancelled by human from the resolve dialog.", task.StopDetail, StringComparison.Ordinal);
        Assert.Contains("Attempt 3 of 3 ended Failed", task.StopDetail, StringComparison.Ordinal);
        Assert.True(task.StopDetail!.Length <= TaskRetryService.MaxStopDetailChars);
        Assert.Equal(3, task.Attempts);
        Assert.Equal(3, task.AgentAttempts);
        // The note was for a retry that never happened; keep it as history but stop it appearing
        // as pending work for a cancelled row.
        Assert.Equal("Keep the audit note.", task.RetryGuidance);
        Assert.False(task.RetryGuidancePending);

        // Cancelling is not a retry and does not touch the agent or the run branch evidence.
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        await using var db = Database.CreateDbContext();
        var persistedRun = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == run.Id);
        Assert.Equal("atrium/fixture-3", persistedRun.BranchName);

        var cancelled = await db.RunEvents.AsNoTracking()
            .SingleAsync(row => row.RunId == run.Id && row.Type == TaskRetryService.CancelledEventType);
        using var cancelledPayload = JsonDocument.Parse(cancelled.PayloadJson);
        Assert.Equal(graph.Task.Id, cancelledPayload.RootElement.GetProperty("taskId").GetGuid());
        Assert.Equal("Blocked", cancelledPayload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Cancelled", cancelledPayload.RootElement.GetProperty("to").GetString());
        Assert.Equal(TaskRetryActors.Human, cancelledPayload.RootElement.GetProperty("actor").GetString());
        Assert.Equal("ResolveCancelled", cancelledPayload.RootElement.GetProperty("reason").GetString());
        Assert.Equal("VerifyFailed", cancelledPayload.RootElement.GetProperty("previousStopReason").GetString());
        Assert.Equal(3, cancelledPayload.RootElement.GetProperty("previousAttempts").GetInt32());
        Assert.Equal(3, cancelledPayload.RootElement.GetProperty("previousAgentAttempts").GetInt32());

        var transitioned = await db.RunEvents.AsNoTracking()
            .SingleAsync(row => row.RunId == run.Id && row.Type == TaskRetryService.TransitionedEventType);
        using var transitionedPayload = JsonDocument.Parse(transitioned.PayloadJson);
        Assert.Equal("Blocked", transitionedPayload.RootElement.GetProperty("from").GetString());
        Assert.Equal("Cancelled", transitionedPayload.RootElement.GetProperty("to").GetString());
        Assert.Equal(TaskRetryActors.Human, transitionedPayload.RootElement.GetProperty("actor").GetString());
        Assert.Contains(
            "Cancelled by human from the resolve dialog.",
            transitionedPayload.RootElement.GetProperty("detail").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelBlocked_ClosesTheParentWhenTheCancelledChildWasTheLastOpenOne()
    {
        var graph = await SeedGraphAsync();
        await AddFailedRunsAsync(graph, 1);

        Guid parentId;
        await using (var db = Database.CreateDbContext())
        {
            var parent = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "parent goal",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Backlog,
                CreatedAt = Now.AddHours(-2),
                AvailableAt = Now.AddHours(-2)
            };
            db.TaskItems.Add(parent);

            // A finished sibling stays closed, so the cancelled blocked child is the last open one.
            var doneSibling = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "finished sibling",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Done,
                ParentTaskId = parent.Id,
                CreatedAt = Now.AddHours(-2),
                AvailableAt = Now.AddHours(-2),
                CompletedAt = Now.AddHours(-1)
            };
            db.TaskItems.Add(doneSibling);

            var child = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            child.ParentTaskId = parent.Id;
            child.Status = WorkItemStatus.Blocked;
            child.Attempts = 1;
            child.AgentAttempts = 1;
            child.StopReason = TaskStopReason.VerifyFailed;
            child.StopDetail = "Seeded blocked child.";
            await db.SaveChangesAsync();
            parentId = parent.Id;
        }

        var result = await CreateService().CancelBlockedAsync(graph.Task.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(WorkItemStatus.Cancelled, (await ReadTaskAsync(graph.Task.Id)).Status);

        // Cancelled children count as closed, so the goal is Done immediately rather than after
        // the next supervisor tick.
        var parentAfter = await ReadTaskAsync(parentId);
        Assert.Equal(WorkItemStatus.Done, parentAfter.Status);
        Assert.Equal(Now, parentAfter.CompletedAt);
    }

    [Fact]
    public async Task CancelBlocked_RefusesATaskThatIsNotBlockedAndLeavesItUntouched()
    {
        var graph = await SeedGraphAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Review;
                task.StopReason = TaskStopReason.VerifyFailed;
            });

        var result = await CreateService().CancelBlockedAsync(graph.Task.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("Only a blocked task can be cancelled", result.Error, StringComparison.Ordinal);
        Assert.Equal(WorkItemStatus.Review, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task CancelBlocked_Twice_IsAConflictInsteadOfADoubleTransition()
    {
        var graph = await SeedGraphAsync();
        var run = (await AddFailedRunsAsync(graph, 1, 2, 3))[^1];
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = TaskStopReason.VerifyFailed;
            });
        var service = CreateService();

        Assert.True((await service.CancelBlockedAsync(graph.Task.Id)).Succeeded);

        var second = await service.CancelBlockedAsync(graph.Task.Id);

        Assert.False(second.Succeeded);
        Assert.Contains("Only a blocked task can be cancelled", second.Error, StringComparison.Ordinal);
        Assert.Equal(WorkItemStatus.Cancelled, (await ReadTaskAsync(graph.Task.Id)).Status);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            1,
            await db.RunEvents.CountAsync(
                row => row.RunId == run.Id && row.Type == TaskRetryService.CancelledEventType));
    }

    [Fact]
    public async Task CancelBlocked_ForAMissingTask_ReturnsARealError()
    {
        var result = await CreateService().CancelBlockedAsync(Guid.NewGuid());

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
            new ProjectLoopStore(factory, time),
            time,
            NullLogger<TaskRetryService>.Instance);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<List<Run>> AddFailedRunsAsync(TaskGraph graph, params int[] attempts)
    {
        await using var db = Database.CreateDbContext();
        var runs = new List<Run>();
        foreach (var attempt in attempts)
        {
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = attempt,
                StartedAt = Now.AddMinutes(-20 + attempt),
                EndedAt = Now.AddMinutes(-20 + attempt).AddMinutes(4),
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                BranchName = $"atrium/fixture-{attempt}",
                CostUsd = 0.4m
            };
            db.Runs.Add(run);
            runs.Add(run);
        }

        await db.SaveChangesAsync();
        return runs;
    }

    private async Task UpdateTaskAsync(Guid taskId, Action<TaskItem> update)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == taskId);
        update(task);
        await db.SaveChangesAsync();
    }

    private Task BlockTaskAsync(Guid taskId, TaskStopReason reason) =>
        UpdateTaskAsync(
            taskId,
            task =>
            {
                task.Status = WorkItemStatus.Blocked;
                task.StopReason = reason;
                task.StopDetail = "Blocked by TaskRetryServiceTests.";
                task.LeaseOwner = null;
                task.LeaseUntil = null;
                task.StartedAt = null;
            });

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

    private async Task SeedLoopAsync(Guid projectId, LoopStopReason stopReason)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = projectId,
            Status = LoopStatus.Stopped,
            StopReason = stopReason,
            StopDetail = "Seeded by TaskRetryServiceTests.",
            UpdatedAt = Now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });
        await db.SaveChangesAsync();
    }

    private async Task<ProjectLoop> ReadLoopAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == projectId);
    }
}
