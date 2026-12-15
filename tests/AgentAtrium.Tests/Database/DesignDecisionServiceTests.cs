using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// D4: approving a variant writes one decision, moves the design task to Done without a merge and
/// creates exactly one implementation task from the approved component. A duplicate approval is a
/// no-op, the implementation starts from the design commit as a sibling of the design task, and the
/// retained design branch is released only after the implementation is terminal.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class DesignDecisionServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "design-decision-worker";

    [Fact]
    public async Task DS04_ApprovalCreatesOneImplementationTaskAndADuplicateIsANoOp()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var events = new RunEventStore(Database.CreateFactory(), TimeProvider.System);
        var service = NewService(events);

        var approved = await service.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            note: "Ship the compact direction.",
            actorAccountId: scenario.Actor);

        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(DesignStudyStatus.Approved, approved.Study!.Status);
        Assert.NotNull(approved.ImplementationTaskId);
        Assert.Equal(scenario.VariantHash, approved.Study.SelectedVariantHash);

        var implementationTaskId = approved.ImplementationTaskId!.Value;

        await using (var db = Database.CreateDbContext())
        {
            var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyId);
            Assert.Equal(DesignStudyStatus.Approved, study.Status);
            Assert.Equal(implementationTaskId, study.ImplementationTaskId);
            Assert.Equal(scenario.DesignBranch, study.BranchName);
            Assert.Equal(scenario.DesignCommit, study.BaseCommit);
            Assert.True(study.BranchRetained);

            var designTask = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            Assert.Equal(WorkItemStatus.Done, designTask.Status);
            Assert.NotNull(designTask.CompletedAt);

            var implementation = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == implementationTaskId);
            Assert.Equal(TaskKind.Implementation, implementation.Kind);
            Assert.Equal(scenario.ProgrammerRoleId, implementation.RoleId);
            Assert.Equal(scenario.StudyId, implementation.SourceDesignStudyId);
            Assert.Equal(scenario.DesignCommit, implementation.BaseCommit);
            Assert.Equal(scenario.DesignBranch, implementation.BaseBranch);
            Assert.Equal(WorkItemStatus.Ready, implementation.Status);
            Assert.StartsWith("Implement approved design:", implementation.Title, StringComparison.Ordinal);
            Assert.Contains("Compact rail", implementation.Description, StringComparison.Ordinal);
            Assert.Contains(scenario.VariantHash, implementation.Description, StringComparison.Ordinal);
            Assert.Contains("Components/DesignLab", implementation.AcceptanceCriteria, StringComparison.Ordinal);

            var decision = Assert.Single(await db.DesignDecisions.AsNoTracking()
                .Where(row => row.StudyId == scenario.StudyId)
                .ToListAsync());
            Assert.Equal(DesignDecisionKind.Approve, decision.Decision);
            Assert.Equal(scenario.VariantId, decision.VariantId);
            Assert.Equal(1, decision.Round);
            Assert.Equal(scenario.VariantHash, decision.VariantHash);
            Assert.Equal(scenario.Actor, decision.ActorAccountId);
            Assert.Equal("Ship the compact direction.", decision.Note);
            Assert.Equal(1, await db.TaskItems.CountAsync(row => row.SourceDesignStudyId == scenario.StudyId));
        }

        // The design branch is retained for the implementation; it was never merged and its
        // worktree is pruned after the handoff.
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.DesignBranch}").Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, scenario.DesignFilePath)));
        Assert.False(Directory.Exists(scenario.DesignWorktreePath));

        var eventTypes = await LoadEventTypesAsync(scenario.DesignRunId);
        Assert.Contains(DesignDecisionService.ApprovedEventType, eventTypes);
        Assert.Contains(DesignDecisionService.ImplementationCreatedEventType, eventTypes);

        // A duplicate approval returns the same task and writes nothing new.
        var duplicate = await service.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            note: "Again.",
            actorAccountId: scenario.Actor);
        Assert.True(duplicate.Succeeded, duplicate.Message);
        Assert.Equal(implementationTaskId, duplicate.ImplementationTaskId);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(1, await db.DesignDecisions.CountAsync(row => row.StudyId == scenario.StudyId));
            Assert.Equal(1, await db.TaskItems.CountAsync(row => row.SourceDesignStudyId == scenario.StudyId));
            Assert.Equal(
                WorkItemStatus.Done,
                (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyTaskId)).Status);
        }
    }

    [Fact]
    public async Task ConcurrentApprovals_CreateOneImplementationTaskAndOneDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var first = NewService(events: null, worktrees: null);
        var second = NewService(events: null, worktrees: null);

        var results = await Task.WhenAll(
            first.ApproveVariantAsync(
                scenario.ProjectId,
                scenario.StudyId,
                scenario.VariantId,
                actorAccountId: scenario.Actor),
            second.ApproveVariantAsync(
                scenario.ProjectId,
                scenario.StudyId,
                scenario.VariantId,
                actorAccountId: scenario.Actor));

        Assert.All(results, result => Assert.True(result.Succeeded, result.Message));
        var implementationTaskId = Assert.Single(
            results.Select(result => result.ImplementationTaskId).Distinct());

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.TaskItems.CountAsync(row => row.SourceDesignStudyId == scenario.StudyId));
        Assert.Equal(1, await db.DesignDecisions.CountAsync(row => row.StudyId == scenario.StudyId));
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyId);
        Assert.Equal(DesignStudyStatus.Approved, study.Status);
        Assert.Equal(implementationTaskId, study.ImplementationTaskId);
    }

    [Fact]
    public async Task ConcurrentApproveAndReject_LeaveOneConsistentDecision()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var approver = NewService(events: null, worktrees: null);
        var rejecter = NewService(events: null, worktrees: null);

        var approve = approver.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            actorAccountId: scenario.Actor);
        var reject = rejecter.RejectAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            "Not the direction.",
            scenario.Actor);

        var results = await Task.WhenAll(approve, reject);
        Assert.Equal(1, results.Count(result => result.Succeeded));

        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyId);
        var decision = Assert.Single(await db.DesignDecisions.AsNoTracking()
            .Where(row => row.StudyId == scenario.StudyId)
            .ToListAsync());
        Assert.Equal(
            study.Status == DesignStudyStatus.Approved ? DesignDecisionKind.Approve : DesignDecisionKind.Reject,
            decision.Decision);
        Assert.Equal(study.ImplementationTaskId is not null, decision.Decision == DesignDecisionKind.Approve);
    }

    [Fact]
    public async Task DS04_ApprovalWakesTheSupervisorForTheNewImplementationTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var signal = new SupervisorSignal(TimeProvider.System);
        var supervisorEvents = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var changed = 0;
        supervisorEvents.Changed += () => Interlocked.Increment(ref changed);
        var service = NewService(events: null, worktrees: null, signal: signal, supervisorEvents: supervisorEvents);

        var approved = await service.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            actorAccountId: scenario.Actor);

        Assert.True(approved.Succeeded, approved.Message);
        Assert.True(
            await signal.WaitAsync(TimeSpan.FromSeconds(1)),
            "Approving a variant creates a Ready implementation task and must wake the supervisor.");
        Assert.True(Volatile.Read(ref changed) > 0, "The board must be notified after the approval.");
    }

    [Fact]
    public async Task DS06_ImplementationStartsFromTheDesignCommitAsASiblingOfTheDesignTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: true);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var service = NewService(events: null, worktrees);

        var approved = await service.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            actorAccountId: scenario.Actor);
        Assert.True(approved.Succeeded, approved.Message);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == scenario.ProjectId);
        var implementation = await db.TaskItems.AsNoTracking()
            .SingleAsync(row => row.Id == approved.ImplementationTaskId);

        Assert.Equal(scenario.ParentTaskId, implementation.ParentTaskId);
        Assert.NotEqual(scenario.StudyTaskId, implementation.ParentTaskId);
        Assert.Equal(scenario.DesignCommit, implementation.BaseCommit);

        var ensured = await worktrees.EnsureWithResultAsync(project, implementation);
        Assert.Equal(WorktreeEnsureKind.Created, ensured.Kind);
        Assert.Equal(scenario.DesignCommit, await worktrees.ResolveHeadAsync(ensured.Handle));
        Assert.True(
            File.Exists(Path.Combine(ensured.Handle.Path, scenario.DesignFilePath)),
            "The implementation worktree starts from the design commit and therefore contains the approved component.");
        Assert.Equal($"atrium/{implementation.Id:N}", ensured.Handle.Branch);
    }

    [Fact]
    public async Task BranchRetention_IsReleasedOnlyAfterTheImplementationIsTerminal()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var service = NewService(events: null, worktrees);

        var approved = await service.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            actorAccountId: scenario.Actor);
        Assert.True(approved.Succeeded, approved.Message);

        var cleanup = new DesignBranchCleanupService(
            Database.CreateFactory(),
            worktrees,
            Options.Create(new DesignStudioOptions { BranchRetentionDays = 30 }),
            TimeProvider.System,
            NullLogger<DesignBranchCleanupService>.Instance);

        // The implementation is still Ready, so the branch stays.
        Assert.Equal(0, await cleanup.CleanupAsync());
        Assert.True(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.DesignBranch}").Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var implementation = await db.TaskItems.SingleAsync(row => row.Id == approved.ImplementationTaskId);
            implementation.Status = WorkItemStatus.Done;
            implementation.CompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await cleanup.CleanupAsync());
        Assert.False(
            repo.RunGit("show-ref", "--verify", "--quiet", $"refs/heads/{scenario.DesignBranch}").Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyId);
            Assert.False(study.BranchRetained);
        }
    }

    [Fact]
    public async Task Reject_ClosesTheStudyWithoutAnImplementationTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await SeedReviewStudyAsync(repo, withParent: false);
        var service = NewService(events: null, worktrees: null);

        var rejected = await service.RejectAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            "Not the direction.",
            scenario.Actor);

        Assert.True(rejected.Succeeded, rejected.Message);
        Assert.Equal(DesignStudyStatus.Rejected, rejected.Study!.Status);
        Assert.Null(rejected.ImplementationTaskId);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.TaskItems.CountAsync(row => row.SourceDesignStudyId == scenario.StudyId));
        Assert.Equal(
            WorkItemStatus.Cancelled,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.StudyTaskId)).Status);
        var decision = Assert.Single(await db.DesignDecisions.AsNoTracking()
            .Where(row => row.StudyId == scenario.StudyId)
            .ToListAsync());
        Assert.Equal(DesignDecisionKind.Reject, decision.Decision);
    }

    private DesignDecisionService NewService(
        RunEventStore? events,
        IWorktreeService? worktrees = null,
        SupervisorSignal? signal = null,
        SupervisorEvents? supervisorEvents = null) =>
        new(
            // Production uses EnableRetryOnFailure; the approval must run through the execution
            // strategy, not open a bare transaction.
            Database.CreateRetryingFactory(),
            TimeProvider.System,
            worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            events,
            access: null,
            logger: null,
            signal: signal,
            supervisorEvents: supervisorEvents);

    private async Task<IReadOnlyList<string>> LoadEventTypesAsync(Guid runId)
    {
        await using var db = Database.CreateDbContext();
        return await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .Select(row => row.Type)
            .ToListAsync();
    }

    private async Task<DesignApprovalScenario> SeedReviewStudyAsync(
        ToyRepoFixture repo,
        bool withParent)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-decision-" + suffix,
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
            PermissionsJson = "{}"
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
        var actorAccount = new Account
        {
            DisplayName = "Ada Admin",
            Email = "ada+" + suffix + "@example.test",
            NormalizedEmail = ("ada+" + suffix + "@example.test").ToUpperInvariant(),
            PasswordHash = "test",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = AccountRole.Admin,
            CreatedAt = now
        };

        TaskItem? parent = null;
        if (withParent)
        {
            parent = new TaskItem
            {
                Project = project,
                Role = programmer,
                Title = "Parent goal",
                Description = "The goal that owns both tasks.",
                AcceptanceCriteria = "Both children are complete.",
                Status = WorkItemStatus.Ready,
                Priority = 2,
                CreatedAt = now,
                AvailableAt = now
            };
        }

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, designer, programmer, designerAgent, programmerAgent, actorAccount);
            if (parent is not null)
            {
                db.Add(parent);
            }

            await db.SaveChangesAsync();
        }

        var designs = new DesignService(Database.CreateFactory(), TimeProvider.System);
        var created = await designs.CreateAsync(project.Id, new DesignCreateInput
        {
            Title = "Compact board study",
            Brief = "A denser board built from the real components.",
            AcceptanceCriteria = "Three variants are rendered for a human decision.",
            Priority = 2
        }, actorAccountId: actorAccount.Id);
        Assert.True(created.Succeeded, created.Message);

        var study = created.Study!;
        var approvedBrief = await designs.ApproveBriefAsync(project.Id, study.Id, actorAccount.Id);
        Assert.True(approvedBrief.Succeeded, approvedBrief.Message);

        if (parent is not null)
        {
            await using var db = Database.CreateDbContext();
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.ParentTaskId = parent.Id;
            await db.SaveChangesAsync();
        }

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            var ensured = await worktrees.EnsureWithResultAsync(project, task);
            var designFile = "src/AgentAtrium.Web/Components/DesignLab/StudyX/VariantA.razor";
            var designTarget = Path.Combine(ensured.Handle.Path, designFile);
            Directory.CreateDirectory(Path.GetDirectoryName(designTarget)!);
            await File.WriteAllTextAsync(
                designTarget,
                "<section class=\"rounded-xl border p-4\"><h1>Compact rail</h1></section>\n");
            await File.WriteAllTextAsync(
                Path.Combine(
                    Path.GetDirectoryName(designTarget)!,
                    DesignStudioLayout.ManifestFileName),
                $$"""{"study":"{{DesignStudioLayout.StudyFolderSegment(study.Id)}}","kind":"blazor-static","variants":[{"id":"a","name":"Compact rail","rationale":"Keeps the queue visible.","component":"Components/DesignLab/{{Path.GetFileName(Path.GetDirectoryName(designTarget))}}/VariantA.razor"}]}""");

            var commitSha = await worktrees.CommitAllAsync(ensured.Handle, "feat: design variants");
            var diffStat = await worktrees.DiffStatAgainstBaseAsync(ensured.Handle);

            var run = new Run
            {
                TaskId = study.TaskId,
                AgentInstanceId = designerAgent.Id,
                OpenCodeSessionId = "ses_design_" + suffix,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = ensured.Handle.Path,
                BranchName = ensured.Handle.Branch,
                WorkerId = null,
                CommitSha = commitSha,
                DiffStat = diffStat,
                StartedAt = now.AddMinutes(-5),
                EndedAt = now.AddMinutes(-4)
            };

            var artifactRoot = Path.Combine(
                Path.GetTempPath(),
                "agentatrium-design-tests",
                suffix);
            var store = new DesignArtifactStore(
                Options.Create(new DesignStudioOptions { ArtifactRoot = artifactRoot }),
                NullLogger<DesignArtifactStore>.Instance);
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
                    designFile,
                    "<div data-design-variant=\"a\"><p>Compact rail</p></div>",
                    ".variant { color: rgb(17 24 39); }",
                    "<section><h1>Compact rail</h1></section>",
                    []));

            db.Runs.Add(run);
            db.DesignVariants.Add(new DesignVariant
            {
                Id = variantId,
                StudyId = study.Id,
                Round = study.Round,
                Index = 0,
                Name = "Compact rail",
                Rationale = "Keeps the queue visible.",
                ComponentPath = designFile,
                RenderPath = stored.RenderPath,
                CssPath = stored.CssPath,
                ContentHash = stored.ContentHash,
                Status = DesignVariantStatus.Rendered,
                CreatedAt = now
            });

            var trackedStudy = await db.DesignStudies.SingleAsync(row => row.Id == study.Id);
            trackedStudy.Status = DesignStudyStatus.Review;
            trackedStudy.UpdatedAt = now;
            var designTask = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            designTask.Status = WorkItemStatus.Review;
            await db.SaveChangesAsync();

            return new DesignApprovalScenario(
                project.Id,
                study.Id,
                study.TaskId,
                designerAgent.Id,
                run.Id,
                variantId,
                stored.ContentHash,
                ensured.Handle.Branch,
                commitSha,
                ensured.Handle.Path,
                designFile,
                programmer.Id,
                parent?.Id,
                actorAccount.Id);
        }
    }

    private sealed record DesignApprovalScenario(
        Guid ProjectId,
        Guid StudyId,
        Guid StudyTaskId,
        Guid DesignerAgentId,
        Guid DesignRunId,
        Guid VariantId,
        string VariantHash,
        string DesignBranch,
        string DesignCommit,
        string DesignWorktreePath,
        string DesignFilePath,
        Guid ProgrammerRoleId,
        Guid? ParentTaskId,
        Guid Actor);
}
