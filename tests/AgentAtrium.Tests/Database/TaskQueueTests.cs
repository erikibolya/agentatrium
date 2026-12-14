using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class TaskQueueTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task TryClaim_TakesPriorityThenOldestFirstAndIncrementsTheAttempt()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var laterHigh = TestData.NewTask(project, "later-high", priority: 1, createdAt: now.AddMinutes(-10));
        var earlierHigh = TestData.NewTask(project, "earlier-high", priority: 1, createdAt: now.AddMinutes(-20));
        var middle = TestData.NewTask(project, "middle", priority: 2, createdAt: now.AddMinutes(-40));
        var low = TestData.NewTask(project, "low", priority: 3, createdAt: now.AddMinutes(-50));
        await SaveAsync(project, laterHigh, earlierHigh, middle, low);

        var claims = new List<TaskClaim>();
        for (var index = 0; index < 4; index++)
        {
            var claim = await Queue.TryClaimAsync(project.Id, $"worker-{index}", TimeSpan.FromMinutes(10));
            Assert.NotNull(claim);
            claims.Add(claim);
        }

        Assert.Equal(
            [earlierHigh.Id, laterHigh.Id, middle.Id, low.Id],
            claims.Select(claim => claim.TaskId));

        var stored = await ReadTaskAsync(earlierHigh.Id);
        Assert.Equal(WorkItemStatus.Running, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal("worker-0", stored.LeaseOwner);
        Assert.NotNull(stored.LeaseUntil);
        Assert.True(stored.LeaseUntil > DateTimeOffset.UtcNow);
        Assert.NotNull(stored.StartedAt);
        Assert.Equal(1, claims[0].Attempt);
        Assert.Equal("worker-0", claims[0].LeaseOwner);
        Assert.Equal(1, claims[0].Task.Attempts);
    }

    [Fact]
    public async Task TryClaim_RevokedOrOfflineWorker_IsNotClaimed()
    {
        var graph = await SeedGraphAsync();
        var workerId = await AddWorkerAsync();
        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            agent.WorkerId = workerId;
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == workerId);
            worker.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "claim-gate-worker",
            TimeSpan.FromMinutes(1)));

        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == workerId);
            worker.RevokedAt = null;
            worker.LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            await db.SaveChangesAsync();
        }

        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "claim-gate-worker",
            TimeSpan.FromMinutes(1)));

        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == workerId);
            worker.LastSeenAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.NotNull(await Queue.TryClaimAsync(
            graph.Project.Id,
            "claim-gate-worker",
            TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task TryClaim_MapsThePersistedRetryGuidanceOntoTheClaimedTaskAndPrompt()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-guidance-{Guid.NewGuid():N}");
        var task = TestData.NewTask(project, "retried-with-guidance", createdAt: now.AddMinutes(-5));
        task.RetryGuidance = "Add the missing empty-state test before touching the selector.";
        task.RetryGuidanceActor = "human";
        task.RetryGuidanceUpdatedAt = now.AddMinutes(-1);
        task.RetryGuidancePending = true;
        await SaveAsync(project, task);

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));

        Assert.NotNull(claim);
        Assert.Equal(task.Id, claim.TaskId);
        // The claim SQL projects the whole RETURNING row, so the guidance survives
        // ClaimRow.ToTaskItem without a second read.
        Assert.Equal(task.RetryGuidance, claim.Task.RetryGuidance);
        Assert.Equal("human", claim.Task.RetryGuidanceActor);
        Assert.True(claim.Task.RetryGuidancePending);
        Assert.Null(claim.Task.RetryGuidanceAppliedAt);
        Assert.NotNull(claim.Task.RetryGuidanceUpdatedAt);

        var prompt = TaskPromptRenderer.Render(new TaskPromptInput
        {
            ProjectName = project.Name,
            RepositoryPath = project.RepoPath,
            BaseBranch = project.DefaultBranch,
            WorktreePath = "/tmp/atrium-queue-worktree",
            EvidencePath = "/tmp/atrium-queue-evidence",
            TaskTitle = claim.Task.Title,
            TaskDescription = claim.Task.Description,
            AcceptanceCriteria = claim.Task.AcceptanceCriteria,
            RetryGuidance = claim.Task.RetryGuidancePending ? claim.Task.RetryGuidance : null,
            RetryGuidanceActor = claim.Task.RetryGuidancePending ? claim.Task.RetryGuidanceActor : null,
            Attempt = claim.Attempt
        });

        Assert.Contains("## Human guidance for this retry", prompt, StringComparison.Ordinal);
        Assert.Contains("Add the missing empty-state test before touching the selector.", prompt, StringComparison.Ordinal);
        Assert.Contains("## Acceptance criteria", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryClaim_TwoConcurrentClaimersReceiveDistinctTasks()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var first = TestData.NewTask(project, "first", priority: 1, createdAt: now.AddMinutes(-2));
        var second = TestData.NewTask(project, "second", priority: 2, createdAt: now.AddMinutes(-1));
        await SaveAsync(project, first, second);

        var queueA = new DapperTaskQueue(Database.CreateFactory());
        var queueB = new DapperTaskQueue(Database.CreateFactory());
        var claims = await Task.WhenAll(
            queueA.TryClaimAsync(project.Id, "worker-a", TimeSpan.FromMinutes(10)),
            queueB.TryClaimAsync(project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        var claimA = Assert.IsType<TaskClaim>(claims[0]);
        var claimB = Assert.IsType<TaskClaim>(claims[1]);
        Assert.NotEqual(claimA.TaskId, claimB.TaskId);

        var stored = await ReadTasksAsync(project.Id);
        Assert.Equal(2, stored.Count(task => task.Status == WorkItemStatus.Running));
        var owners = stored.Select(task => task.LeaseOwner!).OrderBy(owner => owner).ToArray();
        Assert.Equal(["worker-a", "worker-b"], owners);
        Assert.All(stored, task => Assert.Equal(1, task.Attempts));
    }

    [Fact]
    public async Task TryClaim_SkipsRowsLockedByAnotherTransactionWithoutBlocking()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var locked = TestData.NewTask(project, "locked", priority: 1, createdAt: now.AddMinutes(-2));
        var next = TestData.NewTask(project, "next", priority: 2, createdAt: now.AddMinutes(-1));
        await SaveAsync(project, locked, next);

        // Hold a row lock on the highest-priority candidate. Without SKIP LOCKED the claim would
        // wait for this transaction and the timeout below would fail the test.
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var lockTransaction = await connection.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            """
            SELECT "Id" FROM "TaskItems" WHERE "Id" = @id FOR UPDATE
            """,
            connection,
            lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("id", locked.Id);
            Assert.Equal(locked.Id, (Guid)(await lockCommand.ExecuteScalarAsync())!);
        }

        var claim = await Queue
            .TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(claim);
        Assert.Equal(next.Id, claim.TaskId);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(locked.Id)).Status);
        Assert.Equal(WorkItemStatus.Running, (await ReadTaskAsync(next.Id)).Status);

        await lockTransaction.RollbackAsync();
    }

    [Fact]
    public async Task TryClaim_SkipsTasksWhoseAvailableAtIsInTheFuture()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var future = TestData.NewTask(
            project,
            "future",
            priority: 1,
            createdAt: now.AddMinutes(-5),
            availableAt: now.AddHours(1));
        await SaveAsync(project, future);

        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));

        await SetAvailableAtAsync(future.Id, now.AddMinutes(-1));

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(future.Id, claim.TaskId);
    }

    [Fact]
    public async Task TryClaim_IsScopedToTheRequestedProject()
    {
        var now = DateTimeOffset.UtcNow;
        var projectA = TestData.NewProject($"queue-a-{Guid.NewGuid():N}");
        var projectB = TestData.NewProject($"queue-b-{Guid.NewGuid():N}");
        var taskA = TestData.NewTask(projectA, "task-a", priority: 1, createdAt: now.AddMinutes(-2));
        var taskB = TestData.NewTask(projectB, "task-b", priority: 2, createdAt: now.AddMinutes(-1));
        await SaveAsync(projectA, taskA);
        await SaveAsync(projectB, taskB);

        var claimB = await Queue.TryClaimAsync(projectB.Id, "worker-b", TimeSpan.FromMinutes(10));

        Assert.NotNull(claimB);
        Assert.Equal(taskB.Id, claimB.TaskId);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(taskA.Id)).Status);
        Assert.Equal(WorkItemStatus.Running, (await ReadTaskAsync(taskB.Id)).Status);
    }

    [Fact]
    public async Task TryClaim_DoesNotTakeATaskThatExhaustedItsAttempts()
    {
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var exhausted = TestData.NewTask(project, "exhausted", priority: 1, attempts: 3, maxAttempts: 3);
        await SaveAsync(project, exhausted);

        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(exhausted.Id)).Status);
    }

    [Theory]
    [InlineData(WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Review)]
    [InlineData(WorkItemStatus.Blocked)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task TryClaim_DoesNotTakeATaskWhileItsDependencyIsNotDone(WorkItemStatus dependencyStatus)
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var dependency = TestData.NewTask(
            project,
            "dependency",
            createdAt: now.AddMinutes(-10),
            status: dependencyStatus);
        var dependent = TestData.NewTask(
            project,
            "dependent",
            createdAt: now.AddMinutes(-5),
            dependsOn: [dependency.Id]);
        await SaveAsync(project, dependency, dependent);

        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
        Assert.Equal(1, await Queue.CountDeferredReadyAsync(project.Id));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(dependent.Id)).Status);

        await SetStatusAsync(dependency.Id, WorkItemStatus.Done);

        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));
        var nextReadyAt = await Queue.GetNextReadyAtAsync(project.Id);
        Assert.NotNull(nextReadyAt);
        Assert.Equal(dependent.AvailableAt, nextReadyAt.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, await Queue.CountDeferredReadyAsync(project.Id));

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(dependent.Id, claim.TaskId);
        Assert.Equal([dependency.Id], claim.Task.DependsOnTaskIds);
    }

    [Fact]
    public async Task TryClaim_DoesNotTakeADependentTaskUntilItsReadyDependencyIsDone()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var dependency = TestData.NewTask(project, "dependency", createdAt: now.AddMinutes(-10));
        var dependent = TestData.NewTask(
            project,
            "dependent",
            createdAt: now.AddMinutes(-5),
            dependsOn: [dependency.Id]);
        await SaveAsync(project, dependency, dependent);

        var first = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(first);
        Assert.Equal(dependency.Id, first.TaskId);

        // The dependency is now Running, so the dependent task still waits even though it is due.
        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-2", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));

        await SetStatusAsync(dependency.Id, WorkItemStatus.Done);

        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));
        var second = await Queue.TryClaimAsync(project.Id, "worker-2", TimeSpan.FromMinutes(10));
        Assert.NotNull(second);
        Assert.Equal(dependent.Id, second.TaskId);
    }

    [Fact]
    public async Task TryClaim_RequiresEveryDependencyToBeDone()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var doneDependency = TestData.NewTask(
            project,
            "done-dependency",
            createdAt: now.AddMinutes(-15),
            status: WorkItemStatus.Done);
        var unfinishedDependency = TestData.NewTask(
            project,
            "unfinished-dependency",
            createdAt: now.AddMinutes(-12),
            status: WorkItemStatus.Running);
        var dependent = TestData.NewTask(
            project,
            "dependent",
            createdAt: now.AddMinutes(-5),
            dependsOn: [doneDependency.Id, unfinishedDependency.Id]);
        await SaveAsync(project, doneDependency, unfinishedDependency, dependent);

        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));

        await SetStatusAsync(unfinishedDependency.Id, WorkItemStatus.Done);

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(dependent.Id, claim.TaskId);
    }

    [Fact]
    public async Task TryClaim_DoesNotTakeATaskWhoseDependencyIsMissing()
    {
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var missingDependencyId = Guid.NewGuid();
        var dependent = TestData.NewTask(
            project,
            "dependent",
            dependsOn: [missingDependencyId]);
        await SaveAsync(project, dependent);

        // A dangling dependency can never be Done, so it can never satisfy the task.
        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(dependent.Id)).Status);
    }

    [Fact]
    public async Task TryClaim_SameScopeClaimsOldestFirstEvenWhenTheNewerTaskHasHigherPriority()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var older = TestData.NewTask(
            project,
            "older",
            priority: 3,
            createdAt: now.AddMinutes(-10),
            workScope: "checkout");
        var newer = TestData.NewTask(
            project,
            "newer",
            priority: 1,
            createdAt: now.AddMinutes(-5),
            workScope: "checkout");
        await SaveAsync(project, older, newer);

        // The newer task has the better priority, but the scope still starts with the oldest.
        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));
        var nextReadyAt = await Queue.GetNextReadyAtAsync(project.Id);
        Assert.NotNull(nextReadyAt);
        Assert.Equal(older.AvailableAt, nextReadyAt.Value, TimeSpan.FromMilliseconds(1));

        var first = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(first);
        Assert.Equal(older.Id, first.TaskId);

        // The older task is Running now: the newer one must not overlap it.
        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-2", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(newer.Id)).Status);
    }

    [Fact]
    public async Task TryClaim_SameScopeDependentDoesNotDeferItsOwnPrerequisite()
    {
        // Regression: two same-scope tasks created in the same instant sort by id. When the
        // dependent's id sorts first it used to become the scope head, so it waited for its
        // dependency while the dependency was deferred to it: neither task could ever claim.
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var root = TestData.NewTask(project, "root", createdAt: now, workScope: "checkout");
        root.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var dependent = TestData.NewTask(
            project,
            "dependent",
            createdAt: now,
            dependsOn: [root.Id],
            workScope: "checkout");
        dependent.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        await SaveAsync(project, root, dependent);

        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(root.Id, claim.TaskId);

        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Equal(1, await Queue.CountDeferredReadyAsync(project.Id));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(dependent.Id)).Status);
    }

    [Theory]
    [InlineData(WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Review)]
    public async Task TryClaim_DoesNotTakeASameScopeTaskWhileAnEarlierOneIsRunningOrInReview(
        WorkItemStatus earlierStatus)
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var earlier = TestData.NewTask(
            project,
            "earlier",
            createdAt: now.AddMinutes(-10),
            status: earlierStatus,
            workScope: "checkout");
        var later = TestData.NewTask(
            project,
            "later",
            createdAt: now.AddMinutes(-5),
            workScope: "checkout");
        await SaveAsync(project, earlier, later);

        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
        Assert.Equal(1, await Queue.CountDeferredReadyAsync(project.Id));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(later.Id)).Status);
    }

    [Theory]
    [InlineData(WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Blocked)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task TryClaim_AfterAnEarlierSameScopeTaskIsReleased_ClaimsTheNextTask(
        WorkItemStatus releasedStatus)
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var earlier = TestData.NewTask(
            project,
            "earlier",
            createdAt: now.AddMinutes(-10),
            status: releasedStatus,
            workScope: "checkout");
        var later = TestData.NewTask(
            project,
            "later",
            createdAt: now.AddMinutes(-5),
            workScope: "checkout");
        await SaveAsync(project, earlier, later);

        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));
        var nextReadyAt = await Queue.GetNextReadyAtAsync(project.Id);
        Assert.NotNull(nextReadyAt);
        Assert.Equal(later.AvailableAt, nextReadyAt.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, await Queue.CountDeferredReadyAsync(project.Id));

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(later.Id, claim.TaskId);
        Assert.Equal("checkout", claim.Task.WorkScope);
    }

    [Fact]
    public async Task TryClaim_AfterAnEarlierSameScopeTaskIsBlockedByTheQueue_ClaimsTheNextTask()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var earlier = TestData.NewTask(
            project,
            "earlier",
            createdAt: now.AddMinutes(-10),
            workScope: "checkout");
        var later = TestData.NewTask(
            project,
            "later",
            createdAt: now.AddMinutes(-5),
            workScope: "checkout");
        await SaveAsync(project, earlier, later);

        var first = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(first);
        Assert.Equal(earlier.Id, first.TaskId);
        Assert.Null(await Queue.TryClaimAsync(project.Id, "worker-2", TimeSpan.FromMinutes(10)));

        Assert.True(await Queue.BlockAsync(first, TaskStopReason.HumanBlocked, "released by test"));

        var second = await Queue.TryClaimAsync(project.Id, "worker-2", TimeSpan.FromMinutes(10));
        Assert.NotNull(second);
        Assert.Equal(later.Id, second.TaskId);
    }

    [Fact]
    public async Task TryClaim_TasksInDifferentScopesAreClaimableByTwoConcurrentClaimers()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var first = TestData.NewTask(
            project,
            "api-task",
            createdAt: now.AddMinutes(-10),
            workScope: "api");
        var second = TestData.NewTask(
            project,
            "web-task",
            createdAt: now.AddMinutes(-5),
            workScope: "web");
        await SaveAsync(project, first, second);

        var queueA = new DapperTaskQueue(Database.CreateFactory());
        var queueB = new DapperTaskQueue(Database.CreateFactory());
        var claims = await Task.WhenAll(
            queueA.TryClaimAsync(project.Id, "worker-a", TimeSpan.FromMinutes(10)),
            queueB.TryClaimAsync(project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        var claimA = Assert.IsType<TaskClaim>(claims[0]);
        var claimB = Assert.IsType<TaskClaim>(claims[1]);
        Assert.NotEqual(claimA.TaskId, claimB.TaskId);
        Assert.Equal(
            new[] { first.Id, second.Id }.OrderBy(id => id),
            new[] { claimA.TaskId, claimB.TaskId }.OrderBy(id => id));
    }

    [Fact]
    public async Task Renew_ExtendsTheLeaseForTheCurrentOwner()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var until = DateTimeOffset.UtcNow.AddMinutes(25);

        var renewed = await Queue.RenewAsync(claim, until);

        Assert.True(renewed);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal("worker-1", stored.LeaseOwner);
        Assert.NotNull(stored.LeaseUntil);
        Assert.Equal(until, stored.LeaseUntil.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task StaleOwner_CannotRenewReleaseRequeueOrBlock()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var stale = claim with { LeaseOwner = "worker-stale" };
        var originalUntil = claim.LeaseUntil;

        Assert.False(await Queue.RenewAsync(stale, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.False(await Queue.ReleaseAsync(stale));
        Assert.False(await Queue.RequeueAsync(stale, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.False(await Queue.BlockAsync(stale, TaskStopReason.HumanBlocked, "stale owner"));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Running, stored.Status);
        Assert.Equal("worker-1", stored.LeaseOwner);
        Assert.Equal(originalUntil, stored.LeaseUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Null(stored.StopReason);
        Assert.Null(stored.StopDetail);

        Assert.True(await Queue.ReleaseAsync(claim));
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task StaleAttempt_CannotMutateANewerClaimByTheSameOwner()
    {
        var graph = await SeedGraphAsync();
        var first = await ClaimAsync(graph);
        Assert.True(await Queue.ReleaseAsync(first));

        var second = await Queue.TryClaimAsync(graph.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(second);
        Assert.Equal(2, second.Attempt);

        Assert.False(await Queue.RenewAsync(first, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.False(await Queue.ReleaseAsync(first));
        Assert.False(await Queue.RequeueAsync(first, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.False(await Queue.BlockAsync(first, TaskStopReason.HumanBlocked, "stale attempt"));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Running, stored.Status);
        Assert.Equal(2, stored.Attempts);
        Assert.Equal("worker-1", stored.LeaseOwner);
        Assert.Equal(second.LeaseUntil, stored.LeaseUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Null(stored.StopReason);
    }

    [Fact]
    public async Task Release_ReturnsTheTaskToReadyAndClearsTheLease()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);

        Assert.True(await Queue.ReleaseAsync(claim));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Null(stored.StartedAt);

        var reclaimed = await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        Assert.NotNull(reclaimed);
        Assert.Equal(graph.Task.Id, reclaimed.TaskId);
        Assert.Equal(2, reclaimed.Attempt);
    }

    [Fact]
    public async Task Release_BlocksWhenTheAttemptBudgetIsExhausted()
    {
        var graph = await SeedGraphAsync(attempts: 2, maxAttempts: 3);
        var claim = await ClaimAsync(graph);
        Assert.Equal(3, claim.Attempt);

        Assert.True(await Queue.ReleaseAsync(claim));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, stored.StopReason);
        Assert.Contains("3 of 3", stored.StopDetail, StringComparison.Ordinal);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Equal(0, await Queue.CountReadyAsync(graph.Project.Id));
        Assert.Null(await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Requeue_ReturnsTheTaskToReadyWithABackoffTime()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        var availableAt = DateTimeOffset.UtcNow.AddMinutes(5);

        Assert.True(await Queue.RequeueAsync(claim, availableAt));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Null(stored.StartedAt);
        Assert.Equal(availableAt, stored.AvailableAt, TimeSpan.FromMilliseconds(1));

        Assert.Null(await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10)));

        await SetAvailableAtAsync(graph.Task.Id, DateTimeOffset.UtcNow.AddMinutes(-1));

        var reclaimed = await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        Assert.NotNull(reclaimed);
        Assert.Equal(2, reclaimed.Attempt);
    }

    [Fact]
    public async Task Requeue_BlocksWhenTheAttemptBudgetIsExhausted()
    {
        var graph = await SeedGraphAsync(attempts: 2, maxAttempts: 3);
        var claim = await ClaimAsync(graph);
        Assert.Equal(3, claim.Attempt);

        Assert.True(await Queue.RequeueAsync(claim, DateTimeOffset.UtcNow.AddMinutes(5)));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, stored.StopReason);
        Assert.Contains("3 of 3", stored.StopDetail, StringComparison.Ordinal);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Equal(0, await Queue.CountReadyAsync(graph.Project.Id));
    }

    [Fact]
    public async Task Block_RecordsTheReasonAndClearsTheLease()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);

        Assert.True(await Queue.BlockAsync(claim, TaskStopReason.VerifyFailed, "dotnet test exited 1"));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.VerifyFailed, stored.StopReason);
        Assert.Equal("dotnet test exited 1", stored.StopDetail);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
    }

    [Fact]
    public async Task CountReady_CountsOnlyClaimableTasksInTheProject()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var other = TestData.NewProject($"queue-other-{Guid.NewGuid():N}");
        var ready = TestData.NewTask(project, "ready");
        var future = TestData.NewTask(project, "future", availableAt: now.AddHours(1));
        var backlog = TestData.NewTask(project, "backlog", status: WorkItemStatus.Backlog);
        var running = TestData.NewTask(project, "running", status: WorkItemStatus.Running);
        var exhausted = TestData.NewTask(project, "exhausted", attempts: 3, maxAttempts: 3);
        var otherReady = TestData.NewTask(other, "other-ready");
        await SaveAsync(project, ready, future, backlog, running, exhausted);
        await SaveAsync(other, otherReady);

        Assert.Equal(1, await Queue.CountReadyAsync(project.Id));
        Assert.Equal(1, await Queue.CountReadyAsync(other.Id));
    }

    [Fact]
    public async Task GetNextReadyAt_WithoutAReadyTask_ReturnsNull()
    {
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var backlog = TestData.NewTask(project, "backlog", status: WorkItemStatus.Backlog);
        var running = TestData.NewTask(project, "running", status: WorkItemStatus.Running);
        await SaveAsync(project, backlog, running);

        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
    }

    [Fact]
    public async Task GetNextReadyAt_ReturnsTheEarliestAvailableAtOfTheProjectsReadyTasks()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var other = TestData.NewProject($"queue-other-{Guid.NewGuid():N}");
        var later = TestData.NewTask(project, "later", availableAt: start.AddMinutes(30));
        var earliest = TestData.NewTask(project, "earliest", availableAt: start.AddMinutes(5));
        var middle = TestData.NewTask(project, "middle", availableAt: start.AddMinutes(10));
        var anotherProject = TestData.NewTask(other, "another-project", availableAt: start);
        await SaveAsync(project, later, earliest, middle);
        await SaveAsync(other, anotherProject);

        Assert.Equal(earliest.AvailableAt, await Queue.GetNextReadyAtAsync(project.Id));
    }

    [Fact]
    public async Task GetNextReadyAt_IgnoresAReadyTaskThatExhaustedItsAttempts()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var exhausted = TestData.NewTask(
            project,
            "exhausted",
            status: WorkItemStatus.Ready,
            availableAt: start.AddHours(-1),
            attempts: 3,
            maxAttempts: 3);
        await SaveAsync(project, exhausted);

        // The claim requires Attempts < MaxAttempts, so this row can never be claimed and must not
        // keep the supervisor waiting for a backoff that never arrives.
        Assert.Null(await Queue.GetNextReadyAtAsync(project.Id));
    }

    [Fact]
    public async Task GetNextReadyAt_IgnoresEveryOtherTaskStatusAndExhaustedReadyRows()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var ready = TestData.NewTask(project, "ready", availableAt: start.AddMinutes(10));
        var running = TestData.NewTask(project, "running", status: WorkItemStatus.Running, availableAt: start);
        var backlog = TestData.NewTask(project, "backlog", status: WorkItemStatus.Backlog, availableAt: start);
        var review = TestData.NewTask(project, "review", status: WorkItemStatus.Review, availableAt: start);
        var blocked = TestData.NewTask(project, "blocked", status: WorkItemStatus.Blocked, availableAt: start);
        var done = TestData.NewTask(project, "done", status: WorkItemStatus.Done, availableAt: start);
        var cancelled = TestData.NewTask(project, "cancelled", status: WorkItemStatus.Cancelled, availableAt: start);
        var exhausted = TestData.NewTask(
            project,
            "exhausted",
            status: WorkItemStatus.Ready,
            availableAt: start.AddHours(-1),
            attempts: 3,
            maxAttempts: 3);
        await SaveAsync(project, ready, running, backlog, review, blocked, done, cancelled, exhausted);

        Assert.Equal(ready.AvailableAt, await Queue.GetNextReadyAtAsync(project.Id));
    }

    [Fact]
    public async Task GetNextReadyAt_WithAReadyTaskInThePast_ReturnsThatTimeInsteadOfNull()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var overdue = TestData.NewTask(
            project,
            "overdue",
            status: WorkItemStatus.Ready,
            availableAt: start.AddHours(-1));
        await SaveAsync(project, overdue);

        Assert.Equal(overdue.AvailableAt, await Queue.GetNextReadyAtAsync(project.Id));
    }

    [Fact]
    public async Task RecoverExpired_ReclaimsTheTaskAndFailsTheOrphanRun()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddActiveRunAsync(graph, claim.Attempt);
        await AddBudgetReservationAsync(graph, claim.Attempt);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);

        await using (var verify = Database.CreateDbContext())
        {
            // The crashed run is failed by recovery, so its reservation must not keep the budget
            // held after the task is requeued on the infrastructure budget.
            Assert.False(await verify.BudgetReservations.AnyAsync());
        }

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Equal(now + DapperTaskQueue.RecoveryBackoff, stored.AvailableAt, TimeSpan.FromMilliseconds(1));
        Assert.Null(stored.StopReason);
        Assert.Null(stored.StartedAt);

        // A dead worker is an infrastructure failure: the claim's agent attempt is given back and
        // only the infrastructure counter advances.
        Assert.Equal(0, stored.AgentAttempts);
        Assert.Equal(1, stored.InfrastructureAttempts);

        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("LeaseExpired", run.FailureReason);
        Assert.NotNull(run.EndedAt);
        Assert.Contains("lease expired", run.Summary, StringComparison.OrdinalIgnoreCase);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(now, agent.StateChangedAt!.Value, TimeSpan.FromMilliseconds(1));

        Assert.Null(await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10)));

        await SetAvailableAtAsync(graph.Task.Id, now.AddMinutes(-1));
        var reclaimed = await Queue.TryClaimAsync(graph.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        Assert.NotNull(reclaimed);
        Assert.Equal(2, reclaimed.Attempt);
        Assert.Equal(1, reclaimed.Task.AgentAttempts);
    }

    [Fact]
    public async Task RecoverExpired_InterruptsTheRecordedLiveSessionOnItsWorker()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        var workerId = await AddWorkerAsync();
        var run = await AddActiveRunAsync(graph, claim.Attempt, workerId: workerId);
        Assert.NotNull(run.OpenCodeSessionId);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var interrupter = new RecordingSessionInterrupter();
        var queue = new DapperTaskQueue(
            Database.CreateFactory(),
            recoveryInterrupter: interrupter);

        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);

        // The queue names the exact persisted session and the run's own worker. A worker is never
        // inferred from the project or the current roster.
        var session = Assert.Single(interrupter.Sessions);
        Assert.Equal(run.Id, session.RunId);
        Assert.Equal(run.OpenCodeSessionId, session.SessionId);
        Assert.Equal(workerId, session.WorkerId);

        // A successful interrupt proves the orphan stopped, so the worktree stays reusable.
        Assert.DoesNotContain(await ReadEventsAsync(run.Id), row => row.Type == "worktree.unsafe");
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task RecoverExpired_WhenTheInterruptFails_MarksTheWorktreeUnsafeForTheNextAttempt()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        var workerId = await AddWorkerAsync();
        var run = await AddActiveRunAsync(graph, claim.Attempt, workerId: workerId);
        Assert.NotNull(run.WorktreePath);
        Assert.NotNull(run.OpenCodeSessionId);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var interrupter = new RecordingSessionInterrupter
        {
            Result = RecoveredRunInterruptResult.Failed("worker is offline")
        };
        var queue = new DapperTaskQueue(
            Database.CreateFactory(),
            recoveryInterrupter: interrupter);

        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        Assert.Single(interrupter.Sessions);

        // The requeue and the evidence are still committed; the unsafe marker is what stops the
        // next attempt from adopting a checkout the orphan may still edit.
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(1, task.InfrastructureAttempts);

        var unsafeEvent = Assert.Single(
            await ReadEventsAsync(run.Id),
            row => row.Type == "worktree.unsafe");

        using var payload = JsonDocument.Parse(unsafeEvent.PayloadJson);
        Assert.Equal(run.Id, payload.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(graph.Task.Id, payload.RootElement.GetProperty("taskId").GetGuid());
        Assert.Equal(run.OpenCodeSessionId, payload.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal(workerId, payload.RootElement.GetProperty("workerId").GetGuid());
        Assert.Equal(run.WorktreePath, payload.RootElement.GetProperty("worktreePath").GetString());
        Assert.Contains("worker is offline", payload.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RecoverExpired_DoesNotInterruptAnAlreadyTerminalRun()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddTerminalRunAsync(
            graph,
            claim.Attempt,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var interrupter = new RecordingSessionInterrupter();
        var queue = new DapperTaskQueue(
            Database.CreateFactory(),
            recoveryInterrupter: interrupter);

        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);

        // The run was already terminal before recovery. Its failure evidence stays intact and its
        // session is not killed; "terminal" is a stronger fact than a lease that outlived it.
        Assert.Empty(interrupter.Sessions);
        Assert.Equal(RunStatus.Failed, (await ReadRunAsync(graph.Task.Id)).Status);
        Assert.Equal(
            WorkItemStatus.Ready,
            (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    [Fact]
    public async Task RecoverExpired_DoesNotInterruptWhenNoSessionWasRecorded_AndMarksTheRecordedWorktreeUnsafe()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        var run = await AddActiveRunAsync(graph, claim.Attempt, withSession: false);
        Assert.Null(run.OpenCodeSessionId);
        Assert.NotNull(run.WorktreePath);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var interrupter = new RecordingSessionInterrupter();
        var queue = new DapperTaskQueue(
            Database.CreateFactory(),
            recoveryInterrupter: interrupter);

        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        Assert.Empty(interrupter.Sessions);

        // Without a session id recovery cannot prove the checkout is idle, so the same unsafe
        // marker protects the next attempt.
        Assert.Single(
            await ReadEventsAsync(run.Id),
            row => row.Type == "worktree.unsafe");
    }

    [Fact]
    public async Task RecoverExpired_WhenTheLatestRunSucceededWithACommit_TransitionsToReviewAndNeverRequeues()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);

        // A builder success writes the commit in the same transaction as Running -> Review. This is
        // the shape recovery can see if the process died just after that transaction committed;
        // the review artifact exists, so the task stays on the review path (R5's exception).
        const string commitSha = "0123456789abcdef0123456789abcdef01234567";
        await AddActiveRunAsync(graph, claim.Attempt, RunStatus.Succeeded, commitSha);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(
            graph.Project.Id,
            now);

        Assert.Equal(1, recovered);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Null(stored.StopReason);
        Assert.Null(stored.StopDetail);
        Assert.NotNull(stored.StartedAt);

        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "worker-2",
            TimeSpan.FromMinutes(10)));

        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(commitSha, run.CommitSha);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(now, agent.StateChangedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task RecoverExpired_WhenTheLatestRunSucceededWithACommit_RecordsTheReviewPendingMarkerAndAgentCostOnce()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);

        const string commitSha = "0123456789abcdef0123456789abcdef01234567";
        const decimal runCost = 0.25m;
        var run = await AddActiveRunAsync(
            graph,
            claim.Attempt,
            RunStatus.Succeeded,
            commitSha,
            runCost);
        var initialCost = (await ReadAgentAsync(graph.Agent.Id)).CostToday;
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Review, stored.Status);

        // The recovered Review must carry the same durable evidence as a normal builder success:
        // the review-pending marker and the run's agent cost, applied exactly once.
        var marker = Assert.Single(await ReadEventsAsync(run.Id));
        Assert.Equal("review.pending", marker.Type);

        using (var payload = JsonDocument.Parse(marker.PayloadJson))
        {
            Assert.Equal(graph.Task.Id, payload.RootElement.GetProperty("taskId").GetGuid());
            Assert.Equal("Review", payload.RootElement.GetProperty("status").GetString());
            Assert.Equal("supervisor", payload.RootElement.GetProperty("actor").GetString());
            Assert.Equal("review.pending", payload.RootElement.GetProperty("reason").GetString());
            Assert.Equal(claim.Attempt, payload.RootElement.GetProperty("attempt").GetInt32());
            Assert.Equal(run.Id, payload.RootElement.GetProperty("runId").GetGuid());
            Assert.Equal(graph.Agent.Id, payload.RootElement.GetProperty("agentId").GetGuid());
            Assert.Equal(runCost, payload.RootElement.GetProperty("costUsd").GetDecimal());
            Assert.Equal(commitSha, payload.RootElement.GetProperty("commitSha").GetString());
            Assert.True(payload.RootElement.GetProperty("recovered").GetBoolean());
        }

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(initialCost + runCost, agent.CostToday);

        // A second recovery sees the task in Review (no expired lease) and the committed marker,
        // so neither the task nor the agent is changed and the cost is not added again.
        var second = await Queue.RecoverExpiredAsync(graph.Project.Id, now.AddMinutes(1));
        Assert.Equal(0, second);
        Assert.Single(await ReadEventsAsync(run.Id));
        Assert.Equal(initialCost + runCost, (await ReadAgentAsync(graph.Agent.Id)).CostToday);
    }

    [Fact]
    public async Task RecoverExpired_WhenTheLatestSucceededRunHasNoCommit_RequeuesTheOrchestratorGoalInsteadOfReview()
    {
        // The orchestrator crash window (R5): the run is marked Succeeded in its own transaction
        // with no commit, but the goal/children/cost lifecycle transaction never ran, so the goal
        // is still Running under a live lease that has now expired. Sending this commit-less run to
        // Review would fail the reviewer with CommitMissing and reject the goal.
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        Assert.Equal(1, claim.Attempt);
        await ExpireLeaseAsync(graph.Task.Id);
        var succeededRun = await AddActiveRunAsync(
            graph,
            claim.Attempt,
            RunStatus.Succeeded,
            costUsd: 0.2m);
        var initialCost = (await ReadAgentAsync(graph.Agent.Id)).CostToday;
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        var stored = await ReadTaskAsync(graph.Task.Id);

        // Requeued on the infrastructure/no-fault path, never Review.
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.NotEqual(WorkItemStatus.Review, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Null(stored.StopReason);
        Assert.Null(stored.StopDetail);
        Assert.Null(stored.StartedAt);
        Assert.Equal(now + DapperTaskQueue.RecoveryBackoff, stored.AvailableAt, TimeSpan.FromMilliseconds(1));

        // The claim's agent attempt is given back and the infrastructure budget pays for the crash.
        Assert.Equal(0, stored.AgentAttempts);
        Assert.Equal(1, stored.InfrastructureAttempts);

        // The Succeeded row stays the terminal fact; recovery must not rewrite it as a failure.
        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Null(run.CommitSha);
        Assert.Null(run.FailureReason);

        // Without a commit this is not a review-pending success: no marker and no agent cost.
        Assert.Empty(await ReadEventsAsync(succeededRun.Id));

        // No child task was invented by recovery; the plan is replayed by the next run instead.
        Assert.Single(await ReadTasksAsync(graph.Project.Id));

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(now, agent.StateChangedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(initialCost, agent.CostToday);

        // Next tick: the backoff holds the goal briefly, then the same task is claimable again.
        Assert.Null(await Queue.TryClaimAsync(
            graph.Project.Id,
            "worker-2",
            TimeSpan.FromMinutes(10)));

        await SetAvailableAtAsync(graph.Task.Id, now.AddMinutes(-1));
        var reclaimed = await Queue.TryClaimAsync(
            graph.Project.Id,
            "worker-2",
            TimeSpan.FromMinutes(10));

        Assert.NotNull(reclaimed);
        Assert.Equal(graph.Task.Id, reclaimed.TaskId);
        Assert.Equal(WorkItemStatus.Running, reclaimed.Task.Status);
        Assert.Equal(2, reclaimed.Attempt);
        Assert.Equal(1, reclaimed.Task.AgentAttempts);
        Assert.Equal("worker-2", reclaimed.LeaseOwner);
    }

    [Fact]
    public async Task RecoverExpired_WhenTheLatestRunIsAlreadyFailed_RequeuesAndResetsTheAgent()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddTerminalRunAsync(
            graph,
            claim.Attempt,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.LeaseOwner);
        Assert.Equal(now + DapperTaskQueue.RecoveryBackoff, task.AvailableAt, TimeSpan.FromMilliseconds(1));

        // The run was already terminal before recovery; its failure evidence must stay intact.
        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("VerifyFailed", run.FailureReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(now, agent.StateChangedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task RecoverExpired_WhenTheLatestRunIsAlreadyFailedAtTheAgentBudget_RequeuesOnTheInfrastructureBudget()
    {
        var graph = await SeedGraphAsync(maxAttempts: 3, attempts: 2);
        var claim = await ClaimAsync(graph);
        Assert.Equal(3, claim.Attempt);
        Assert.Equal(3, claim.Task.AgentAttempts);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddTerminalRunAsync(
            graph,
            claim.Attempt,
            RunStatus.Failed,
            RunFailureReason.VerifyFailed);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        var task = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.Null(task.LeaseOwner);

        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("VerifyFailed", run.FailureReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(now, agent.StateChangedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task RecoverExpired_UsesTheConfiguredInfrastructureBudget()
    {
        var graph = await SeedGraphAsync(infrastructureAttempts: 1);
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddActiveRunAsync(graph, claim.Attempt);

        var queue = new DapperTaskQueue(Database.CreateFactory(), maxInfrastructureFailures: 2);
        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.InfrastructureFailed, stored.StopReason);
        Assert.Contains("2 of 2", stored.StopDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecoverExpired_ExpiresPendingApprovalsOnTheFailedRun()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        var run = await AddActiveRunAsync(graph, claim.Attempt, RunStatus.WaitingForApproval);

        Guid pendingId;
        Guid approvedId;
        var decidedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using (var db = Database.CreateDbContext())
        {
            var pending = new Approval
            {
                RunId = run.Id,
                Status = ApprovalStatus.Pending
            };
            var approved = new Approval
            {
                RunId = run.Id,
                Status = ApprovalStatus.Approved,
                DecidedAt = decidedAt
            };
            db.Approvals.AddRange(pending, approved);
            await db.SaveChangesAsync();
            pendingId = pending.Id;
            approvedId = approved.Id;
        }

        var now = DateTimeOffset.UtcNow;
        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        await using var verify = Database.CreateDbContext();
        var pendingStored = await verify.Approvals.AsNoTracking().SingleAsync(a => a.Id == pendingId);
        Assert.Equal(ApprovalStatus.Expired, pendingStored.Status);
        Assert.NotNull(pendingStored.DecidedAt);
        Assert.Equal(now, pendingStored.DecidedAt.Value, TimeSpan.FromMilliseconds(1));

        var approvedStored = await verify.Approvals.AsNoTracking().SingleAsync(a => a.Id == approvedId);
        Assert.Equal(ApprovalStatus.Approved, approvedStored.Status);
        Assert.Equal(decidedAt, approvedStored.DecidedAt!.Value, TimeSpan.FromMilliseconds(1));

        var runStored = await verify.Runs.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        Assert.Equal(RunStatus.Failed, runStored.Status);
    }

    [Fact]
    public async Task RecoverExpired_RepeatedLeaseExpiry_BlocksWithInfrastructureFailed()
    {
        var graph = await SeedGraphAsync(infrastructureAttempts: 4);
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddActiveRunAsync(graph, claim.Attempt);
        await SetAgentWorkingAsync(graph.Agent.Id, graph.Task.Title);

        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.InfrastructureFailed, stored.StopReason);
        Assert.Contains("5 of 5", stored.StopDetail, StringComparison.Ordinal);
        Assert.Contains("lease expired", stored.StopDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseUntil);
        Assert.Equal(5, stored.InfrastructureAttempts);

        var run = await ReadRunAsync(graph.Task.Id);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("LeaseExpired", run.FailureReason);

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.NotNull(agent.StateChangedAt);
    }

    [Fact]
    public async Task RecoverExpired_DoesNotResetAnAgentWithAnotherActiveRun()
    {
        var graph = await SeedGraphAsync();
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddActiveRunAsync(graph, claim.Attempt);

        var now = DateTimeOffset.UtcNow;
        var otherTask = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "another active task",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            MaxAttempts = 3,
            StartedAt = now.AddMinutes(-1),
            AvailableAt = now.AddMinutes(-1),
            LeaseOwner = "worker-2",
            LeaseUntil = now.AddMinutes(10)
        };

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(otherTask);
            db.Runs.Add(new Run
            {
                TaskId = otherTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        await SetAgentWorkingAsync(graph.Agent.Id, otherTask.Title);

        var recovered = await Queue.RecoverExpiredAsync(graph.Project.Id, now);

        Assert.Equal(1, recovered);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);

        // The expired task is retried, but this agent is still running another active run. Recovery
        // must not publish Idle/CurrentTask = null over that run.
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Working, agent.State);
        Assert.Equal(otherTask.Title, agent.CurrentTask);
    }

    [Fact]
    public async Task RecoverExpired_LeavesDemoRunningTasksWithoutALeaseUntouched()
    {
        await Database.SeedAsync();

        Guid projectId;
        Guid[] runningTaskIds;
        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            runningTaskIds = await db.TaskItems
                .Where(task => task.Status == WorkItemStatus.Running)
                .Select(task => task.Id)
                .ToArrayAsync();
            Assert.Equal(2, runningTaskIds.Length);
        }

        var recovered = await Queue.RecoverExpiredAsync(projectId, DateTimeOffset.UtcNow);

        Assert.Equal(0, recovered);
        var tasks = await ReadTasksAsync(projectId);
        Assert.All(
            tasks.Where(task => runningTaskIds.Contains(task.Id)),
            task =>
            {
                Assert.Equal(WorkItemStatus.Running, task.Status);
                Assert.Null(task.LeaseOwner);
                Assert.Null(task.LeaseUntil);
            });

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Runs.CountAsync(run => run.Status == RunStatus.Failed));
        Assert.Equal(3, await verify.Runs.CountAsync(run =>
            run.Status == RunStatus.Running || run.Status == RunStatus.WaitingForApproval));
    }

    [Fact]
    public async Task RecoverExpired_IsScopedToTheRequestedProject()
    {
        var now = DateTimeOffset.UtcNow;
        var projectA = TestData.NewProject($"queue-a-{Guid.NewGuid():N}");
        var projectB = TestData.NewProject($"queue-b-{Guid.NewGuid():N}");
        var taskA = TestData.NewTask(projectA, "task-a", priority: 1, createdAt: now.AddMinutes(-2));
        var taskB = TestData.NewTask(projectB, "task-b", priority: 1, createdAt: now.AddMinutes(-2));
        await SaveAsync(projectA, taskA);
        await SaveAsync(projectB, taskB);

        var claimA = await Queue.TryClaimAsync(projectA.Id, "worker-a", TimeSpan.FromMinutes(10));
        var claimB = await Queue.TryClaimAsync(projectB.Id, "worker-b", TimeSpan.FromMinutes(10));
        Assert.NotNull(claimA);
        Assert.NotNull(claimB);
        await ExpireLeaseAsync(taskA.Id);
        await ExpireLeaseAsync(taskB.Id);

        var recovered = await Queue.RecoverExpiredAsync(projectA.Id, DateTimeOffset.UtcNow);

        Assert.Equal(1, recovered);
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(taskA.Id)).Status);
        var untouched = await ReadTaskAsync(taskB.Id);
        Assert.Equal(WorkItemStatus.Running, untouched.Status);
        Assert.Equal("worker-b", untouched.LeaseOwner);
    }

    [Fact]
    public async Task TryClaim_TwoConcurrentClaimersInOneScopeReceiveAtMostOneTask()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        var older = TestData.NewTask(
            project,
            "older",
            createdAt: now.AddMinutes(-10),
            workScope: "checkout");
        var newer = TestData.NewTask(
            project,
            "newer",
            createdAt: now.AddMinutes(-5),
            workScope: "checkout");
        await SaveAsync(project, older, newer);

        var queueA = new DapperTaskQueue(Database.CreateFactory());
        var queueB = new DapperTaskQueue(Database.CreateFactory());
        var claims = await Task.WhenAll(
            queueA.TryClaimAsync(project.Id, "worker-a", TimeSpan.FromMinutes(10)),
            queueB.TryClaimAsync(project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        var winner = Assert.Single(claims.OfType<TaskClaim>());
        Assert.Equal(older.Id, winner.TaskId);

        var stored = await ReadTasksAsync(project.Id);
        Assert.Single(stored, task => task.Status == WorkItemStatus.Running);
        Assert.Single(stored, task => task.Status == WorkItemStatus.Ready);
        Assert.Equal(older.Id, stored.Single(task => task.Status == WorkItemStatus.Running).Id);
        Assert.Equal(newer.Id, stored.Single(task => task.Status == WorkItemStatus.Ready).Id);
    }

    [Fact]
    public async Task EnforceAttemptBudget_BlocksAnExhaustedReadyRowAndNeverUsesTheClaimSequence()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"queue-{Guid.NewGuid():N}");
        // The incident shape: Attempts is low, but the normal agent budget is spent.
        var exhausted = TestData.NewTask(project, "exhausted", attempts: 1, maxAttempts: 3);
        exhausted.AgentAttempts = 3;
        // The opposite shape: infrastructure retries inflated the claim sequence, but the agent
        // still has attempts left. It must stay claimable.
        var retried = TestData.NewTask(project, "retried", attempts: 9, maxAttempts: 3);
        retried.AgentAttempts = 1;
        await SaveAsync(project, exhausted, retried);

        var blocked = await Queue.EnforceAttemptBudgetAsync(project.Id, now);

        Assert.Equal(1, blocked);
        var storedExhausted = await ReadTaskAsync(exhausted.Id);
        Assert.Equal(WorkItemStatus.Blocked, storedExhausted.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, storedExhausted.StopReason);
        Assert.Contains("3 of 3", storedExhausted.StopDetail, StringComparison.Ordinal);
        Assert.Contains("claim sequence 1", storedExhausted.StopDetail, StringComparison.Ordinal);
        Assert.Null(storedExhausted.LeaseOwner);
        Assert.Null(storedExhausted.ClaimedAgentId);
        // The monotonic sequence is never rewound by the watchdog.
        Assert.Equal(1, storedExhausted.Attempts);
        Assert.Equal(3, storedExhausted.AgentAttempts);

        var storedRetried = await ReadTaskAsync(retried.Id);
        Assert.Equal(WorkItemStatus.Ready, storedRetried.Status);
        Assert.Null(storedRetried.StopReason);

        var claim = await Queue.TryClaimAsync(project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        Assert.Equal(retried.Id, claim.TaskId);
        Assert.Equal(10, claim.Attempt);
        Assert.Equal(2, claim.Task.AgentAttempts);
    }

    [Fact]
    public async Task EnforceAttemptBudget_BlocksAStaleExhaustedRunningRowButLeavesALiveFinalAttempt()
    {
        var graph = await SeedGraphAsync(attempts: 2, maxAttempts: 3);
        var claim = await ClaimAsync(graph);
        Assert.Equal(3, claim.Task.AgentAttempts);

        // The final allowed attempt holds a live lease and is allowed to finish; its own failure
        // is what applies the block with the mapped reason.
        Assert.Equal(0, await Queue.EnforceAttemptBudgetAsync(graph.Project.Id, DateTimeOffset.UtcNow));
        Assert.Equal(WorkItemStatus.Running, (await ReadTaskAsync(graph.Task.Id)).Status);

        // Once the lease and any active run are gone, the row is the stale Running variant and must
        // not stay invisible forever. It becomes a Needs Attention row with MaxAttempts.
        await ExpireLeaseAsync(graph.Task.Id);
        Assert.Equal(1, await Queue.EnforceAttemptBudgetAsync(graph.Project.Id, DateTimeOffset.UtcNow));

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, stored.StopReason);
        Assert.Contains("Running", stored.StopDetail, StringComparison.Ordinal);
        Assert.Null(stored.LeaseOwner);
        Assert.Equal(3, stored.Attempts);
        Assert.Equal(3, stored.AgentAttempts);
    }

    [Fact]
    public async Task EnforceAttemptBudget_IsIdempotentAndLeavesAnActiveRunAlone()
    {
        var graph = await SeedGraphAsync(attempts: 2, maxAttempts: 3);
        var claim = await ClaimAsync(graph);
        await ExpireLeaseAsync(graph.Task.Id);
        await AddActiveRunAsync(graph, claim.Attempt);

        // A live run still owns the last attempt even if the lease clock expired; lease recovery,
        // not the attempt watchdog, is the path that decides its fate.
        Assert.Equal(0, await Queue.EnforceAttemptBudgetAsync(graph.Project.Id, DateTimeOffset.UtcNow));
        Assert.Equal(WorkItemStatus.Running, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    private async Task<TaskGraph> SeedGraphAsync(
        int attempts = 0,
        int maxAttempts = 3,
        int infrastructureAttempts = 0)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Attempts = attempts;
        graph.Task.AgentAttempts = attempts;
        graph.Task.MaxAttempts = maxAttempts;
        graph.Task.InfrastructureAttempts = infrastructureAttempts;
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<TaskClaim> ClaimAsync(TaskGraph graph)
    {
        var claim = await Queue.TryClaimAsync(graph.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        Assert.NotNull(claim);
        return claim;
    }

    private async Task AddBudgetReservationAsync(TaskGraph graph, int attempt)
    {
        await using var db = Database.CreateDbContext();
        db.BudgetReservations.Add(new BudgetReservation
        {
            ProjectId = graph.Project.Id,
            TaskId = graph.Task.Id,
            Attempt = attempt,
            LeaseOwner = "worker-1",
            AmountUsd = 1m,
            StartedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds the project, one role and enough agents for every task. The queue reserves one agent
    /// per claim, so a queue test that expects N simultaneous claims needs N roster agents.
    /// </summary>
    private async Task SaveAsync(Project project, params TaskItem[] tasks)
    {
        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);

        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"queue-role-{suffix}",
            AgentName = "queue-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Roles.Add(role);

        foreach (var task in tasks.Where(task => task.RoleId is null))
        {
            task.Role = role;
        }

        var agentCount = Math.Max(1, tasks.Length);
        for (var index = 0; index < agentCount; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = $"Queue Agent {index}",
                Initials = $"Q{index}",
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        db.TaskItems.AddRange(tasks);
        await db.SaveChangesAsync();
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task<List<TaskItem>> ReadTasksAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId)
            .ToListAsync();
    }

    private async Task<Run> ReadRunAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Runs.AsNoTracking().SingleAsync(run => run.TaskId == taskId);
    }

    private async Task<AgentInstance> ReadAgentAsync(Guid agentId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
    }

    private async Task SetAgentWorkingAsync(Guid agentId, string currentTask)
    {
        await using var db = Database.CreateDbContext();
        await db.Agents
            .Where(agent => agent.Id == agentId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.State, AgentState.Working)
                .SetProperty(agent => agent.CurrentTask, (string?)currentTask)
                .SetProperty(agent => agent.StateChangedAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    private async Task SetAvailableAtAsync(Guid taskId, DateTimeOffset availableAt)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.AvailableAt, availableAt));
    }

    private async Task SetStatusAsync(Guid taskId, WorkItemStatus status)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, status));
    }

    private async Task ExpireLeaseAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.LeaseUntil, DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    private async Task<Run> AddTerminalRunAsync(
        TaskGraph graph,
        int attempt,
        RunStatus status,
        RunFailureReason reason)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = $"ses_test_{Guid.NewGuid():N}",
            Status = status,
            Attempt = attempt,
            WorktreePath = "/tmp/agentatrium-tests/worktree",
            BranchName = "feat/test",
            FailureReason = reason.ToString(),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CostUsd = 0.01m
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task<Guid> AddWorkerAsync()
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = "recovery-worker-" + Guid.NewGuid().ToString("N"),
            TokenHash = "test-token-hash",
            LastSeenAt = DateTimeOffset.UtcNow,
            RecommendedSessionCapacity = 1,
            EffectiveSessionCapacity = 1
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker.Id;
    }

    private async Task<Run> AddActiveRunAsync(
        TaskGraph graph,
        int attempt,
        RunStatus status = RunStatus.Running,
        string? commitSha = null,
        decimal costUsd = 0m,
        Guid? workerId = null,
        bool withSession = true)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = withSession ? $"ses_test_{Guid.NewGuid():N}" : null,
            Status = status,
            Attempt = attempt,
            CommitSha = commitSha,
            WorktreePath = "/tmp/agentatrium-tests/worktree",
            BranchName = "feat/test",
            WorkerId = workerId,
            CostUsd = costUsd
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private sealed class RecordingSessionInterrupter : IRecoveredRunSessionInterrupter
    {
        public List<RecoveredRunSession> Sessions { get; } = [];

        public RecoveredRunInterruptResult Result { get; set; } =
            RecoveredRunInterruptResult.Success;

        public Task<RecoveredRunInterruptResult> InterruptAsync(
            RecoveredRunSession session,
            CancellationToken cancellationToken = default)
        {
            Sessions.Add(session);
            return Task.FromResult(Result);
        }
    }

    private async Task<List<RunEvent>> ReadEventsAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        return await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync();
    }
}
