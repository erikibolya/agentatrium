using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The bounded supervisor pool on top of the real dependency/scope queue. A limit of three claims
/// independent work concurrently while a dependent task and a later same-scope task stay Ready;
/// once their predecessors are Done the next pool pass claims them. Every claimed task keeps at
/// most one active run, which is the durable per-task invariant the pool must not break.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorPoolQueueOrderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "pool-queue-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task IndependentRunTogether_DependentAndSameScopeWait_ThenRun_WithOneActiveRunPerTask()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var independentA = await AddReadyTaskAsync(graph, "independent-a", priority: 1, createdOffsetMinutes: -10);
        var independentB = await AddReadyTaskAsync(graph, "independent-b", priority: 2, createdOffsetMinutes: -9);
        var scopedFirst = await AddReadyTaskAsync(graph, "scoped-first", priority: 3, createdOffsetMinutes: -8, scope: "shared");
        var dependent = await AddReadyTaskAsync(
            graph,
            "dependent",
            priority: 4,
            createdOffsetMinutes: -7,
            dependsOn: [independentA.Id]);
        var scopedSecond = await AddReadyTaskAsync(graph, "scoped-second", priority: 5, createdOffsetMinutes: -6, scope: "shared");

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new RunPersistingGatedExecutor(factory, graph.Agent.Id, time);
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new RecordingReviewGate();
        var coordinator = new SupervisorRunCoordinator(state);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            lifecycle,
            review,
            state,
            Options.Create(options),
            time,
            NullLogger<SupervisorLoop>.Instance,
            coordinator);
        var worker = new SupervisorWorker(
            loop,
            new SupervisorRecovery(
                factory,
                queue,
                state,
                new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                time,
                NullLogger<SupervisorRecovery>.Instance),
            new SupervisorKeepAlive(factory, new ProjectLoopStore(factory, time), time, NullLogger<SupervisorKeepAlive>.Instance),
            state,
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            factory,
            new AgentStateReconciler(factory, time, NullLogger<AgentStateReconciler>.Instance),
            Options.Create(options),
            time,
            NullLogger<SupervisorWorker>.Instance,
            new FixedSupervisorCapacity(3));

        // Pass one: three free slots claim the two independent tasks and the first scoped task.
        // The dependent task cannot overtake its Running dependency, and the later same-scope task
        // cannot overtake the earlier one, so neither is claimed.
        var firstPass = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        var firstClaims = executor.Claims.Select(claim => claim.TaskId).ToArray();
        Assert.Equal(3, firstClaims.Length);
        Assert.Equal(3, firstClaims.Distinct().Count());
        Assert.Contains(independentA.Id, firstClaims);
        Assert.Contains(independentB.Id, firstClaims);
        Assert.Contains(scopedFirst.Id, firstClaims);
        Assert.DoesNotContain(dependent.Id, firstClaims);
        Assert.DoesNotContain(scopedSecond.Id, firstClaims);

        // The independent tasks overlap: three executors are inside the pipeline at once.
        Assert.Equal(3, executor.MaxConcurrent);

        await using (var db = Database.CreateDbContext())
        {
            var statuses = await db.TaskItems
                .AsNoTracking()
                .Where(task => new[] { independentA.Id, independentB.Id, scopedFirst.Id, dependent.Id, scopedSecond.Id }.Contains(task.Id))
                .ToDictionaryAsync(task => task.Id, task => task.Status);

            Assert.Equal(WorkItemStatus.Running, statuses[independentA.Id]);
            Assert.Equal(WorkItemStatus.Running, statuses[independentB.Id]);
            Assert.Equal(WorkItemStatus.Running, statuses[scopedFirst.Id]);
            Assert.Equal(WorkItemStatus.Ready, statuses[dependent.Id]);
            Assert.Equal(WorkItemStatus.Ready, statuses[scopedSecond.Id]);
        }

        executor.ReleaseAll();
        await firstPass.WaitAsync(WaitTimeout);

        await CompleteTasksAsync(independentA.Id, independentB.Id, scopedFirst.Id);

        // Pass two: the dependency and the same scope are released by Done predecessors, so the
        // pool now claims exactly those two tasks.
        executor.ResetConcurrencyObservation();
        var secondPass = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(5).WaitAsync(WaitTimeout);

        var allClaims = executor.Claims.Select(claim => claim.TaskId).ToArray();
        Assert.Equal(5, allClaims.Length);
        Assert.Contains(dependent.Id, allClaims);
        Assert.Contains(scopedSecond.Id, allClaims);

        executor.ReleaseAll();
        await secondPass.WaitAsync(WaitTimeout);

        // One attempt per task, never two, and never two active runs for the same task.
        Assert.Equal(5, allClaims.Distinct().Count());

        await using (var verify = Database.CreateDbContext())
        {
            var activeRunsPerTask = await verify.Runs
                .AsNoTracking()
                .Where(run => run.Status == RunStatus.Starting
                    || run.Status == RunStatus.Running
                    || run.Status == RunStatus.WaitingForApproval)
                .GroupBy(run => run.TaskId)
                .Select(group => new { group.Key, Count = group.Count() })
                .ToListAsync();

            Assert.All(activeRunsPerTask, row => Assert.Equal(1, row.Count));
            Assert.Equal(5, await verify.Runs.AsNoTracking().CountAsync());
        }
    }

    private static RunLifecycleResult ReviewPending() => new()
    {
        Action = RunLifecycleAction.ReviewPending,
        FromStatus = WorkItemStatus.Running,
        ToStatus = WorkItemStatus.Review
    };

    private async Task<TaskGraph> SeedGraphAsync(LoopStatus status)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Done;
        for (var index = 1; index <= 2; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                DisplayName = $"Pool Agent {index}",
                Initials = $"P{index}",
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StartedAt = Now.AddHours(-1),
            DeadlineAt = Now.AddHours(1),
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<TaskItem> AddReadyTaskAsync(
        TaskGraph graph,
        string title,
        int priority,
        int createdOffsetMinutes,
        string? scope = null,
        IReadOnlyList<Guid>? dependsOn = null)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "pool queue ordering",
            AcceptanceCriteria = "pool queue ordering",
            Status = WorkItemStatus.Ready,
            Priority = priority,
            Attempts = 0,
            MaxAttempts = 3,
            AvailableAt = Now.AddMinutes(-5),
            CreatedAt = Now.AddMinutes(createdOffsetMinutes),
            WorkScope = scope,
            DependsOnTaskIds = dependsOn?.ToList() ?? []
        };

        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>Marks the first-pass work Done and releases its runs, as the real lifecycle would.</summary>
    private async Task CompleteTasksAsync(params Guid[] taskIds)
    {
        await using var db = Database.CreateDbContext();

        var tasks = await db.TaskItems
            .Where(task => taskIds.Contains(task.Id))
            .ToListAsync();
        foreach (var task in tasks)
        {
            task.Status = WorkItemStatus.Done;
            task.CompletedAt = Now;
            task.LeaseOwner = null;
            task.LeaseUntil = null;
        }

        var runs = await db.Runs
            .Where(run => taskIds.Contains(run.TaskId))
            .ToListAsync();
        foreach (var run in runs)
        {
            run.Status = RunStatus.Succeeded;
            run.EndedAt = Now;
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A gated executor that also persists the durable run row when the pipeline starts. The
    /// unique active-run index would reject a second active run for the same task, so the test
    /// proves the pool never claims a task that already has one.
    /// </summary>
    private sealed class RunPersistingGatedExecutor(
        IDbContextFactory<AtriumDbContext> factory,
        Guid agentId,
        TimeProvider time) : IRunExecutor
    {
        private readonly GatedRunExecutor _gate = new();

        public IReadOnlyList<TaskClaim> Claims => _gate.Claims;

        public int MaxConcurrent => _gate.MaxConcurrent;

        public Task WaitForStartedAsync(int count) => _gate.WaitForStartedAsync(count);

        public void ReleaseAll() => _gate.ReleaseAll();

        public void ResetConcurrencyObservation() => _gate.ResetConcurrencyObservation();

        public async Task<RunOutcome> ExecuteAsync(
            TaskClaim claim,
            CancellationToken cancellationToken = default)
        {
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                db.Runs.Add(new Run
                {
                    Id = Guid.NewGuid(),
                    TaskId = claim.TaskId,
                    AgentInstanceId = claim.Task.ClaimedAgentId ?? agentId,
                    Status = RunStatus.Running,
                    Attempt = claim.Attempt,
                    StartedAt = time.GetUtcNow(),
                    WorktreePath = $"/worktrees/{claim.TaskId:N}",
                    BranchName = $"atrium/{claim.TaskId:N}",
                    OpenCodeSessionId = $"session-{Guid.NewGuid():N}"
                });
                await db.SaveChangesAsync(cancellationToken);
            }

            return await _gate.ExecuteAsync(claim, cancellationToken);
        }
    }
}
