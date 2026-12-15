using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// DS-19: a visual task moves through a fake Designer run, an approval, a fake Programmer run, the
/// reviewer and the human merge, while the design branch itself is never merged. DS-20 proves a
/// normal implementation task without a design is unchanged.
/// </summary>
[Collection(DatabaseCollectionA.Name)]
public sealed class DesignImplementationHandoffTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "design-handoff-worker";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(180);

    private const string ApproveJson = """
        {
          "verdict": "approve",
          "summary": "The approved direction is integrated and verify passed.",
          "findings": [
            { "file": "verified.marker", "line": 1, "severity": "nit", "message": "The marker is a fixture artifact." }
          ],
          "feedback": "The work is ready for the human merge decision."
        }
        """;

    private const string DesignFile = "src/AgentAtrium.Web/Components/DesignLab/StudyX/VariantA.razor";
    private const string DesignManifest = "src/AgentAtrium.Web/Components/DesignLab/StudyX/manifest.json";

    [Fact]
    public async Task DS19_ApprovedDesignDrivesTheImplementationAndTheDesignBranchIsNeverMerged()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake programmer\n";
        server.DeletedRelativePaths = [DesignFile, DesignManifest];
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake programmer integrated the approved design.";

        var store = CreateArtifactStore();
        var seeded = await SeedDesignReviewAsync(repo, store);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var events = new RunEventStore(Database.CreateFactory(), TimeProvider.System);
        var decisions = new DesignDecisionService(
            Database.CreateFactory(),
            TimeProvider.System,
            worktrees,
            events,
            access: null,
            logger: NullLogger<DesignDecisionService>.Instance);

        var approved = await decisions.ApproveVariantAsync(
            seeded.Project.Id,
            seeded.Study.Id,
            seeded.VariantId,
            note: "Implement the compact direction.",
            actorAccountId: seeded.Actor);
        Assert.True(approved.Succeeded, approved.Message);

        var implementation = await LoadTaskAsync(approved.ImplementationTaskId!.Value);
        Assert.Equal(TaskKind.Implementation, implementation.Kind);
        Assert.Equal(seeded.ProgrammerRole.Id, implementation.RoleId);
        Assert.Equal(seeded.DesignCommit, implementation.BaseCommit);
        Assert.Equal(seeded.DesignBranch, implementation.BaseBranch);

        var claim = await ClaimAsync(implementation, seeded.ProgrammerAgent.Id);
        var handoff = new DesignHandoffService(
            Database.CreateFactory(),
            store,
            NullLogger<DesignHandoffService>.Instance);
        var executor = CreateExecutor(server, handoff);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.AsNoTracking()
                .SingleAsync(row => row.TaskId == implementation.Id && row.Status == RunStatus.Succeeded);
            Assert.NotNull(run.CommitSha);
            Assert.NotEqual(seeded.DesignCommit, run.CommitSha);
            Assert.Equal($"atrium/{implementation.Id:N}", run.BranchName);

            // The builder prompt contains the approved variant and the reference copy contract.
            Assert.Contains("Approved design contract", run.PromptText, StringComparison.Ordinal);
            Assert.Contains("Compact rail", run.PromptText, StringComparison.Ordinal);
            Assert.Contains(seeded.VariantHash, run.PromptText, StringComparison.Ordinal);
            Assert.Contains(ApprovedDesignLayout.Directory, run.PromptText, StringComparison.Ordinal);

            // The executor materialized the reference copy in the implementation worktree.
            var approvedPath = ApprovedDesignLayout.PathUnder(run.WorktreePath!);
            Assert.True(Directory.Exists(approvedPath), "The approved reference folder was materialized.");
            Assert.True(File.Exists(Path.Combine(approvedPath, "index.html")));
            Assert.True(File.Exists(Path.Combine(approvedPath, "app.css")));
            Assert.True(File.Exists(Path.Combine(approvedPath, "manifest.json")));
            Assert.Contains(
                seeded.VariantHash,
                await File.ReadAllTextAsync(Path.Combine(approvedPath, "content-hash.txt")),
                StringComparison.Ordinal);
            Assert.Contains(
                seeded.VariantHash,
                await File.ReadAllTextAsync(Path.Combine(approvedPath, "manifest.json")),
                StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(approvedPath, "component")));

            // The programmer removed the Design Lab file before the review.
            Assert.False(File.Exists(Path.Combine(run.WorktreePath!, DesignFile)));
            Assert.Equal(WorkItemStatus.Review, (await db.TaskItems.AsNoTracking()
                .SingleAsync(row => row.Id == implementation.Id)).Status);
        }

        // The reviewer receives the same contract and approves the integrated implementation.
        var review = CreateReviewGate(server, worktrees, events, handoff);
        var runRow = await LoadSingleRunAsync(implementation.Id);
        var implementationHandle = new WorktreeHandle(
            runRow.WorktreePath!,
            runRow.BranchName!,
            ToyRepoFixture.BaseBranch,
            null);
        var stillContainsDesignLab = await worktrees.HeadContainsPathAsync(
            implementationHandle,
            DesignStudioLayout.DesignLabRoot);
        Assert.False(
            stillContainsDesignLab,
            "The committed tree still contains Design Lab files. ls-tree: " +
            repo.RunGit("ls-tree", "-r", "--name-only", "HEAD", "--", DesignStudioLayout.DesignLabRoot).StandardOutput);
        var verdict = await review.ReviewAsync(RunOutcome.FromRun(runRow), implementation.Id, timeout.Token);
        Assert.True(
            verdict.Outcome == ReviewGateOutcome.Approved,
            $"Reviewer outcome was {verdict.Outcome}; code={verdict.ErrorCode}; error={verdict.Error}; summary={verdict.Summary}; findings={string.Join(" | ", verdict.Verdict?.Findings.Select(f => f.Message) ?? [])}");

        var reviewerSession = Assert.Single(server.Sessions, session =>
            session.Prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true);
        Assert.Contains("Approved design contract", reviewerSession.Prompt, StringComparison.Ordinal);
        Assert.Contains("Compact rail", reviewerSession.Prompt, StringComparison.Ordinal);
        Assert.Contains("Components/DesignLab/", reviewerSession.Prompt, StringComparison.Ordinal);

        // The human merge lands the implementation branch, never the design branch.
        var reviews = ReviewScenarioFactory.CreateService(
            Database,
            TimeProvider.System,
            worktrees);
        var decision = await reviews.DecideAsync(
            runRow.Id,
            ReviewDecisionKind.Approve,
            ReviewService.HumanActor);
        Assert.True(decision.Succeeded, decision.Message);
        Assert.True(decision.Review!.Decision!.Merged);

        await using (var db = Database.CreateDbContext())
        {
            var payloadJson = await db.Approvals
                .Where(row => row.RunId == runRow.Id && row.Kind == ReviewSchema.DecisionKind)
                .Select(row => row.PayloadJson)
                .SingleAsync();
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(payloadJson);
            Assert.NotNull(payload);
            Assert.Equal($"atrium/{implementation.Id:N}", payload!.BranchName);
            Assert.NotEqual(seeded.DesignBranch, payload.BranchName);
        }

        Assert.Equal(WorkItemStatus.Done, (await LoadTaskAsync(implementation.Id)).Status);
        Assert.False(File.Exists(Path.Combine(repo.Path, DesignFile)));
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{seeded.DesignBranch}").Succeeded,
            "The design branch is retained, not merged or deleted by the implementation merge.");
    }

    [Fact]
    public async Task DS19_ReviewerRejectsAnImplementationThatKeepsDesignLabFiles()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake programmer\n";
        server.ReplySelector = prompt =>
            prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true
                ? ApproveJson
                : "Fake programmer completed the task without removing the Design Lab wrapper.";

        var store = CreateArtifactStore();
        var seeded = await SeedDesignReviewAsync(repo, store);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var events = new RunEventStore(Database.CreateFactory(), TimeProvider.System);
        var decisions = new DesignDecisionService(
            Database.CreateFactory(),
            TimeProvider.System,
            worktrees,
            events,
            access: null,
            logger: NullLogger<DesignDecisionService>.Instance);
        var approved = await decisions.ApproveVariantAsync(
            seeded.Project.Id,
            seeded.Study.Id,
            seeded.VariantId,
            actorAccountId: seeded.Actor);
        Assert.True(approved.Succeeded, approved.Message);

        var implementation = await LoadTaskAsync(approved.ImplementationTaskId!.Value);
        var claim = await ClaimAsync(implementation, seeded.ProgrammerAgent.Id);
        var handoff = new DesignHandoffService(
            Database.CreateFactory(),
            store,
            NullLogger<DesignHandoffService>.Instance);
        var executor = CreateExecutor(server, handoff);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var builderOutcome = await executor.ExecuteAsync(claim, timeout.Token);
        Assert.True(builderOutcome.Succeeded, builderOutcome.Feedback);

        var run = await LoadSingleRunAsync(implementation.Id);
        var review = CreateReviewGate(server, worktrees, events, handoff);
        var verdict = await review.ReviewAsync(RunOutcome.FromRun(run), implementation.Id, timeout.Token);

        Assert.Equal(ReviewGateOutcome.Rejected, verdict.Outcome);
        Assert.Contains("Design Lab", verdict.Summary, StringComparison.Ordinal);
        Assert.Contains(
            verdict.Verdict!.Findings,
            finding => finding.Severity == ReviewFindingSeverity.Blocker
                && finding.File.Contains("DesignLab", StringComparison.Ordinal));

        // The deterministic contract check rejected before a reviewer session was created.
        Assert.DoesNotContain(
            server.Sessions,
            session => session.Prompt?.Contains("You are the Reviewer", StringComparison.Ordinal) == true);

        await using var db = Database.CreateDbContext();
        var approval = await db.Approvals.AsNoTracking()
            .SingleAsync(row => row.RunId == run.Id && row.Kind == ReviewSchema.ReviewKind);
        Assert.Equal(ApprovalStatus.Rejected, approval.Status);
    }

    [Fact]
    public async Task DS20_ANormalImplementationTaskHasNoDesignContractAndNoReferenceCopy()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified by the fake programmer\n";

        var store = CreateArtifactStore();
        var seeded = await SeedNormalTaskAsync(repo);
        var handoff = new DesignHandoffService(
            Database.CreateFactory(),
            store,
            NullLogger<DesignHandoffService>.Instance);
        var executor = CreateExecutor(server, handoff);

        var claim = await ClaimAsync(seeded.Task, seeded.ProgrammerAgent.Id);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var outcome = await executor.ExecuteAsync(claim, timeout.Token);

        Assert.True(outcome.Succeeded, outcome.Feedback);

        await using var db = Database.CreateDbContext();
        var run = await db.Runs.AsNoTracking()
            .SingleAsync(row => row.TaskId == seeded.Task.Id && row.Status == RunStatus.Succeeded);
        Assert.Equal($"atrium/{seeded.Task.Id:N}", run.BranchName);
        Assert.DoesNotContain("Approved design contract", run.PromptText, StringComparison.Ordinal);
        Assert.False(
            Directory.Exists(ApprovedDesignLayout.PathUnder(run.WorktreePath!)),
            "A normal task never receives the approved-design reference folder.");

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Review, task.Status);
        Assert.Equal(TaskKind.Implementation, task.Kind);
        Assert.Null(task.SourceDesignStudyId);
        Assert.Null(task.BaseBranch);
        Assert.Null(task.BaseCommit);
        Assert.Equal(0, await db.DesignStudies.CountAsync());
        Assert.Equal(0, await db.DesignDecisions.CountAsync());
    }

    private RunExecutor CreateExecutor(
        FakeOpenCodeServer server,
        IDesignHandoffService handoff)
    {
        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        return new RunExecutor(
            factory,
            new DapperTaskQueue(factory),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            new ProcessCommandRunner(),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(Settings()),
            time,
            NullLogger<RunExecutor>.Instance,
            language: null,
            knowledge: null,
            budgets: null,
            designRuns: null,
            designHandoff: handoff);
    }

    private ReviewGate CreateReviewGate(
        FakeOpenCodeServer server,
        IWorktreeService worktrees,
        IRunEventSink events,
        IDesignHandoffService handoff)
    {
        var factory = Database.CreateFactory();
        return new ReviewGate(
            factory,
            new OpenCodeRunApi(server.CreateClient(), NullLogger<OpenCodeRunApi>.Instance),
            worktrees,
            events,
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(Settings()),
            TimeProvider.System,
            NullLogger<ReviewGate>.Instance,
            language: null,
            knowledge: null,
            designHandoff: handoff);
    }

    private static DesignArtifactStore CreateArtifactStore() =>
        new(
            Options.Create(new DesignStudioOptions
            {
                ArtifactRoot = Path.Combine(
                    Path.GetTempPath(),
                    "agentatrium-design-handoff",
                    Guid.NewGuid().ToString("N"))
            }),
            NullLogger<DesignArtifactStore>.Instance);

    private async Task<HandoffScenario> SeedDesignReviewAsync(
        ToyRepoFixture repo,
        IDesignArtifactStore store)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-handoff-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var designer = new Role
        {
            Name = "Designer",
            AgentName = "designer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Implement.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };
        var reviewer = new Role
        {
            Name = "Reviewer",
            AgentName = "reviewer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Review read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };
        var designerAgent = new AgentInstance
        {
            Project = project,
            Role = designer,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var programmerAgent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 1
        };
        var reviewerAgent = new AgentInstance
        {
            Project = project,
            Role = reviewer,
            DisplayName = "Rhea",
            Initials = "RH",
            Color = "#38bdf8",
            DeskIndex = 2
        };
        var actor = new Account
        {
            DisplayName = "Ada Admin",
            Email = "ada+" + suffix + "@example.test",
            NormalizedEmail = ("ada+" + suffix + "@example.test").ToUpperInvariant(),
            PasswordHash = "test",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = AccountRole.Admin,
            CreatedAt = now
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, designer, programmer, reviewer, designerAgent, programmerAgent, reviewerAgent, actor);
            await db.SaveChangesAsync();
        }

        var designs = new DesignService(Database.CreateFactory(), TimeProvider.System);
        var created = await designs.CreateAsync(project.Id, new DesignCreateInput
        {
            Title = "Compact board study",
            Brief = "A denser board built from the real components.",
            AcceptanceCriteria = "Three variants are rendered for a human decision.",
            Priority = 2
        }, actorAccountId: actor.Id);
        Assert.True(created.Succeeded, created.Message);
        var study = created.Study!;
        var brief = await designs.ApproveBriefAsync(project.Id, study.Id, actor.Id);
        Assert.True(brief.Succeeded, brief.Message);

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        await using (var db = Database.CreateDbContext())
        {
            var designTask = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            var ensured = await worktrees.EnsureWithResultAsync(project, designTask);
            var designTarget = Path.Combine(ensured.Handle.Path, DesignFile);
            Directory.CreateDirectory(Path.GetDirectoryName(designTarget)!);
            await File.WriteAllTextAsync(
                designTarget,
                "<section class=\"rounded-xl border p-4\"><h1>Compact rail</h1></section>\n");
            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(designTarget)!, DesignStudioLayout.ManifestFileName),
                $$"""{"study":"{{DesignStudioLayout.StudyFolderSegment(study.Id)}}","kind":"blazor-static","variants":[{"id":"a","name":"Compact rail","rationale":"Keeps the queue visible.","component":"Components/DesignLab/StudyX/VariantA.razor"}]}""");

            var commit = await worktrees.CommitAllAsync(ensured.Handle, "feat: design variants");
            var diffStat = await worktrees.DiffStatAgainstBaseAsync(ensured.Handle);
            var designRun = new Run
            {
                TaskId = study.TaskId,
                AgentInstanceId = designerAgent.Id,
                OpenCodeSessionId = "ses_design_" + suffix,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = ensured.Handle.Path,
                BranchName = ensured.Handle.Branch,
                CommitSha = commit,
                DiffStat = diffStat,
                StartedAt = now.AddMinutes(-5),
                EndedAt = now.AddMinutes(-4)
            };

            var variantId = Guid.NewGuid();
            var stored = await store.SaveAsync(
                project.Id,
                study.Id,
                study.Round,
                variantId,
                new DesignRenderedVariant(
                    "a",
                    "Compact rail",
                    "Keeps the queue visible.",
                    DesignFile,
                    "<div data-design-variant=\"a\"><p>Compact rail</p></div>",
                    ".variant { color: rgb(17 24 39); }",
                    "<section><h1>Compact rail</h1></section>",
                    []));

            db.Runs.Add(designRun);
            db.DesignVariants.Add(new DesignVariant
            {
                Id = variantId,
                StudyId = study.Id,
                Round = study.Round,
                Index = 0,
                Name = "Compact rail",
                Rationale = "Keeps the queue visible.",
                ComponentPath = DesignFile,
                RenderPath = stored.RenderPath,
                CssPath = stored.CssPath,
                ContentHash = stored.ContentHash,
                Status = DesignVariantStatus.Rendered,
                CreatedAt = now
            });

            var tracked = await db.DesignStudies.SingleAsync(row => row.Id == study.Id);
            tracked.Status = DesignStudyStatus.Review;
            tracked.UpdatedAt = now;
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.Status = WorkItemStatus.Review;
            await db.SaveChangesAsync();

            return new HandoffScenario(
                project,
                study,
                variantId,
                stored.ContentHash,
                ensured.Handle.Branch,
                commit,
                programmer,
                programmerAgent,
                actor.Id);
        }
    }

    private async Task<NormalScenario> SeedNormalTaskAsync(ToyRepoFixture repo)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "normal-implementation-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Implement.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };
        var programmerAgent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = programmer,
            Kind = TaskKind.Implementation,
            Title = "Normal implementation",
            Description = "No visual change.",
            AcceptanceCriteria = "The normal task is verified and reviewed.",
            Status = WorkItemStatus.Ready,
            Priority = 2,
            CreatedAt = now,
            AvailableAt = now
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, programmer, programmerAgent, task);
            await db.SaveChangesAsync();
        }

        return new NormalScenario(project, task, programmerAgent);
    }

    private async Task<TaskClaim> ClaimAsync(TaskItem task, Guid agentId)
    {
        var now = TimeProvider.System.GetUtcNow();
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.TaskItems.SingleAsync(candidate => candidate.Id == task.Id);
            row.Status = WorkItemStatus.Running;
            row.Attempts = 1;
            row.AgentAttempts = 1;
            row.StartedAt = now;
            row.LeaseOwner = WorkerId;
            row.LeaseUntil = now.AddMinutes(10);
            row.ClaimedAgentId = agentId;
            await db.SaveChangesAsync();
        }

        var claimed = await LoadTaskAsync(task.Id);
        return new TaskClaim(claimed, 1, WorkerId, now.AddMinutes(10));
    }

    private async Task<TaskItem> LoadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
    }

    private async Task<Run> LoadSingleRunAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Runs.AsNoTracking()
            .SingleAsync(row => row.TaskId == taskId && row.Status == RunStatus.Succeeded);
    }

    private static SupervisorOptions Settings() => new()
    {
        WorkerId = WorkerId,
        PollIntervalSeconds = 1,
        LeaseSeconds = 300,
        RunTimeoutSeconds = 60,
        VerifyTimeoutSeconds = 60,
        MaxLoopHours = 1,
        RetryBackoffSeconds = 0,
        MaxConsecutiveFailures = 3,
        RequireNonEmptyDiff = true,
        AutoCompleteReview = false,
        ReviewerRoleName = "Reviewer"
    };

    private sealed record HandoffScenario(
        Project Project,
        DesignStudyView Study,
        Guid VariantId,
        string VariantHash,
        string DesignBranch,
        string DesignCommit,
        Role ProgrammerRole,
        AgentInstance ProgrammerAgent,
        Guid Actor);

    private sealed record NormalScenario(
        Project Project,
        TaskItem Task,
        AgentInstance ProgrammerAgent);
}
