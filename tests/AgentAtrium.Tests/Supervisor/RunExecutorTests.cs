using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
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
/// End-to-end run executor tests: a real Postgres database, a real toy git repository and
/// worktree, the real OpenCode HTTP adapter against the scripted fake server, and the real
/// command runner for the verify step.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RunExecutorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Execute_HappyPath_PersistsEveryCheckpointAndRemovesTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, claimed: false);

        // Take the real Postgres claim so this test proves claim -> worktree -> session ->
        // prompt -> wait -> diff -> verify -> commit -> cleanup, not a hand-built claim only.
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(RunFailureReason.None, outcome.FailureReason);
        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.RunId);
        Assert.NotNull(outcome.CommitSha);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Null(stored.Run.FailureReason);
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.StartsWith("ses_", stored.Run.OpenCodeSessionId, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(stored.Run.PromptText));
        Assert.Contains(seeded.Task.Title, stored.Run.PromptText);
        Assert.Equal("Fake agent completed the task.", stored.Run.Summary);
        Assert.Equal(0.01m, stored.Run.CostUsd);
        Assert.Equal(1234, stored.Run.Tokens);
        Assert.NotNull(stored.Run.UsageJson);
        Assert.Contains("verified.marker", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.CommitSha);
        Assert.Matches("^([0-9a-f]{40}|[0-9a-f]{64})$", stored.Run.CommitSha);
        Assert.Equal(0, stored.Run.VerifyExitCode);
        Assert.Contains("verified", stored.Run.VerifyStdout, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.VerifyDurationMs);
        Assert.NotNull(stored.Run.EndedAt);
        Assert.False(Directory.Exists(stored.Run.WorktreePath));

        var branchSha = repo.RunGit("rev-parse", $"refs/heads/atrium/{seeded.Task.Id:N}");
        Assert.True(branchSha.Succeeded, branchSha.ToString());
        Assert.Equal(stored.Run.CommitSha, branchSha.StandardOutput.Trim());

        Assert.Equal(
            [
                "run.started",
                "worktree.created",
                "prompt.rendered",
                "session.created",
                "prompt.sent",
                "verify.completed",
                "run.succeeded"
            ],
            stored.Events);
        Assert.All(stored.EventIds, id => Assert.Equal(7, id.Version));

        using var usage = JsonDocument.Parse(stored.Run.UsageJson!);
        Assert.Equal(1000, usage.RootElement
            .GetProperty("session").GetProperty("usage").GetProperty("inputTokens").GetInt64());
    }

    [Fact]
    public async Task Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "agent-output.txt";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Failed, stored.Run.Status);
        Assert.Equal("VerifyFailed", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.BranchName);
        Assert.Equal(1, stored.Run.VerifyExitCode);
        Assert.Contains("missing verified.marker", stored.Run.VerifyStderr, StringComparison.Ordinal);
        Assert.Contains("missing verified.marker", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.Contains("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);

        var branch = repo.RunGit("rev-parse", "--verify", $"refs/heads/{stored.Run.BranchName}");
        Assert.True(branch.Succeeded, branch.ToString());
    }

    [Fact]
    public async Task Execute_Timeout_InterruptsOnceAndKeepsPartialEvidence()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            settings: Settings(runTimeoutSeconds: 1));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.TimedOut, outcome.Status);
        Assert.Equal(RunFailureReason.Timeout, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.TimedOut, stored.Run.Status);
        Assert.Equal("Timeout", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.False(string.IsNullOrWhiteSpace(stored.Run.PromptText));
        Assert.NotNull(stored.Run.UsageJson);
        Assert.NotNull(stored.Run.EndedAt);
        Assert.Contains("run.timeout", stored.Events);

        Assert.Equal(
            1,
            server.Requests.Count(request => request.Method == "POST" &&
                                              request.Path.Split('?')[0].EndsWith("/interrupt", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Execute_WrongSessionDirectory_FailsBeforePromptingAndKeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WrongDirectory);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.SessionDirectory, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("SessionDirectory", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.NotNull(stored.Run.OpenCodeSessionId);
        Assert.DoesNotContain(
            server.Requests,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/prompt", StringComparison.Ordinal));
        Assert.Contains(
            server.Requests,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("session.created", stored.Events);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_EmptyDiff_FailsBeforeVerify()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.EmptyDiff, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("EmptyDiff", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Null(stored.Run.VerifyCommand);
        Assert.Null(stored.Run.VerifyExitCode);
        Assert.DoesNotContain("verify.completed", stored.Events);
        Assert.DoesNotContain("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_WithoutVerifyCommand_DoesNotReportSuccess()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, configureProject: project => project.VerifyCommand = null);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.VerifyFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("VerifyFailed", stored.Run.FailureReason);
        Assert.Null(stored.Run.VerifyCommand);
        Assert.Contains("not configured", stored.Run.Feedback, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("verify.failed", stored.Events);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_WorktreeCreateFailure_PersistsAWorktreeFailureAndNoPath()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var branch = "atrium/" + seeded.Task.Id.ToString("N");
        var createBranch = repo.RunGit("branch", branch, ToyRepoFixture.BaseBranch);
        Assert.True(createBranch.Succeeded, createBranch.ToString());

        var executor = CreateExecutor(new UnusedRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.WorktreeFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal("WorktreeFailed", stored.Run.FailureReason);
        Assert.Null(stored.Run.WorktreePath);
        Assert.Null(stored.Run.BranchName);
        Assert.Contains("DuplicateBranch", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_InitialLeaseLoss_FailsWithoutStartingASession()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var queue = new ScriptedQueue([false]);
        var executor = CreateExecutor(new UnusedRunApi(), queue: queue);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.Null(stored.Run.OpenCodeSessionId);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(1, task.Attempts);
        Assert.Equal("test-worker", task.LeaseOwner);

        Assert.Equal(1, queue.RenewCalls);
    }

    [Fact]
    public async Task Execute_HeartbeatLeaseLoss_AbortsTheHangingSession()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        var seeded = await SeedAsync(repo);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new ScriptedQueue([true, false]);
        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            queue: queue,
            clock: clock,
            settings: Settings(leaseSeconds: 60, runTimeoutSeconds: 120));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var runTask = executor.ExecuteAsync(seeded.Claim, timeout.Token);

        await WaitForRequestAsync(
            server,
            request => request.Method == "POST" &&
                       request.Path.Split('?')[0].EndsWith("/wait", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(30));
        await queue.SecondRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.LeaseLost, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("LeaseLost", stored.Run.FailureReason);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.failed", stored.Events);
        Assert.DoesNotContain("run.timeout", stored.Events);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(2, queue.RenewCalls);
    }

    [Fact]
    public async Task Execute_ActiveRunExists_ReturnsTypedOutcomeWithoutASecondRun()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, attempt: 2);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var executor = CreateExecutor(new UnusedRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Null(outcome.RunId);
        Assert.Null(outcome.Status);
        Assert.Equal(RunFailureReason.ActiveRunExists, outcome.FailureReason);
        Assert.Contains("already active", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        var activeRuns = await verify.Runs
            .Where(row => row.TaskId == seeded.Task.Id &&
                          (row.Status == RunStatus.Starting ||
                           row.Status == RunStatus.Running ||
                           row.Status == RunStatus.WaitingForApproval))
            .CountAsync();
        Assert.Equal(1, activeRuns);
        Assert.Equal(1, await verify.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_FailedIdleOutcome_FailsWithOpenCodeFailed()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.IdleFailed);
        server.FailureMessage = "the model returned an error";
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.OpenCodeFailed, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("OpenCodeFailed", stored.Run.FailureReason);
        Assert.Contains("the model returned an error", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_UnexpectedException_MarksFailedUnexpectedAndKeepsTheWorktree()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo);
        var executor = CreateExecutor(new ThrowingRunApi());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.Unexpected, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal("Unexpected", stored.Run.FailureReason);
        Assert.Contains("InvalidOperationException", stored.Run.Feedback, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("run.failed", stored.Events);
    }

    [Fact]
    public async Task Execute_MissingProject_ReturnsTypedOutcomeWithoutARun()
    {
        var projectId = Guid.NewGuid();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = "Missing project",
            Description = "The project row does not exist.",
            AcceptanceCriteria = "Return a typed failure."
        };
        var claim = new TaskClaim(task, 1, "test-worker", DateTimeOffset.UtcNow.AddMinutes(5));
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.ProjectMissing, outcome.FailureReason);
        Assert.Contains(projectId.ToString(), outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_MissingAgent_ReturnsTypedOutcomeWithoutARun()
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, includeAgent: false);
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.AgentMissing, outcome.FailureReason);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("criteria")]
    public async Task Execute_BlankPromptField_ReturnsPromptFailedWithoutARun(string field)
    {
        using var repo = new ToyRepoFixture();
        var seeded = await SeedAsync(repo, task: task =>
        {
            switch (field)
            {
                case "title":
                    task.Title = "   ";
                    break;
                case "description":
                    task.Description = string.Empty;
                    break;
                default:
                    task.AcceptanceCriteria = string.Empty;
                    break;
            }
        });
        var executor = CreateExecutor(new UnusedRunApi());

        var outcome = await executor.ExecuteAsync(seeded.Claim);

        Assert.Null(outcome.RunId);
        Assert.Equal(RunFailureReason.PromptFailed, outcome.FailureReason);
        Assert.NotNull(outcome.Feedback);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Runs.CountAsync());
    }

    [Fact]
    public async Task Execute_CommittedAgentWork_IsRecordedFromTheBaseToHeadDiff()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAsync(repo);

        using var client = CreateClient(server);
        var inner = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        var committing = new CommittingRunApi(inner, "verified.marker", "verified\n");
        var executor = CreateExecutor(committing);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Equal(RunFailureReason.None, outcome.FailureReason);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Contains("verified.marker", stored.Run.DiffStat, StringComparison.Ordinal);
        Assert.NotNull(stored.Run.CommitSha);
        Assert.False(Directory.Exists(stored.Run.WorktreePath));

        var branchSha = repo.RunGit("rev-parse", $"refs/heads/atrium/{seeded.Task.Id:N}");
        Assert.True(branchSha.Succeeded, branchSha.ToString());
        Assert.Equal(stored.Run.CommitSha, branchSha.StandardOutput.Trim());
    }

    [Fact]
    public async Task Execute_Retry_ReusesTheKeptWorktreeAndRendersPreviousFeedback()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        var seeded = await SeedAsync(repo, attempt: 2);

        var worktreeService = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var handle = await worktreeService.CreateAsync(seeded.Project, seeded.Task);

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                FailureReason = RunFailureReason.VerifyFailed.ToString(),
                Feedback = "missing verified.marker",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient(server);
        var executor = CreateExecutor(
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance));

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(seeded.Claim, timeout.Token);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.NotNull(outcome.RunId);

        var stored = await LoadRunAsync(outcome.RunId!.Value);

        Assert.Equal(handle.Path, stored.Run.WorktreePath);
        Assert.Contains("Previous attempt", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("VerifyFailed", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("missing verified.marker", stored.Run.PromptText, StringComparison.Ordinal);
        Assert.Contains("worktree.reused", stored.Events);
        Assert.DoesNotContain("worktree.created", stored.Events);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
    }

    private async Task<SeededRun> SeedAsync(
        ToyRepoFixture repo,
        int attempt = 1,
        bool includeAgent = true,
        bool claimed = true,
        Action<TaskItem>? task = null,
        Action<Project>? configureProject = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "run-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = DateTimeOffset.UtcNow
        };

        configureProject?.Invoke(project);

        var role = new Role
        {
            Name = "run-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Run Agent",
            Initials = "RA",
            Color = "#ffffff",
            DeskIndex = 0
        };

        // Most tests create their claim directly, so the row must already look like the
        // post-claim state the queue writes. The happy path asks the real queue to claim instead.
        var taskItem = new TaskItem
        {
            Project = project,
            Role = role,
            Title = "Add the verified marker",
            Description = "Write verified.marker so the toy verify command passes.",
            AcceptanceCriteria = "The verify command exits zero and the change is committed.",
            Status = claimed ? WorkItemStatus.Running : WorkItemStatus.Ready,
            Attempts = claimed ? attempt : attempt - 1,
            MaxAttempts = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = claimed ? DateTimeOffset.UtcNow : null,
            LeaseOwner = claimed ? "test-worker" : null,
            LeaseUntil = claimed ? DateTimeOffset.UtcNow.AddMinutes(10) : null
        };

        task?.Invoke(taskItem);

        await using (var db = Database.CreateDbContext())
        {
            db.Add(project);
            db.Add(role);
            if (includeAgent)
            {
                db.Add(agent);
            }

            db.Add(taskItem);
            await db.SaveChangesAsync();
        }

        var claim = new TaskClaim(
            taskItem,
            attempt,
            "test-worker",
            DateTimeOffset.UtcNow.AddMinutes(10));

        return new SeededRun(project, role, agent, taskItem, claim);
    }

    private RunExecutor CreateExecutor(
        IOpenCodeRunApi openCode,
        ITaskQueue? queue = null,
        TimeProvider? clock = null,
        SupervisorOptions? settings = null)
    {
        var factory = Database.CreateFactory();
        var time = clock ?? TimeProvider.System;

        return new RunExecutor(
            factory,
            queue ?? new DapperTaskQueue(factory),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            openCode,
            new ProcessCommandRunner(),
            new RunEventStore(factory, time),
            Options.Create(settings ?? Settings()),
            time,
            NullLogger<RunExecutor>.Instance);
    }

    private static SupervisorOptions Settings(
        int leaseSeconds = 300,
        int runTimeoutSeconds = 30,
        int verifyTimeoutSeconds = 30) => new()
    {
        WorkerId = "test-worker",
        PollIntervalSeconds = 1,
        LeaseSeconds = leaseSeconds,
        RunTimeoutSeconds = runTimeoutSeconds,
        VerifyTimeoutSeconds = verifyTimeoutSeconds,
        MaxLoopHours = 1,
        RetryBackoffSeconds = 0,
        MaxConsecutiveFailures = 3,
        RequireNonEmptyDiff = true
    };

    private static HttpClient CreateClient(FakeOpenCodeServer server)
    {
        var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private async Task<StoredRun> LoadRunAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        var eventRows = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.Type })
            .ToListAsync();

        return new StoredRun(
            run,
            eventRows.Select(row => row.Type).ToList(),
            eventRows.Select(row => row.Id).ToList());
    }

    private static async Task WaitForRequestAsync(
        FakeOpenCodeServer server,
        Func<FakeOpenCodeRequest, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow + RequestTimeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (server.Requests.Any(predicate))
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The fake OpenCode server did not receive the expected request.");
    }

    private sealed record SeededRun(
        Project Project,
        Role Role,
        AgentInstance Agent,
        TaskItem Task,
        TaskClaim Claim);

    private sealed record StoredRun(
        Run Run,
        IReadOnlyList<string> Events,
        IReadOnlyList<Guid> EventIds);

    /// <summary>Queue double that scripts the renewal results and signals the second call.</summary>
    private sealed class ScriptedQueue(IReadOnlyList<bool> renewals) : ITaskQueue
    {
        private int _renewCalls;

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public TaskCompletionSource SecondRenewal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TaskClaim?> TryClaimAsync(
            Guid projectId,
            string owner,
            TimeSpan lease,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RenewAsync(
            TaskClaim claim,
            DateTimeOffset until,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _renewCalls);
            var result = call <= renewals.Count && renewals[call - 1];

            if (call == 2)
            {
                SecondRenewal.TrySetResult();
            }

            return Task.FromResult(result);
        }

        public Task<bool> ReleaseAsync(TaskClaim claim, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RequeueAsync(
            TaskClaim claim,
            DateTimeOffset availableAt,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> BlockAsync(
            TaskClaim claim,
            TaskStopReason reason,
            string detail,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> CountReadyAsync(Guid projectId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> RecoverExpiredAsync(
            Guid projectId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>OpenCode API that throws an unexpected exception from session creation.</summary>
    private sealed class ThrowingRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected fake failure.");
    }

    /// <summary>OpenCode API that must never be called by a test.</summary>
    private sealed class UnusedRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OpenCode was not expected to be called.");
    }

    /// <summary>
    /// Delegates to the real HTTP adapter, but commits a file in the worktree before the wait,
    /// so the run proves committed work is visible when the working-tree diff is empty.
    /// </summary>
    private sealed class CommittingRunApi(
        IOpenCodeRunApi inner,
        string relativePath,
        string content) : IOpenCodeRunApi
    {
        private string? _directory;

        public async Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            CancellationToken cancellationToken = default)
        {
            var created = await inner.CreateSessionAsync(directory, title, cancellationToken);
            _directory = created.Directory;
            return created;
        }

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            inner.SetAgentAsync(sessionId, agent, model, cancellationToken);

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public async Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            var directory = _directory
                ?? throw new InvalidOperationException("The fake session directory was not recorded.");
            var target = Path.Combine(directory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, content, cancellationToken);

            await GitAsync(directory, ["add", "-A"], cancellationToken);
            await GitAsync(directory, ["commit", "-m", "feat: agent commit"], cancellationToken);

            await inner.WaitAsync(sessionId, deadline, cancellationToken);
        }

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(sessionId, cancellationToken);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetStatsAsync(sessionId, cancellationToken);

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.GetDiffAsync(sessionId, cancellationToken);

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            inner.InterruptAsync(sessionId, cancellationToken);
    }

    private static async Task GitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANG"] = "C";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start git.");

        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = await process.StandardError.ReadToEndAsync(cancellationToken);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(60));

        await process.WaitForExitAsync(wait.Token);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed with {process.ExitCode}: {error}{output}");
        }
    }
}
