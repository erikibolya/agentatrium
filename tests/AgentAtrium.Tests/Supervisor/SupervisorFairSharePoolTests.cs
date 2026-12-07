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
/// Cross-project fairness for the bounded supervisor pool. The pool must never let one project
/// occupy every builder slot while another project with claimable work waits, a lone project may
/// use all spare slots, and a capacity change or a pause/stop reallocates the freed share without
/// interrupting runs already in flight. The reviewer lane is independent of the builder slots.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorFairSharePoolTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "fair-share-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TwoProjectsWithReadyWork_CapacityTwo_ClaimOneEach()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2));
        var beta = await SeedProjectAsync("beta", readyCount: 3, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        // The regression: the first project used to take both pipelines and the second project
        // never received a claim, so it looked like it had no active runs.
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        var snapshot = state.Snapshot();
        Assert.Equal(2, snapshot.Loads.Count);
        Assert.All(snapshot.Loads, load => Assert.Equal(1, load.Slots));
        Assert.All(snapshot.Loads, load => Assert.Equal(1, load.Active));
        Assert.Empty(snapshot.WaitingProjects);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task TwoProjectsWithReadyWork_CapacityThree_BothProgress()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 3, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 3);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);
        Assert.Equal(3, executor.MaxConcurrent);

        // The spare third slot goes to the older project, but the newer one still progresses.
        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Equal(1, executor.Claims.Count(claim => claim.ProjectId == beta.Project.Id));

        var snapshot = state.Snapshot();
        Assert.Equal(
            2,
            snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(
            1,
            snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id).Slots);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ASingleProject_UsesEverySpareSlot()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 3);

        var (worker, state, executor, _) = CreatePool(capacity: 3);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.MaxConcurrent);
        Assert.All(executor.Claims, claim => Assert.Equal(alpha.Project.Id, claim.ProjectId));
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        var snapshot = state.Snapshot();
        var load = Assert.Single(snapshot.Loads);
        Assert.Equal(3, load.Slots);
        Assert.Equal(3, load.Active);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseOrStop_ReleasesTheShareToTheOtherProject(bool stop)
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 1, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);

        var loops = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(Now));
        var change = stop
            ? await loops.StopAsync(beta.Project.Id, ProjectLoopActors.Human, "fair-share test stop.", Now)
            : await loops.PauseAsync(beta.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(change.Succeeded, change.Outcome.ToString());

        // Releasing one pipeline frees a builder slot. The paused/stopped project must not receive
        // it; the ready project takes the released share and runs a second task.
        executor.ReleaseNext();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);

        var snapshot = state.Snapshot();
        Assert.DoesNotContain(snapshot.Loads, load => load.ProjectId == beta.Project.Id);
        Assert.Single(snapshot.Loads);
        Assert.Equal(alpha.Project.Id, snapshot.Loads[0].ProjectId);
        Assert.Equal(2, snapshot.Loads[0].Slots);

        // Whichever in-flight pipeline the release drained, beta receives no new claim and the
        // released share belongs to alpha. Beta's draining pipeline may still hold one slot until
        // it returns, so alpha's active count is one or two here.
        Assert.InRange(snapshot.Loads[0].Active, 1, 2);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task CapacityIncrease_StartsTheWaitingProject_WithoutInterruptingTheActiveRun()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-2));
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var time = new ManualTimeProvider(Now);
        var capacity = new FixedSupervisorCapacity(1);
        var (worker, state, executor, _) = CreatePool(
            capacity: 1,
            time: time,
            capacitySource: capacity);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims);
        Assert.Equal(alpha.Project.Id, executor.Claims[0].ProjectId);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.False(pool.IsCompleted);

        // A durable capacity change (a hire raises the roster) is visible on the next scheduling
        // decision while the alpha run is still in flight. The run is not cancelled or restarted.
        capacity.Capacity = 2;
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.False(pool.IsCompleted);
        Assert.Equal(2, state.Snapshot().Capacity);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ReviewLane_StillRunsWhileBuildersFromBothProjectsOccupyThePool()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 1, createdAt: Now.AddMinutes(-3));
        var beta = await SeedProjectAsync("beta", readyCount: 1, createdAt: Now.AddMinutes(-2));
        var gamma = await SeedProjectAsync("gamma", readyCount: 0, createdAt: Now.AddMinutes(-1));
        await AddReviewTaskAsync(gamma);

        var review = new BlockingReviewGate();
        var (worker, _, executor, _) = CreatePool(capacity: 2, reviewGate: review);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        await review.Started.WaitAsync(WaitTimeout);

        // Both builder slots stay occupied by the two projects while the reserved reviewer lane
        // advances the third project's review: a review is never blocked behind builders from
        // another project.
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(1, review.Calls);

        executor.ReleaseAll();
        review.Complete();
        await pool.WaitAsync(WaitTimeout);
    }

    private (SupervisorWorker Worker, SupervisorState State, GatedRunExecutor Executor, SupervisorRunCoordinator Coordinator)
        CreatePool(
            int capacity,
            TimeProvider? time = null,
            ISupervisorCapacity? capacitySource = null,
            IReviewGate? reviewGate = null)
    {
        var clock = time ?? new ManualTimeProvider(Now);
        var state = new SupervisorState(clock);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var supervisorOptions = Options.Create(options);
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, clock);
        var executor = new GatedRunExecutor();
        var coordinator = new SupervisorRunCoordinator(state);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, clock),
            queue,
            new QueueWorkSource(queue, supervisorOptions),
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            reviewGate ?? new RecordingReviewGate(),
            state,
            supervisorOptions,
            clock,
            NullLogger<SupervisorLoop>.Instance,
            coordinator);
        var worker = new SupervisorWorker(
            loop,
            new SupervisorRecovery(
                factory,
                queue,
                state,
                events,
                clock,
                NullLogger<SupervisorRecovery>.Instance),
            new SupervisorKeepAlive(
                factory,
                new ProjectLoopStore(factory, clock),
                clock,
                NullLogger<SupervisorKeepAlive>.Instance),
            state,
            new SupervisorSignal(clock),
            events,
            factory,
            new AgentStateReconciler(factory, clock, NullLogger<AgentStateReconciler>.Instance),
            supervisorOptions,
            clock,
            NullLogger<SupervisorWorker>.Instance,
            capacitySource ?? new FixedSupervisorCapacity(capacity));

        return (worker, state, executor, coordinator);
    }

    private static RunLifecycleResult ReviewPending() => new()
    {
        Action = RunLifecycleAction.ReviewPending,
        FromStatus = WorkItemStatus.Running,
        ToStatus = WorkItemStatus.Review
    };

    private async Task<SeededProject> SeedProjectAsync(
        string name,
        int readyCount,
        DateTimeOffset createdAt,
        int agentCount = 1)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            RepoPath = $"/tmp/{name}",
            DefaultBranch = "dev",
            CreatedAt = createdAt
        };
        var role = new Role
        {
            Name = $"{name}-builder",
            AgentName = $"{name}-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = $"{name} builder",
            Initials = name[..1].ToUpperInvariant(),
            Color = "#ffffff",
            DeskIndex = 0
        };

        db.AddRange(project, role, agent);

        for (var index = 1; index < agentCount; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = $"{name} builder {index + 1}",
                Initials = name[..1].ToUpperInvariant(),
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        for (var index = 0; index < readyCount; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                Project = project,
                Role = role,
                Title = $"{name}-ready-{index}",
                Description = "fair-share test",
                AcceptanceCriteria = "fair-share test",
                Status = WorkItemStatus.Ready,
                Attempts = 0,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-5).AddSeconds(index)
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = LoopStatus.Running,
            StartedAt = Now.AddHours(-1),
            DeadlineAt = Now.AddHours(1),
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return new SeededProject(project, role, agent);
    }

    private async Task AddReviewTaskAsync(SeededProject project)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = project.Project.Id,
            RoleId = project.Role.Id,
            Title = "fair-share-review",
            Description = "fair-share review",
            AcceptanceCriteria = "fair-share review",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            MaxAttempts = 3,
            AvailableAt = Now.AddMinutes(-5),
            CreatedAt = Now.AddMinutes(-5)
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();

        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = project.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        });
        await db.SaveChangesAsync();
    }

    private sealed record SeededProject(Project Project, Role Role, AgentInstance Agent);
}
