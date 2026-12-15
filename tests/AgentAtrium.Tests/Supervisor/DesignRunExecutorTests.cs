using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// DS-05 (renderer part): a successful design run goes through the design adapter instead of the
/// project verify command, leaves the task in Review, never starts the code reviewer and never
/// merges the design branch.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignRunExecutorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "design-worker";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task DS05_DesignRunUsesTheAdapterNotVerifyAndNeverMergesOrReviews()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        const string designPath = "src/AgentAtrium.Web/Components/DesignLab/StudyFixture/VariantA.razor";
        server.EditRelativePath = designPath;
        server.EditContent = "<section><h1>Compact rail</h1></section>\n";

        var seeded = await SeedAsync(repo);
        var designs = new RecordingDesignRunService();
        var commands = new RecordingCommandRunner();
        var client = server.CreateClient();
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var executor = new RunExecutor(
            factory,
            new DapperTaskQueue(factory),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            commands,
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(Settings()),
            time,
            NullLogger<RunExecutor>.Instance,
            language: null,
            designRuns: designs);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        Assert.Equal(1, designs.Calls);
        Assert.NotNull(designs.Context);
        Assert.Equal(seeded.Task.Id, designs.Context!.Task.Id);
        Assert.Equal(TaskKind.DesignStudy, designs.Context.Task.Kind);
        Assert.True(
            Directory.Exists(designs.Context.Handle.Path),
            "The design adapter receives the real run worktree.");
        Assert.NotNull(designs.Context.CommitSha);

        // The project verify command is not used by a design run.
        Assert.Empty(commands.Commands);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Null(task.CompletedAt);

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.TaskId == seeded.Task.Id);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Null(run.VerifyCommand);
        Assert.Null(run.VerifyExitCode);
        Assert.False(string.IsNullOrWhiteSpace(run.CommitSha));

        // No reviewer approval and no merge decision exist for the design run.
        Assert.Equal(0, await db.Approvals.CountAsync(row => row.RunId == run.Id));

        // The design branch is retained; its change never reaches the project default branch.
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{run.BranchName}").Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, designPath)));

        // The code reviewer never starts: no reviewer session and no reviewer prompt.
        Assert.DoesNotContain(
            server.Sessions,
            session => session.Prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DS21_WorkerValidationFailureFailsTheRunAndTheLifecycleRequeuesTheTask()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "src/AgentAtrium.Web/Components/DesignLab/StudyFixture/VariantA.razor";
        server.EditContent = "<section><h1>Compact rail</h1></section>\n";

        var seeded = await SeedAsync(repo);
        const string feedback =
            "The design variant failed validation: The study folder 'src/AgentAtrium.Web/Components/DesignLab/StudyFixture' has no manifest.json. Add a manifest that lists the variants.";
        var designs = new FailingDesignRunService(feedback);
        var commands = new RecordingCommandRunner();
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var executor = new RunExecutor(
            factory,
            new DapperTaskQueue(factory),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            commands,
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(Settings()),
            time,
            NullLogger<RunExecutor>.Instance,
            language: null,
            designRuns: designs);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.Equal(feedback, outcome.Feedback);
        Assert.Empty(commands.Commands);

        var lifecycle = new RunLifecycle(
            factory,
            new DapperTaskQueue(factory),
            new RunEventStore(factory, time),
            Options.Create(Settings()),
            time,
            NullLogger<RunLifecycle>.Instance);
        var applied = await lifecycle.ApplyAsync(outcome, seeded.Claim, timeout.Token);

        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.ClaimedAgentId);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.StopReason);
        var stored = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunId);
        Assert.Equal(feedback, stored.Feedback);
    }

    private async Task<SeededDesignRun> SeedAsync(ToyRepoFixture repo)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-run-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "Designer",
            AgentName = "design-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design a project-native variant.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Design a compact board",
            Description = "Produce two project-native variants in the Design Lab folder.",
            AcceptanceCriteria = "Both variants render and are ready for a human decision.",
            Status = WorkItemStatus.Running,
            Priority = 2,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 5,
            CreatedAt = now,
            AvailableAt = now,
            StartedAt = now,
            LeaseOwner = WorkerId,
            LeaseUntil = now.AddMinutes(10),
            ClaimedAgentId = agent.Id
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            Task = task,
            Title = task.Title,
            Brief = "A denser board built from the real components.",
            Status = DesignStudyStatus.BriefApproved,
            Round = 1,
            VariantCount = 3,
            AdapterKey = "fake-adapter",
            CreatedAt = now,
            UpdatedAt = now
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent, task, study);
            await db.SaveChangesAsync();
        }

        return new SeededDesignRun(
            project,
            task,
            new TaskClaim(task, 1, WorkerId, now.AddMinutes(10)));
    }

    private static SupervisorOptions Settings() => new()
    {
        WorkerId = WorkerId,
        PollIntervalSeconds = 1,
        LeaseSeconds = 300,
        RunTimeoutSeconds = 30,
        VerifyTimeoutSeconds = 30,
        MaxLoopHours = 1,
        RetryBackoffSeconds = 0,
        MaxConsecutiveFailures = 3,
        RequireNonEmptyDiff = true,
        AutoCompleteReview = false
    };

    private sealed record SeededDesignRun(Project Project, TaskItem Task, TaskClaim Claim);

    private sealed class RecordingDesignRunService : IDesignRunService
    {
        public int Calls { get; private set; }

        public DesignRunContext? Context { get; private set; }

        public Task<DesignRunOutcome> RunAsync(
            DesignRunContext context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Context = context;
            return Task.FromResult(DesignRunOutcome.Ok());
        }
    }

    private sealed class FailingDesignRunService(string feedback) : IDesignRunService
    {
        public int Calls { get; private set; }

        public Task<DesignRunOutcome> RunAsync(
            DesignRunContext context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(DesignRunOutcome.Failed(feedback));
        }
    }

    private sealed class RecordingCommandRunner : ICommandRunner
    {
        public List<string> Commands { get; } = [];

        public Task<AgentAtrium.Core.Processes.CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            Commands.Add(commandLine);
            return Task.FromResult(new AgentAtrium.Core.Processes.CommandResult(
                0, "ok", string.Empty, TimeSpan.Zero, false, false));
        }
    }
}
