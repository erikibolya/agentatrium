using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The M2 exit test: a running project loop drains five ready tasks with the real queue, worktree
/// service, command runner, executor, lifecycle and supervisor loop against PostgreSQL and a
/// scripted OpenCode server, and stops itself with <c>QueueEmpty</c>.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class SupervisorPipelineTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "pipeline-worker";
    private const decimal FakeCostPerSession = 0.01m;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task ExecuteOnce_WithFiveReadyTasks_DrainsThemToDoneAndStopsQueueEmpty()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedAsync(repo, taskCount: 5);
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, out var state);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcomes = new List<LoopOutcome>();

        for (var tick = 0; tick < 12; tick++)
        {
            var outcome = await loop.ExecuteOnceAsync(timeout.Token);
            outcomes.Add(outcome);

            if (outcome.Kind == LoopOutcomeKind.Stopped)
            {
                break;
            }
        }

        Assert.Equal(6, outcomes.Count);
        Assert.All(outcomes.Take(5), outcome =>
        {
            Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
            Assert.NotNull(outcome.Work);
            Assert.NotNull(outcome.RunOutcome);
            Assert.True(outcome.RunOutcome!.Succeeded);
            Assert.NotNull(outcome.LifecycleResult);
            Assert.Equal(RunLifecycleAction.Completed, outcome.LifecycleResult!.Action);
        });

        Assert.Equal(
            5,
            outcomes.Take(5).Select(outcome => outcome.Work!.TaskId).Distinct().Count());

        var stopped = outcomes[^1];
        Assert.Equal(LoopOutcomeKind.Stopped, stopped.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, stopped.StopReason);
        Assert.Contains(WorkerId, stopped.StopDetail);

        // The loop cleared its in-memory active task after the last pipeline.
        var snapshot = state.Snapshot();
        Assert.Null(snapshot.ActiveTaskId);

        await using var db = Database.CreateDbContext();

        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == seeded.Project.Id)
            .OrderBy(task => task.CreatedAt)
            .ToListAsync();
        Assert.Equal(5, tasks.Count);
        Assert.All(tasks, task =>
        {
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.NotNull(task.CompletedAt);
            Assert.Null(task.LeaseOwner);
            Assert.Null(task.LeaseUntil);
            Assert.Null(task.StopReason);
        });

        var runs = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == seeded.Project.Id)
            .OrderBy(run => run.StartedAt)
            .ThenBy(run => run.Id)
            .ToListAsync();
        Assert.Equal(5, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Equal(1, run.Attempt);
            Assert.Null(run.FailureReason);
            Assert.Equal(0, run.VerifyExitCode);
            Assert.Contains("verified", run.VerifyStdout, StringComparison.Ordinal);
            Assert.Equal(seeded.Project.VerifyCommand, run.VerifyCommand);
            Assert.NotNull(run.VerifyDurationMs);
            Assert.NotNull(run.CommitSha);
            Assert.Matches("^([0-9a-f]{40}|[0-9a-f]{64})$", run.CommitSha);
            Assert.False(string.IsNullOrWhiteSpace(run.DiffStat));
            Assert.Contains("verified.marker", run.DiffStat, StringComparison.Ordinal);
            Assert.Equal(FakeCostPerSession, run.CostUsd);
            Assert.NotNull(run.OpenCodeSessionId);
            Assert.True(Directory.Exists(run.WorktreePath), $"worktree '{run.WorktreePath}' was removed");
        });
        Assert.Equal(5, runs.Select(run => run.WorktreePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var activeRuns = await db.Runs.CountAsync(run =>
            run.Task.ProjectId == seeded.Project.Id &&
            (run.Status == RunStatus.Starting ||
             run.Status == RunStatus.Running ||
             run.Status == RunStatus.WaitingForApproval));
        Assert.Equal(0, activeRuns);

        // The lifecycle added each run's persisted cost exactly once.
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.NotNull(agent.StateChangedAt);
        Assert.Equal(FakeCostPerSession * runs.Count, agent.CostToday);

        var loopRow = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == seeded.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loopRow.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loopRow.StopReason);
        Assert.Equal(ProjectLoopActors.Supervisor, loopRow.UpdatedBy);
        Assert.Contains(WorkerId, loopRow.StopDetail);

        // Every run left its verify and transition evidence, and the worktree branch remains.
        var runIds = runs.Select(run => run.Id).ToList();
        var events = await db.RunEvents
            .AsNoTracking()
            .Where(row => runIds.Contains(row.RunId))
            .Select(row => new { row.RunId, row.Type, row.PayloadJson })
            .ToListAsync();
        Assert.All(runs, run =>
        {
            var types = events.Where(row => row.RunId == run.Id).Select(row => row.Type).ToList();
            Assert.Contains("run.succeeded", types);
            Assert.Contains("verify.completed", types);
            Assert.Contains("worktree.retained", types);
            Assert.Contains(RunLifecycle.TransitionedEventType, types);
        });

        using var retainedPayload = JsonDocument.Parse(events
            .Where(row => row.Type == "worktree.retained")
            .Select(row => row.PayloadJson)
            .First());
        Assert.Equal(
            runs.First().WorktreePath,
            retainedPayload.RootElement.GetProperty("path").GetString());

        AssertBranchesRetained(repo, tasks);

        // Five OpenCode sessions, one per task, and no extra prompt.
        Assert.Equal(5, server.Sessions.Count);
        Assert.All(server.Sessions, session => Assert.Equal("completed", session.Status));
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheRunFails_AppliesTheLifecycleAndTheLoopKeepsDraining()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);

        // A failed run still retries under the attempt budget with RetryBackoffSeconds = 0, so the
        // same task is claimable again. Two tasks fail twice and block; the loop keeps going until
        // no task is claimable and no run is active, then stops QueueEmpty. That proves the loop
        // applies every outcome instead of stopping on the first failure.
        var seeded = await SeedAsync(repo, taskCount: 2, maxAttempts: 2);
        await StartLoopAsync(seeded.Project.Id);
        var loop = CreateLoop(server, out _, maxConsecutiveFailures: 10);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcomes = new List<LoopOutcome>();

        for (var tick = 0; tick < 12; tick++)
        {
            var outcome = await loop.ExecuteOnceAsync(timeout.Token);
            outcomes.Add(outcome);

            if (outcome.Kind == LoopOutcomeKind.Stopped)
            {
                break;
            }
        }

        Assert.Equal(5, outcomes.Count);
        Assert.All(outcomes.Take(4), outcome =>
        {
            Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
            Assert.Equal(RunStatus.Failed, outcome.RunOutcome!.Status);
        });
        Assert.Equal(2, outcomes.Take(4).Count(outcome => outcome.LifecycleResult!.Action == RunLifecycleAction.Retried));
        Assert.Equal(2, outcomes.Take(4).Count(outcome => outcome.LifecycleResult!.Action == RunLifecycleAction.Blocked));
        Assert.Equal(LoopStopReason.QueueEmpty, outcomes[^1].StopReason);

        await using var db = Database.CreateDbContext();
        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == seeded.Project.Id)
            .ToListAsync();
        Assert.All(tasks, task =>
        {
            Assert.Equal(WorkItemStatus.Blocked, task.Status);
            Assert.Equal(TaskStopReason.OpenCodeFailed, task.StopReason);
            Assert.NotNull(task.StopDetail);
        });

        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seeded.Agent.Id);
        // The runs ended, so the agent is available again; the blocked tasks carry the reason.
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);

        var loopRow = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loopRow.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loopRow.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithTheDefaultThirtySecondBackoff_WaitsAndThenRunsTheRetry()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));

        var seeded = await SeedAsync(
            repo,
            taskCount: 1,
            maxAttempts: 2,
            clockNow: clock.GetUtcNow());
        await StartLoopAsync(seeded.Project.Id, clock);
        var loop = CreateLoop(server, out _, clock, retryBackoffSeconds: 30);

        using var timeout = new CancellationTokenSource(TestTimeout);

        var first = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.RanTask, first.Kind);
        Assert.Equal(RunStatus.Failed, first.RunOutcome!.Status);
        Assert.Equal(RunLifecycleAction.Retried, first.LifecycleResult!.Action);

        // The failed task is Ready only after the default 30-second backoff. The loop must wait,
        // not stop QueueEmpty as M2.16 found.
        var waiting = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.NoWork, waiting.Kind);
        Assert.Contains("retry backoff", waiting.NoWorkDetail, StringComparison.OrdinalIgnoreCase);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectLoops
                .AsNoTracking()
                .SingleAsync(loopRow => loopRow.ProjectId == seeded.Project.Id);
            Assert.Equal(LoopStatus.Running, row.Status);
            Assert.Null(row.StopReason);

            var task = await db.TaskItems.AsNoTracking().SingleAsync(item => item.Id == seeded.Tasks[0].Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(clock.GetUtcNow().AddSeconds(30), task.AvailableAt);
            Assert.Equal(1, task.Attempts);
        }

        // The task is not claimable before AvailableAt, even by another worker.
        var probeQueue = new DapperTaskQueue(Database.CreateFactory(), clock);
        Assert.Null(await probeQueue.TryClaimAsync(
            seeded.Project.Id,
            "probe-worker",
            TimeSpan.FromMinutes(1),
            timeout.Token));

        server.Mode = FakeOpenCodeMode.SucceedWithEdit;
        server.EditRelativePath = "verified.marker";
        server.EditContent = "written by the retried run\n";
        clock.Advance(TimeSpan.FromSeconds(31));

        var retried = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.RanTask, retried.Kind);
        Assert.True(
            retried.RunOutcome!.Status == RunStatus.Succeeded,
            $"The retried run failed: {retried.RunOutcome.Status} {retried.RunOutcome.FailureReason} {retried.RunOutcome.Feedback}");
        Assert.Equal(2, retried.Work!.Claim!.Attempt);

        var drained = await loop.ExecuteOnceAsync(timeout.Token);
        Assert.Equal(LoopOutcomeKind.Stopped, drained.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, drained.StopReason);

        await using var verify = Database.CreateDbContext();
        var taskRow = await verify.TaskItems
            .AsNoTracking()
            .SingleAsync(item => item.Id == seeded.Tasks[0].Id);
        Assert.Equal(WorkItemStatus.Done, taskRow.Status);
        Assert.Equal(2, taskRow.Attempts);
    }

    private SupervisorLoop CreateLoop(
        FakeOpenCodeServer server,
        out SupervisorState state,
        TimeProvider? clock = null,
        int retryBackoffSeconds = 0,
        int maxConsecutiveFailures = 3)
    {
        var factory = Database.CreateFactory();
        var time = clock ?? TimeProvider.System;
        var queue = new DapperTaskQueue(factory, time);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 1,
            LeaseSeconds = 120,
            RunTimeoutSeconds = 60,
            VerifyTimeoutSeconds = 60,
            MaxLoopHours = 1,
            RetryBackoffSeconds = retryBackoffSeconds,
            MaxConsecutiveFailures = maxConsecutiveFailures,
            RequireNonEmptyDiff = true,
            // The M2 exit test explicitly exercises the legacy auto-complete policy. The M3
            // default is false; the reviewer gate is covered by ReviewGateTests.
            AutoCompleteReview = true
        });
        var events = new RunEventStore(factory, time);
        var openCode = new OpenCodeRunApi(CreateClient(server), NullLogger<OpenCodeRunApi>.Instance);
        var executor = new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            openCode,
            new ProcessCommandRunner(),
            events,
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            options,
            time,
            NullLogger<RunExecutor>.Instance);
        var lifecycle = new RunLifecycle(
            factory,
            queue,
            events,
            options,
            time,
            NullLogger<RunLifecycle>.Instance);

        state = new SupervisorState(time);

        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue,
            new QueueWorkSource(queue, options),
            executor,
            lifecycle,
            new NoOpReviewGate(),
            state,
            options,
            time,
            NullLogger<SupervisorLoop>.Instance);
    }

    private async Task<SeededPipeline> SeedAsync(
        ToyRepoFixture repo,
        int taskCount,
        int maxAttempts = 3,
        DateTimeOffset? clockNow = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = clockNow ?? DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "pipeline-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "pipeline-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Pipeline Agent",
            Initials = "PA",
            Color = "#ffffff",
            DeskIndex = 0
        };

        var tasks = new List<TaskItem>();
        for (var index = 0; index < taskCount; index++)
        {
            tasks.Add(new TaskItem
            {
                Project = project,
                Role = role,
                Title = $"Pipeline task {index + 1}",
                Description = "Write verified.marker so the toy verify command passes.",
                AcceptanceCriteria = "The verify command exits zero and the change is committed.",
                Status = WorkItemStatus.Ready,
                Priority = 3,
                MaxAttempts = maxAttempts,
                CreatedAt = now.AddSeconds(index),
                AvailableAt = now.AddMinutes(-1)
            });
        }

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent);
            db.TaskItems.AddRange(tasks);
            await db.SaveChangesAsync();
        }

        return new SeededPipeline(project, role, agent, tasks);
    }

    /// <summary>Starts the loop through the real human transition, as the board does.</summary>
    private async Task StartLoopAsync(Guid projectId, TimeProvider? clock = null)
    {
        var time = clock ?? TimeProvider.System;
        var store = new ProjectLoopStore(Database.CreateFactory(), time);
        var result = await store.StartAsync(projectId, "pipeline-test", time.GetUtcNow());

        Assert.True(result.Succeeded, $"the loop did not start: {result.Outcome}");
        Assert.Equal(LoopStatus.Running, result.Loop.Status);
    }

    private static void AssertBranchesRetained(ToyRepoFixture repo, IReadOnlyList<TaskItem> tasks)
    {
        var result = repo.RunGit("for-each-ref", "--format=%(refname:short)", "refs/heads/atrium/");
        Assert.True(result.Succeeded, result.ToString());

        var branches = result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0)
            .ToList();

        Assert.Equal(tasks.Count, branches.Count);
        Assert.Equal(branches.Count, branches.Distinct(StringComparer.Ordinal).Count());

        foreach (var task in tasks)
        {
            Assert.Contains($"atrium/{task.Id:N}", branches);
        }
    }

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private sealed record SeededPipeline(
        Project Project,
        Role Role,
        AgentInstance Agent,
        IReadOnlyList<TaskItem> Tasks);
}
