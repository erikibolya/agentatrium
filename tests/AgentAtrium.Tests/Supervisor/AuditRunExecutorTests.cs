using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Audit;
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
/// A3: the audit executor path is read-only. It prepares the planning worktree, prompts one
/// session, parses/persists the report, can auto-create remediation tasks and marks the run
/// Succeeded with no commit/verify/reviewer. The lifecycle then moves the audit task
/// Running -> Done; malformed output blocks with AuditFailed, an infrastructure failure requeues.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class AuditRunExecutorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task AUD03_AuditRunIsReadOnlyPersistsTheReportAndCompletesWithoutReview()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {
              "summary": "One lease issue.",
              "findings": [
                {
                  "severity": "High",
                  "area": "worker",
                  "title": "Lease heartbeat races the terminal write",
                  "evidence": "src/Worker/Lease.cs:42",
                  "impact": "A recovered run can write after the terminal row.",
                  "suggestedFix": "Take the lease check inside the same transaction.",
                  "testGap": "A concurrent recovery test.",
                  "role": "Programmer"
                }
              ]
            }
            """;
        var seeded = await SeedAuditAsync(repo, AuditMode.ReportOnly, AuditSeverity.High, maxTasks: 8);
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        var remediation = NewRemediation();
        var executor = CreateExecutor(
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            queue,
            remediation);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        Assert.True(outcome.AuditCompleted);
        Assert.False(outcome.CompletesTask);
        Assert.Null(outcome.CommitSha);

        var stored = await LoadRunAsync(outcome.RunId!.Value);
        Assert.Equal(RunStatus.Succeeded, stored.Run.Status);
        Assert.Null(stored.Run.CommitSha);
        Assert.Null(stored.Run.VerifyExitCode);
        Assert.NotEqual(repo.Path, stored.Run.WorktreePath);
        Assert.True(Directory.Exists(stored.Run.WorktreePath));
        Assert.Contains("prompt.rendered", stored.Events);
        Assert.Contains("prompt.sent", stored.Events);
        Assert.Contains("audit.report.stored", stored.Events);
        Assert.Contains("run.succeeded", stored.Events);
        Assert.DoesNotContain("verify.completed", stored.Events);
        Assert.DoesNotContain("worktree.retained", stored.Events);
        Assert.DoesNotContain("review.pending", stored.Events);

        // The executor persists the report but leaves the task Running; the lifecycle is the one
        // writer of Running -> Done and never a Review transition.
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.TaskId);
            Assert.Equal(WorkItemStatus.Running, task.Status);

            var audit = await db.ProjectAudits.AsNoTracking().SingleAsync();
            Assert.Equal(ProjectAuditStatus.ReportReady, audit.Status);
            Assert.Equal(1, audit.FindingCount);
            Assert.Equal("One lease issue.", audit.Summary);

            var finding = await db.AuditFindings.AsNoTracking().SingleAsync();
            Assert.Equal(AuditSeverity.High, finding.Severity);
            Assert.Equal(AuditFindingStatus.Open, finding.Status);
            Assert.Equal("Programmer", finding.SuggestedRole);
            Assert.Equal(1, finding.Priority);
        }

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, claim!);

        Assert.Equal(RunLifecycleAction.AuditCompleted, applied.Action);
        Assert.Equal(WorkItemStatus.Running, applied.FromStatus);
        Assert.Equal(WorkItemStatus.Done, applied.ToStatus);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.TaskId);
            Assert.Equal(WorkItemStatus.Done, task.Status);
            Assert.NotNull(task.CompletedAt);
            Assert.Null(task.StopReason);

            var events = await db.RunEvents.AsNoTracking()
                .Where(row => row.RunId == outcome.RunId && row.Type == RunLifecycle.ReviewPendingEventType)
                .CountAsync();
            Assert.Equal(0, events);
            Assert.Equal(
                0,
                await db.Approvals.CountAsync(row => row.RunId == outcome.RunId));
        }
    }

    [Fact]
    public async Task AUD03_AutoCreateUsesThresholdMaxAndOrderAndCompletesTheAuditTask()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = """
            {"summary":"Three findings.","findings":[
              {"severity":"Medium","area":"docs","title":"Medium docs","evidence":"docs/a.md:1"},
              {"severity":"Critical","area":"auth","title":"Critical auth","evidence":"src/Auth.cs:10"},
              {"severity":"High","area":"deploy","title":"High deploy","evidence":"deploy/runbook.md:9"},
              {"severity":"Low","area":"tests","title":"Low test","evidence":"tests/a.cs:1"}
            ]}
            """;
        var seeded = await SeedAuditAsync(repo, AuditMode.AutoCreate, AuditSeverity.High, maxTasks: 2);
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        var executor = CreateExecutor(
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            queue,
            NewRemediation());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        Assert.True(outcome.AuditCompleted);

        await using (var db = Database.CreateDbContext())
        {
            var audit = await db.ProjectAudits.AsNoTracking().SingleAsync();
            Assert.Equal(ProjectAuditStatus.Completed, audit.Status);

            var tasks = await db.TaskItems.AsNoTracking()
                .Where(row => row.ProjectId == seeded.Project.Id && row.Kind == TaskKind.Implementation)
                .OrderBy(row => row.Priority)
                .ThenBy(row => row.Title)
                .ToListAsync();
            Assert.Equal(2, tasks.Count);
            Assert.All(tasks, task => Assert.StartsWith("Remediate ", task.Title, StringComparison.Ordinal));
            Assert.Contains(tasks, task => task.Title.StartsWith("Remediate Critical", StringComparison.Ordinal));
            Assert.Contains(tasks, task => task.Title.StartsWith("Remediate High", StringComparison.Ordinal));
            Assert.All(tasks, task => Assert.DoesNotContain("Critical auth", task.Title, StringComparison.Ordinal));
            Assert.All(tasks, task => Assert.Equal(WorkItemStatus.Ready, task.Status));

            var open = await db.AuditFindings.AsNoTracking()
                .Where(row => row.Status == AuditFindingStatus.Open)
                .OrderBy(row => row.ReportOrder)
                .Select(row => row.Title)
                .ToListAsync();
            Assert.Equal(["Medium docs", "Low test"], open);

            Assert.Equal(
                2,
                await db.AuditFindings.CountAsync(row => row.Status == AuditFindingStatus.Created));
        }

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, claim!);
        Assert.Equal(RunLifecycleAction.AuditCompleted, applied.Action);

        await using var check = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Done,
            (await check.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.TaskId)).Status);
    }

    [Fact]
    public async Task AUD03_MalformedReportBlocksWithAuditFailedAndDoesNotRetry()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        server.AssistantReply = "I could not produce a report.";
        var seeded = await SeedAuditAsync(repo, AuditMode.ReportOnly, AuditSeverity.High, maxTasks: 8);
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        var executor = CreateExecutor(
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            queue,
            NewRemediation());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal(RunFailureReason.AuditReportInvalid, outcome.FailureReason);
        Assert.Contains("MissingReport", outcome.Feedback, StringComparison.Ordinal);

        await using (var db = Database.CreateDbContext())
        {
            var audit = await db.ProjectAudits.AsNoTracking().SingleAsync();
            Assert.Equal(ProjectAuditStatus.Failed, audit.Status);
            Assert.Equal(0, audit.FindingCount);
            Assert.Contains("MissingReport", audit.Error, StringComparison.Ordinal);
            Assert.Contains("could not produce", audit.Error, StringComparison.Ordinal);
        }

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, claim!);

        Assert.Equal(RunLifecycleAction.Blocked, applied.Action);
        Assert.Equal(TaskStopReason.AuditFailed, applied.StopReason);

        await using var check = Database.CreateDbContext();
        var task = await check.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.TaskId);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.AuditFailed, task.StopReason);
        Assert.Equal(1, task.AgentAttempts);
    }

    [Fact]
    public async Task AUD03_InfrastructureFailureRequeuesWithoutFailingTheReport()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Succeed);
        var seeded = await SeedAuditAsync(repo, AuditMode.ReportOnly, AuditSeverity.High, maxTasks: 8);
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            seeded.Project.Id,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);

        var executor = CreateExecutor(
            new UnavailableSetAgentRunApi(
                new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance)),
            queue,
            NewRemediation());

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim!, timeout.Token);

        Assert.Equal(RunFailureReason.Infrastructure, outcome.FailureReason);
        await using (var db = Database.CreateDbContext())
        {
            var audit = await db.ProjectAudits.AsNoTracking().SingleAsync();
            Assert.NotEqual(ProjectAuditStatus.Failed, audit.Status);
        }

        var lifecycle = CreateLifecycle();
        var applied = await lifecycle.ApplyAsync(outcome, claim!);

        Assert.Equal(RunLifecycleAction.Retried, applied.Action);
        await using var check = Database.CreateDbContext();
        var task = await check.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.TaskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.StopReason);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
    }

    private AuditRemediationService NewRemediation() =>
        new(
            Database.CreateFactory(),
            TimeProvider.System,
            events: null,
            logger: NullLogger<AuditRemediationService>.Instance);

    private RunExecutor CreateExecutor(
        IOpenCodeRunApi openCode,
        ITaskQueue queue,
        IAuditRemediationService remediation)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        return new RunExecutor(
            factory,
            queue,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            openCode,
            new ProcessCommandRunner(),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(Settings()),
            time,
            NullLogger<RunExecutor>.Instance,
            auditRemediation: remediation);
    }

    private RunLifecycle CreateLifecycle()
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        return new RunLifecycle(
            factory,
            new DapperTaskQueue(factory, time),
            new RunEventStore(factory, time),
            Options.Create(Settings()),
            time,
            NullLogger<RunLifecycle>.Instance);
    }

    private static SupervisorOptions Settings() => new()
    {
        WorkerId = "test-worker",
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

    private async Task<SeededAudit> SeedAuditAsync(
        ToyRepoFixture repo,
        AuditMode mode,
        AuditSeverity threshold,
        int maxTasks)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = "audit-" + Guid.NewGuid().ToString("N"),
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "Orchestrator",
            AgentName = "plan",
            Model = "fake/fake-model",
            SystemPrompt = "audit",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Auditor",
            Initials = "AU",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.Audit,
            Title = "Audit: Code — test",
            Description = "Read-only audit prompt.",
            AcceptanceCriteria = AuditTaskContract.AcceptanceCriteria,
            Status = WorkItemStatus.Ready,
            Priority = 1,
            Attempts = 0,
            AgentAttempts = 0,
            MaxAttempts = 3,
            CreatedAt = now,
            AvailableAt = now
        };
        db.Projects.Add(project);
        db.Roles.Add(role);
        db.Agents.Add(agent);
        db.TaskItems.Add(task);
        db.ProjectAudits.Add(new ProjectAudit
        {
            Project = project,
            AuditTask = task,
            Title = task.Title,
            Scope = AuditScope.Code,
            Mode = mode,
            Status = ProjectAuditStatus.Queued,
            AutoThreshold = threshold,
            AutoMaxTasks = maxTasks,
            CreatedBy = "account:test",
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        return new SeededAudit(project, task);
    }

    private async Task<StoredRun> LoadRunAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        var eventTypes = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .Select(row => row.Type)
            .ToListAsync();
        return new StoredRun(run, eventTypes);
    }

    private sealed record SeededAudit(Project Project, TaskItem Task)
    {
        public Guid TaskId => Task.Id;
    }

    private sealed record StoredRun(Run Run, IReadOnlyList<string> Events);

    /// <summary>Fails the first OpenCode call after session creation as an infrastructure outage.</summary>
    private sealed class UnavailableSetAgentRunApi(IOpenCodeRunApi inner) : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(directory, title, sessionKind, cancellationToken);

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new OpenCodeUnavailableException("The OpenCode lane is unavailable.");

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(sessionId, text, cancellationToken);

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            inner.WaitAsync(sessionId, deadline, cancellationToken);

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
}
