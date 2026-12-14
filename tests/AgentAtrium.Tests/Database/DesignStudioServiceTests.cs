using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The Design Studio D1 gate: a study opens with a Backlog design task, the brief approval is the
/// only path to Ready, revisions stay bounded, and a variant approval is a single idempotent
/// decision. The tests use the real EF service and PostgreSQL queue.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignStudioServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private DesignService NewService() =>
        new(Database.CreateFactory(), TimeProvider.System);

    [Fact]
    public async Task DS01_DesignTaskStaysBacklogAndUnclaimableUntilTheBriefIsApproved()
    {
        var (projectId, actor) = await SeedDesignProjectAsync();
        var service = NewService();

        var created = await service.CreateAsync(projectId, NewInput());

        Assert.True(created.Succeeded, created.Message);
        var study = Assert.IsType<DesignStudyView>(created.Study);
        Assert.Equal(DesignStudyStatus.Draft, study.Status);
        Assert.Equal(1, study.Round);
        Assert.Equal(3, study.MaxRounds);
        Assert.Equal(3, study.VariantCount);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            Assert.Equal(TaskKind.DesignStudy, task.Kind);
            Assert.Equal(WorkItemStatus.Backlog, task.Status);
            Assert.Equal(5, task.MaxAttempts);
            Assert.Equal("Designer", await db.Roles
                .Where(role => role.Id == task.RoleId)
                .Select(role => role.Name)
                .SingleAsync());
        }

        var queue = new DapperTaskQueue(Database.CreateFactory(), TimeProvider.System);
        Assert.Null(await queue.TryClaimAsync(
            projectId,
            "ds01",
            TimeSpan.FromMinutes(1)));

        // The study is the gate, not the task status alone: even a Ready design task is not
        // claimable while its brief is still a Draft.
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.Status = WorkItemStatus.Ready;
            await db.SaveChangesAsync();
        }

        Assert.Null(await queue.TryClaimAsync(
            projectId,
            "ds01-draft",
            TimeSpan.FromMinutes(1)));

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.Status = WorkItemStatus.Backlog;
            await db.SaveChangesAsync();
        }

        var approved = await service.ApproveBriefAsync(projectId, study.Id, actor);

        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(DesignStudyStatus.BriefApproved, approved.Study!.Status);
        Assert.Equal(actor, approved.Study.BriefApprovedBy);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
        }

        var claim = await queue.TryClaimAsync(projectId, "ds01", TimeSpan.FromMinutes(1));
        Assert.NotNull(claim);
        Assert.Equal(study.TaskId, claim!.TaskId);
        Assert.Equal(TaskKind.DesignStudy, claim.Task.Kind);
        Assert.Equal(WorkItemStatus.Running, claim.Task.Status);
    }

    [Fact]
    public async Task DS01_ANormalTaskStillStartsReadyAndKeepsTheImplementationKind()
    {
        var (projectId, _) = await SeedDesignProjectAsync();
        Guid programmerRoleId;
        await using (var db = Database.CreateDbContext())
        {
            programmerRoleId = await db.Roles
                .Where(role => role.Name == "Programmer")
                .Select(role => role.Id)
                .SingleAsync();
        }

        var designs = NewService();
        var tasks = new TaskService(Database.CreateFactory(), TimeProvider.System, designs: designs);

        var normal = await tasks.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Normal implementation",
            Description = "No visual change.",
            AcceptanceCriteria = "The task is Ready.",
            RoleId = programmerRoleId
        });
        var visual = await tasks.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Visual change",
            Description = "A denser board.",
            AcceptanceCriteria = "A human approves a variant.",
            RoleId = programmerRoleId,
            VisualChange = true
        });

        Assert.True(normal.Succeeded, normal.Error);
        Assert.True(visual.Succeeded, visual.Error);

        await using var verify = Database.CreateDbContext();
        var normalRow = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == normal.TaskId);
        var designRow = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == visual.TaskId);

        Assert.Equal(WorkItemStatus.Ready, normalRow.Status);
        Assert.Equal(TaskKind.Implementation, normalRow.Kind);
        Assert.Null(normalRow.SourceDesignStudyId);

        Assert.Equal(WorkItemStatus.Backlog, designRow.Status);
        Assert.Equal(TaskKind.DesignStudy, designRow.Kind);
        Assert.Equal("Designer", await verify.Roles
            .Where(role => role.Id == designRow.RoleId)
            .Select(role => role.Name)
            .SingleAsync());

        var study = await verify.DesignStudies.AsNoTracking().SingleAsync(row => row.TaskId == designRow.Id);
        Assert.Equal(DesignStudyStatus.Draft, study.Status);
    }

    [Fact]
    public async Task DS02_RevisionWithoutNoteIsRejectedAndWithANoteIncrementsTheRoundAndReturnsReady()
    {
        var (projectId, actor) = await SeedDesignProjectAsync();
        var service = NewService();
        var study = await CreateApprovedStudyAsync(service, projectId, actor);
        await AddThreeVariantsAsync(service, projectId, study.Id);
        await MoveToReviewAsync(study);

        var missingNote = await service.RequestRevisionAsync(projectId, study.Id, "   ", actorAccountId: actor);
        Assert.False(missingNote.Succeeded);
        Assert.Equal(DesignError.RevisionNoteRequired, missingNote.Error);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == study.Id);
            Assert.Equal(1, persisted.Round);
            Assert.Equal(DesignStudyStatus.Review, persisted.Status);
            Assert.Equal(0, await db.DesignComments.CountAsync(row => row.StudyId == study.Id));
            Assert.Equal(0, await db.DesignDecisions.CountAsync(row => row.StudyId == study.Id));
        }

        var revised = await service.RequestRevisionAsync(
            projectId,
            study.Id,
            "Make the queue denser and keep the office readable.",
            actorAccountId: actor);

        Assert.True(revised.Succeeded, revised.Message);
        Assert.Equal(2, revised.Study!.Round);
        Assert.Equal(DesignStudyStatus.RevisionRequested, revised.Study.Status);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            Assert.Equal(WorkItemStatus.Ready, task.Status);

            var comment = await db.DesignComments.AsNoTracking().SingleAsync(row => row.StudyId == study.Id);
            Assert.Equal(1, comment.Round);
            Assert.Equal(DesignCommentAuthorKind.Human, comment.AuthorKind);
            Assert.Equal(actor, comment.AuthorAccountId);
            Assert.Contains("denser", comment.Body);

            var decision = await db.DesignDecisions.AsNoTracking().SingleAsync(row => row.StudyId == study.Id);
            Assert.Equal(DesignDecisionKind.RequestRevision, decision.Decision);
            Assert.Equal(1, decision.Round);
        }

        // The next round is queued: the revision request returns the task to Ready and the queue
        // claims it even though the study status is now RevisionRequested, not BriefApproved.
        var queue = new DapperTaskQueue(Database.CreateFactory(), TimeProvider.System);
        var revisionClaim = await queue.TryClaimAsync(projectId, "ds02", TimeSpan.FromMinutes(1));
        Assert.NotNull(revisionClaim);
        Assert.Equal(study.TaskId, revisionClaim!.TaskId);

        // A fourth round is refused by the persisted round counter.
        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.DesignStudies.SingleAsync(row => row.Id == study.Id);
            persisted.Status = DesignStudyStatus.Review;
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.Status = WorkItemStatus.Review;
            persisted.Round = 3;
            await db.SaveChangesAsync();
        }

        var atLimit = await service.RequestRevisionAsync(projectId, study.Id, "One more round.", actorAccountId: actor);
        Assert.False(atLimit.Succeeded);
        Assert.Equal(DesignError.RoundLimit, atLimit.Error);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == study.Id);
            Assert.Equal(3, persisted.Round);
            Assert.Equal(DesignStudyStatus.Review, persisted.Status);
        }
    }

    [Fact]
    public async Task DS04_VariantApprovalIsIdempotentAndThreeVariantsAreEnforced()
    {
        var (projectId, actor) = await SeedDesignProjectAsync();
        var service = NewService();
        var study = await CreateApprovedStudyAsync(service, projectId, actor);

        var first = await service.AddVariantAsync(projectId, study.Id, VariantInput(0, "Compact rail", "A1"));
        var repeated = await service.AddVariantAsync(projectId, study.Id, VariantInput(0, "Compact rail", "A1"));
        await service.AddVariantAsync(projectId, study.Id, VariantInput(1, "Wide board", "B1"));
        await service.AddVariantAsync(projectId, study.Id, VariantInput(2, "Split view", "C1"));
        Assert.True(first.Succeeded, first.Message);
        Assert.True(repeated.Succeeded, repeated.Message);

        var fourth = await service.AddVariantAsync(projectId, study.Id, VariantInput(3, "Fourth", "D1"));
        Assert.False(fourth.Succeeded);
        Assert.Equal(DesignError.VariantLimit, fourth.Error);

        Guid variantId;
        string chosenHash;
        await using (var db = Database.CreateDbContext())
        {
            var variants = await db.DesignVariants.AsNoTracking()
                .Where(row => row.StudyId == study.Id)
                .OrderBy(row => row.Index)
                .ToListAsync();
            Assert.Equal(3, variants.Count);
            variantId = variants[1].Id;
            chosenHash = variants[1].ContentHash ?? throw new InvalidOperationException("missing hash");

            var persisted = await db.DesignStudies.SingleAsync(row => row.Id == study.Id);
            persisted.Status = DesignStudyStatus.Review;
            var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
            task.Status = WorkItemStatus.Review;
            await db.SaveChangesAsync();
        }

        var approved = await service.ApproveVariantAsync(projectId, study.Id, variantId, actor);

        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(DesignStudyStatus.Approved, approved.Study!.Status);
        Assert.Equal(variantId, approved.Study.SelectedVariantId);
        Assert.Equal(chosenHash, approved.Study.SelectedVariantHash);
        Assert.Null(approved.Study.ImplementationTaskId);

        var repeatedApproval = await service.ApproveVariantAsync(projectId, study.Id, variantId, actor);
        Assert.True(repeatedApproval.Succeeded, repeatedApproval.Message);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == study.TaskId);
            Assert.Equal(WorkItemStatus.Done, task.Status);

            var decisions = await db.DesignDecisions.AsNoTracking()
                .Where(row => row.StudyId == study.Id)
                .ToListAsync();
            var decision = Assert.Single(decisions);
            Assert.Equal(DesignDecisionKind.Approve, decision.Decision);
            Assert.Equal(variantId, decision.VariantId);
            Assert.Equal(chosenHash, decision.VariantHash);
            Assert.Equal(actor, decision.ActorAccountId);

            var variant = await db.DesignVariants.AsNoTracking().SingleAsync(row => row.Id == variantId);
            Assert.Equal(DesignVariantStatus.Selected, variant.Status);
        }
    }

    [Fact]
    public async Task RejectAndCancel_CloseOnceAndNeverFlipTheTerminalStudy()
    {
        var (projectId, actor) = await SeedDesignProjectAsync();
        var service = NewService();

        var rejectedStudy = (await service.CreateAsync(projectId, NewInput())).Study!;
        var rejected = await service.RejectAsync(projectId, rejectedStudy.Id, "Not the direction.", actor);
        Assert.True(rejected.Succeeded, rejected.Message);
        Assert.Equal(DesignStudyStatus.Rejected, rejected.Study!.Status);

        var repeatedReject = await service.RejectAsync(projectId, rejectedStudy.Id, "Again.", actor);
        Assert.True(repeatedReject.Succeeded, repeatedReject.Message);

        var flipped = await service.CancelAsync(projectId, rejectedStudy.Id, "Flip.", actor);
        Assert.False(flipped.Succeeded);
        Assert.Equal(DesignError.AlreadyDecided, flipped.Error);

        var cancelledStudy = (await service.CreateAsync(projectId, NewInput())).Study!;
        var cancelled = await service.CancelAsync(projectId, cancelledStudy.Id, actorAccountId: actor);
        Assert.True(cancelled.Succeeded, cancelled.Message);
        Assert.Equal(DesignStudyStatus.Cancelled, cancelled.Study!.Status);

        var repeatedCancel = await service.CancelAsync(projectId, cancelledStudy.Id, actorAccountId: actor);
        Assert.True(repeatedCancel.Succeeded, repeatedCancel.Message);

        var flippedToReject = await service.RejectAsync(projectId, cancelledStudy.Id, "Flip.", actor);
        Assert.False(flippedToReject.Succeeded);
        Assert.Equal(DesignError.AlreadyDecided, flippedToReject.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(DesignStudyStatus.Rejected, (await db.DesignStudies.AsNoTracking()
            .SingleAsync(row => row.Id == rejectedStudy.Id)).Status);
        Assert.Equal(DesignStudyStatus.Cancelled, (await db.DesignStudies.AsNoTracking()
            .SingleAsync(row => row.Id == cancelledStudy.Id)).Status);
        Assert.Equal(1, await db.DesignDecisions.CountAsync(row => row.StudyId == rejectedStudy.Id));
        Assert.Equal(1, await db.DesignDecisions.CountAsync(row => row.StudyId == cancelledStudy.Id));

        foreach (var taskId in new[] { rejectedStudy.TaskId, cancelledStudy.TaskId })
        {
            Assert.Equal(
                WorkItemStatus.Cancelled,
                (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId)).Status);
        }
    }

    [Fact]
    public async Task DS17_BriefIsEditableOnlyInDraftAndReadOnlyAfterApproval()
    {
        var (projectId, actor) = await SeedDesignProjectAsync();
        var service = NewService();
        var study = await CreateApprovedStudyAsync(service, projectId, actor);

        var rejected = await service.UpdateBriefAsync(projectId, study.Id, "A late edit.", actor);
        Assert.False(rejected.Succeeded);
        Assert.Equal(DesignError.AlreadyDecided, rejected.Error);

        await using var db = Database.CreateDbContext();
        var persisted = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == study.Id);
        Assert.Equal("A denser board built from the real components.", persisted.Brief);
    }

    private async Task<DesignStudyView> CreateApprovedStudyAsync(
        DesignService service,
        Guid projectId,
        Guid actor)
    {
        var created = await service.CreateAsync(projectId, NewInput());
        Assert.True(created.Succeeded, created.Message);
        var approved = await service.ApproveBriefAsync(projectId, created.Study!.Id, actor);
        Assert.True(approved.Succeeded, approved.Message);
        return approved.Study!;
    }

    private async Task AddThreeVariantsAsync(DesignService service, Guid projectId, Guid studyId)
    {
        foreach (var index in Enumerable.Range(0, 3))
        {
            var result = await service.AddVariantAsync(
                projectId,
                studyId,
                VariantInput(index, $"Variant {index}", $"Hash{index}"));
            Assert.True(result.Succeeded, result.Message);
        }
    }

    private async Task MoveToReviewAsync(DesignStudyView study)
    {
        await using var db = Database.CreateDbContext();
        var persisted = await db.DesignStudies.SingleAsync(row => row.Id == study.Id);
        persisted.Status = DesignStudyStatus.Review;
        var task = await db.TaskItems.SingleAsync(row => row.Id == study.TaskId);
        task.Status = WorkItemStatus.Review;
        await db.SaveChangesAsync();
    }

    private static DesignCreateInput NewInput() => new()
    {
        Title = "Compact board study",
        Brief = "A denser board built from the real components.",
        AcceptanceCriteria = "Three variants are rendered for a human decision.",
        Priority = 2
    };

    private static DesignVariantInput VariantInput(int index, string name, string hash) => new()
    {
        Round = 1,
        Index = index,
        Name = name,
        Rationale = "Keeps the queue visible.",
        ComponentPath = $"src/AgentAtrium.Web/Components/DesignLab/Study/Variant{index}.razor",
        RenderPath = $"designs/study/1/{index}/index.html",
        CssPath = $"designs/study/1/{index}/app.css",
        ContentHash = hash,
        Status = DesignVariantStatus.Rendered
    };

    private async Task<(Guid ProjectId, Guid Actor)> SeedDesignProjectAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = TestData.NewProject($"design-{suffix}");
        var designer = new Role
        {
            Name = "Designer",
            AgentName = "designer-" + suffix,
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer-" + suffix,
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

        await using var db = Database.CreateDbContext();
        db.AddRange(project, designer, programmer, designerAgent, programmerAgent);
        await db.SaveChangesAsync();

        return (project.Id, Guid.NewGuid());
    }
}
