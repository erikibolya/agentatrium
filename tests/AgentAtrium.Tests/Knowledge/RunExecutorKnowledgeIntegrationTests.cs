using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Knowledge;

/// <summary>
/// Proves the executor itself loads the knowledge context into the persisted builder prompt and
/// records citations for the run. It runs the real executor, worktree, verify command and fake
/// OpenCode server against the migrated database, so a regression that stops wiring knowledge into
/// the run fails here even if the renderer unit path still passes.
/// </summary>
[Collection(DatabaseCollectionA.Name)]
public sealed class RunExecutorKnowledgeIntegrationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task Execute_BuilderPromptCarriesApprovedKnowledgeAndPersistsCitations()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedRunAsync(repo);
        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            knowledge,
            seeded.ProjectId,
            KnowledgeScope.Role,
            seeded.RoleId,
            "Executor role guideline",
            "The executor must carry the approved role guideline.");
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            knowledge,
            seeded.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Executor project knowledge",
            "The executor must carry the approved project knowledge.");

        using var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var executor = CreateExecutor(client, knowledge);
        var claim = await ClaimAsync(seeded.ProjectId);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunId);
            Assert.Contains("Executor role guideline", run.PromptText, StringComparison.Ordinal);
            Assert.Contains("The executor must carry the approved role guideline.", run.PromptText, StringComparison.Ordinal);
            Assert.Contains("Executor project knowledge", run.PromptText, StringComparison.Ordinal);
            Assert.Contains(KnowledgeCaps.Guard, run.PromptText, StringComparison.Ordinal);

            var citations = await db.KnowledgeCitations
                .AsNoTracking()
                .Where(citation => citation.RunId == outcome.RunId)
                .OrderBy(citation => citation.Title)
                .ToListAsync();
            Assert.Equal(2, citations.Count);
            Assert.Contains(citations, citation => citation.Scope == KnowledgeScope.Role &&
                citation.Title == "Executor role guideline");
            Assert.Contains(citations, citation => citation.Scope == KnowledgeScope.Project &&
                citation.Title == "Executor project knowledge");
            Assert.All(citations, citation => Assert.Equal(seeded.ProjectId, citation.ProjectId));
        }
    }

    [Fact]
    public async Task ReviewGate_PromptCarriesProjectKnowledgeAndReviewerRoleGuideline()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedRunAsync(repo);

        // The reviewer role is resolved by name from the project (default "Reviewer").
        Guid reviewerRoleId;
        await using (var db = Database.CreateDbContext())
        {
            var reviewer = new Role
            {
                Name = "Reviewer",
                AgentName = "review",
                Model = "fake/fake-model",
                SystemPrompt = "Review the change.",
                PermissionsJson = "{}"
            };
            db.Roles.Add(reviewer);
            await db.SaveChangesAsync();
            reviewerRoleId = reviewer.Id;
        }

        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            knowledge,
            seeded.ProjectId,
            KnowledgeScope.Role,
            reviewerRoleId,
            "Reviewer role guideline",
            "The reviewer must check the named acceptance criterion.");
        await KnowledgeTestSupport.ProposeAndApproveAsync(
            knowledge,
            seeded.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Reviewer project knowledge",
            "The reviewer must read the deployment runbook.");

        using var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var executor = CreateExecutor(client, knowledge);
        var claim = await ClaimAsync(seeded.ProjectId);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);
        Assert.True(outcome.Succeeded, outcome.Feedback);

        Run run;
        await using (var db = Database.CreateDbContext())
        {
            run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunId);
        }

        server.AssistantReply = """
            {"verdict":"approve","summary":"The change meets the criteria.","findings":[],"feedback":""}
            """;

        var gate = new ReviewGate(
            Database.CreateFactory(),
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(Database.CreateFactory()),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "test-worker",
                ReviewerRoleName = "Reviewer",
                ReviewTimeoutSeconds = 30
            }),
            TimeProvider.System,
            NullLogger<ReviewGate>.Instance,
            language: null,
            knowledge: knowledge);

        var review = await gate.ReviewAsync(RunOutcome.FromRun(run), seeded.TaskId, timeout.Token);
        Assert.Equal(ReviewGateOutcome.Approved, review.Outcome);

        var reviewPrompt = server.Requests
            .Where(request => request.Path.EndsWith("/prompt", StringComparison.Ordinal))
            .Select(request => request.Body ?? string.Empty)
            .Last();
        Assert.Contains("Reviewer role guideline", reviewPrompt, StringComparison.Ordinal);
        Assert.Contains("The reviewer must check the named acceptance criterion.", reviewPrompt, StringComparison.Ordinal);
        Assert.Contains("Reviewer project knowledge", reviewPrompt, StringComparison.Ordinal);
        Assert.Contains(KnowledgeCaps.Guard, reviewPrompt, StringComparison.Ordinal);

        await using (var db = Database.CreateDbContext())
        {
            var citations = await db.KnowledgeCitations
                .AsNoTracking()
                .Where(citation => citation.RunId == run.Id)
                .OrderBy(citation => citation.Title)
                .ToListAsync();
            Assert.Contains(citations, citation => citation.Scope == KnowledgeScope.Role &&
                citation.Title == "Reviewer role guideline");
            Assert.Contains(citations, citation => citation.Scope == KnowledgeScope.Project &&
                citation.Title == "Reviewer project knowledge");
        }
    }

    [Fact]
    public async Task ReviewGate_RejectedVerdict_PublishesActiveOrchestratorGuidelines()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake agent\n";

        var seeded = await SeedRunAsync(repo);
        await using (var db = Database.CreateDbContext())
        {
            var programmer = await db.Roles.SingleAsync(role => role.Id == seeded.RoleId);
            programmer.Name = "Programmer";
            db.Roles.Add(new Role
            {
                Name = "Reviewer",
                AgentName = "review",
                Model = "fake/fake-model",
                SystemPrompt = "Review the change.",
                PermissionsJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        var knowledge = KnowledgeTestSupport.CreateService(Database.CreateFactory());
        using var client = server.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var executor = CreateExecutor(client, knowledge);
        var claim = await ClaimAsync(seeded.ProjectId);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);
        Assert.True(outcome.Succeeded, outcome.Feedback);

        Run run;
        await using (var db = Database.CreateDbContext())
        {
            run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunId);
        }

        server.AssistantReply = """
            {
              "verdict": "reject",
              "summary": "The acceptance criterion is not covered.",
              "findings": [
                { "file": "verified.marker", "line": 1, "severity": "blocker", "message": "Missing regression coverage for the deploy gate." }
              ],
              "feedback": "Add the regression test before resubmitting."
            }
            """;

        var gate = new ReviewGate(
            Database.CreateFactory(),
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(Database.CreateFactory()),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "test-worker",
                ReviewerRoleName = "Reviewer",
                ReviewTimeoutSeconds = 30
            }),
            TimeProvider.System,
            NullLogger<ReviewGate>.Instance,
            language: null,
            knowledge: knowledge,
            knowledgeAutoCurator: CreateAutoCurator());

        var review = await gate.ReviewAsync(RunOutcome.FromRun(run), seeded.TaskId, timeout.Token);
        Assert.Equal(ReviewGateOutcome.Rejected, review.Outcome);

        await using (var db = Database.CreateDbContext())
        {
            var active = await db.KnowledgeDocuments
                .Where(document => document.ProjectId == seeded.ProjectId &&
                                   document.Status == KnowledgeStatus.Active)
                .ToListAsync();
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ProjectGuidelines &&
                document.Body.Contains("A review rejected work", StringComparison.Ordinal) &&
                document.Body.Contains("blocker finding at verified.marker:1", StringComparison.Ordinal) &&
                !document.Body.Contains("Add the regression test", StringComparison.Ordinal));
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ProgrammerGuidelines &&
                document.Body.Contains("Address every reviewer finding", StringComparison.Ordinal));
            Assert.Contains(active, document =>
                document.Key == KnowledgeAutoCuratorKeys.ReviewerGuidelines &&
                document.Body.Contains("Review against the acceptance criteria", StringComparison.Ordinal));
            Assert.All(active, document => Assert.Equal(KnowledgeActors.Orchestrator, document.CreatedBy));
            Assert.Equal(0, await db.KnowledgeEntries.CountAsync());
        }

        var autoCuratedPrompt = await knowledge.BuildPromptContextAsync(seeded.ProjectId, seeded.RoleId);
        Assert.Contains("blocker finding at verified.marker:1", autoCuratedPrompt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Add the regression test before resubmitting.", autoCuratedPrompt.Text, StringComparison.Ordinal);
        Assert.Contains(KnowledgeCaps.Guard, autoCuratedPrompt.Text, StringComparison.Ordinal);
    }

    private KnowledgeAutoCurator CreateAutoCurator() =>
        new(
            // The production context uses EnableRetryOnFailure; the review-gate integration must
            // exercise the execution strategy, not only the plain test factory.
            Database.CreateRetryingFactory(),
            TimeProvider.System,
            Options.Create(new KnowledgeAutoCurationOptions
            {
                Enabled = true,
                MaxBodyBytes = 4 * 1024,
                MaxBullets = 12,
                MaxBulletLength = 320,
                MaxFindings = 6,
                MaxDocumentsPerPass = 4
            }),
            Options.Create(new KnowledgeOptions
            {
                ReviewIntervalDays = 30,
                MaxBodyBytes = 64 * 1024,
                CitationExcerptChars = 280
            }),
            NullLogger<KnowledgeAutoCurator>.Instance);

    private async Task<SeededRun> SeedRunAsync(ToyRepoFixture repo)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var role = new Role
        {
            Name = "knowledge-builder-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build the task.",
            PermissionsJson = "{}"
        };
        var project = new Project
        {
            Name = "knowledge-run-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Knowledge Builder",
            Initials = "KB",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Title = "Use the approved knowledge",
            Description = "Write verified.marker so the toy verify command passes.",
            AcceptanceCriteria = "The verify command exits zero and the change is committed.",
            Status = WorkItemStatus.Ready,
            Attempts = 0,
            AgentAttempts = 0,
            MaxAttempts = 3,
            CreatedAt = now,
            AvailableAt = now.AddMinutes(-1)
        };

        await using var db = Database.CreateDbContext();
        db.AddRange(role, project, agent, task);
        await db.SaveChangesAsync();

        return new SeededRun(project.Id, role.Id, task.Id);
    }

    private async Task<TaskClaim> ClaimAsync(Guid projectId)
    {
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(
            projectId,
            "test-worker",
            TimeSpan.FromMinutes(10),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(claim);
        return claim!;
    }

    private RunExecutor CreateExecutor(HttpClient client, KnowledgeService knowledge)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        return new RunExecutor(
            factory,
            new DapperTaskQueue(factory),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                WorkerId = "test-worker",
                PollIntervalSeconds = 1,
                LeaseSeconds = 300,
                RunTimeoutSeconds = 30,
                VerifyTimeoutSeconds = 30,
                MaxLoopHours = 1,
                RetryBackoffSeconds = 0,
                MaxConsecutiveFailures = 3,
                RequireNonEmptyDiff = true
            }),
            time,
            NullLogger<RunExecutor>.Instance,
            language: null,
            knowledge: knowledge);
    }

    private sealed record SeededRun(Guid ProjectId, Guid RoleId, Guid TaskId);

}

