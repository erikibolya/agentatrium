using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// End-to-end permanent task deletion: history and links are cleaned in one transaction, the
/// surviving parent goal is reconciled, and only this task's recorded workspace artifacts are
/// removed after commit. Repository checkout, .git, sibling tasks and other projects stay intact.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskDeleteCleanupTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Delete_RemovesHistoryCleansReferencesReconcilesGoalAndOnlyTaskArtifacts()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        using var otherRepo = new ToyRepoFixture();

        SeededTaskDelete target;
        SeededTaskDelete otherProjectTask;
        Guid parentGoalId;
        Guid siblingId;
        Guid dependencyTaskId;
        Guid boostId;
        Guid targetRecoveryId;
        Guid siblingRecoveryId;
        Guid auditId;
        Guid findingId;
        Guid targetRunId;
        Guid targetChatId;
        Guid targetEventId;
        Guid targetApprovalId;
        Guid targetReviewCostId;
        Guid targetReviewAttemptId;
        Guid targetRetryAuditId;
        Guid targetReservationId;
        Guid siblingRunId;
        string targetWorktree;
        string siblingWorktree;
        string targetBranch;
        string siblingBranch;
        string targetEvidence;
        string targetIntake;
        string siblingEvidence;
        string siblingIntake;
        string otherEvidence;
        string otherIntake;

        await using (var db = Database.CreateDbContext())
        {
            target = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "cleanup-target",
                "Delete this task",
                repo.Path,
                configureTask: task =>
                {
                    task.Status = WorkItemStatus.Done;
                    task.CompletedAt = Now.AddHours(-1);
                });
            otherProjectTask = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "cleanup-other",
                "Other project task",
                otherRepo.Path,
                configureTask: task =>
                {
                    task.Status = WorkItemStatus.Ready;
                });

            var goalEntity = new TaskItem
            {
                ProjectId = target.Project.Id,
                RoleId = target.Role.Id,
                Title = "Surviving goal",
                Description = "goal",
                AcceptanceCriteria = "goal",
                Status = WorkItemStatus.Backlog,
                Priority = 1
            };
            var siblingEntity = new TaskItem
            {
                ProjectId = target.Project.Id,
                RoleId = target.Role.Id,
                ParentTask = goalEntity,
                ParentTaskId = goalEntity.Id,
                Title = "Sibling task",
                Description = "sibling",
                AcceptanceCriteria = "sibling",
                Status = WorkItemStatus.Done,
                CompletedAt = Now.AddHours(-2),
                Priority = 2
            };
            db.TaskItems.AddRange(goalEntity, siblingEntity);
            await db.SaveChangesAsync();
            parentGoalId = goalEntity.Id;
            siblingId = siblingEntity.Id;

            target.Task.ParentTaskId = goalEntity.Id;

            var dependencyTask = new TaskItem
            {
                ProjectId = target.Project.Id,
                RoleId = target.Role.Id,
                Title = "Dependent task",
                Description = "depends",
                AcceptanceCriteria = "depends",
                Status = WorkItemStatus.Ready,
                DependsOnTaskIds = [target.Task.Id, siblingEntity.Id]
            };
            db.TaskItems.Add(dependencyTask);
            await db.SaveChangesAsync();
            dependencyTaskId = dependencyTask.Id;

            var boostEntity = new TemporaryBoost
            {
                ProjectId = target.Project.Id,
                Mode = TemporaryBoostMode.TaskSet,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = 1,
                GrantedAgents = 1,
                TaskSetTaskIds = [target.Task.Id, siblingId],
                CreatedBy = TemporaryBoostActors.Human,
                CreatedAt = Now.AddMinutes(-30)
            };
            db.TemporaryBoosts.Add(boostEntity);
            await db.SaveChangesAsync();
            boostId = boostEntity.Id;

            var targetRun = new Run
            {
                TaskId = target.Task.Id,
                AgentInstanceId = target.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddHours(-5),
                EndedAt = Now.AddHours(-4),
                WorktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", target.Task.Id.ToString("N")),
                BranchName = "atrium/" + target.Task.Id.ToString("N"),
                OpenCodeSessionId = "ses-target"
            };
            var siblingRun = new Run
            {
                TaskId = siblingId,
                AgentInstanceId = target.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddHours(-6),
                EndedAt = Now.AddHours(-5),
                WorktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", siblingId.ToString("N")),
                BranchName = "atrium/" + siblingId.ToString("N"),
                OpenCodeSessionId = "ses-sibling"
            };
            db.Runs.AddRange(targetRun, siblingRun);
            await db.SaveChangesAsync();
            targetRunId = targetRun.Id;
            siblingRunId = siblingRun.Id;
            targetWorktree = targetRun.WorktreePath!;
            siblingWorktree = siblingRun.WorktreePath!;
            targetBranch = targetRun.BranchName!;
            siblingBranch = siblingRun.BranchName!;

            var targetEvent = new RunEvent
            {
                RunId = targetRunId,
                Type = "run.succeeded",
                PayloadJson = "{}",
                CreatedAt = Now.AddHours(-4)
            };
            var targetApproval = new Approval
            {
                RunId = targetRunId,
                Kind = "review.decision",
                PayloadJson = "{}",
                Status = ApprovalStatus.Approved,
                CreatedAt = Now.AddHours(-4)
            };
            var reviewCost = new RunReviewCost
            {
                RunId = targetRunId,
                SessionId = "rev-1",
                CostUsd = 0.2m,
                CreatedAt = Now.AddHours(-4)
            };
            var reviewAttempt = new ReviewAttempt
            {
                RunId = targetRunId,
                TaskId = target.Task.Id,
                Status = ReviewAttemptStatus.Completed,
                LeaseOwner = "test",
                LeaseExpiresAt = Now.AddHours(-3),
                CreatedAt = Now.AddHours(-4),
                UpdatedAt = Now.AddHours(-4)
            };
            var retryAudit = new RetryGuidanceAudit
            {
                TaskId = target.Task.Id,
                RunId = targetRunId,
                Actor = TaskRetryActors.Human,
                Guidance = "try again",
                CreatedAt = Now.AddHours(-4)
            };
            var targetRecovery = new TaskRecovery
            {
                ProjectId = target.Project.Id,
                TaskId = target.Task.Id,
                FailureSignature = "signature-target",
                Status = TaskRecoveryStatus.Escalated,
                CreatedAt = Now.AddHours(-4),
                UpdatedAt = Now.AddHours(-4)
            };
            var siblingRecovery = new TaskRecovery
            {
                ProjectId = target.Project.Id,
                TaskId = siblingId,
                FailureSignature = "signature-sibling",
                Status = TaskRecoveryStatus.Applied,
                RemediationTaskIds = [target.Task.Id, siblingId],
                CreatedAt = Now.AddHours(-4),
                UpdatedAt = Now.AddHours(-4)
            };
            var chat = new RemediationChat
            {
                ProjectId = target.Project.Id,
                TaskId = target.Task.Id,
                RunId = targetRunId,
                Status = RemediationChatStatus.Closed,
                CreatedBy = RemediationChatActors.Human,
                CreatedAt = Now.AddHours(-4),
                UpdatedAt = Now.AddHours(-4)
            };
            var reservation = new BudgetReservation
            {
                ProjectId = target.Project.Id,
                TaskId = target.Task.Id,
                Attempt = 1,
                AmountUsd = 1m,
                StartedAt = Now.AddHours(-5),
                CreatedAt = Now.AddHours(-5)
            };
            var auditTask = new TaskItem
            {
                ProjectId = target.Project.Id,
                RoleId = target.Role.Id,
                Title = "Audit task",
                Description = "audit",
                AcceptanceCriteria = "audit",
                Status = WorkItemStatus.Done,
                Kind = TaskKind.Audit,
                CompletedAt = Now.AddHours(-3)
            };
            db.AddRange(
                targetEvent,
                targetApproval,
                reviewCost,
                reviewAttempt,
                retryAudit,
                targetRecovery,
                siblingRecovery,
                chat,
                reservation,
                auditTask);
            await db.SaveChangesAsync();
            targetEventId = targetEvent.Id;
            targetApprovalId = targetApproval.Id;
            targetReviewCostId = reviewCost.Id;
            targetReviewAttemptId = reviewAttempt.Id;
            targetRetryAuditId = retryAudit.Id;
            targetRecoveryId = targetRecovery.Id;
            siblingRecoveryId = siblingRecovery.Id;
            targetChatId = chat.Id;
            targetReservationId = reservation.Id;

            db.RemediationChatMessages.AddRange(
                new RemediationChatMessage
                {
                    ChatId = chat.Id,
                    ProjectId = target.Project.Id,
                    TaskId = target.Task.Id,
                    RunId = targetRunId,
                    Author = RemediationChatAuthor.Human,
                    Kind = RemediationChatMessageKind.Message,
                    Content = "help",
                    CreatedAt = Now.AddHours(-4)
                },
                new RemediationChatMessage
                {
                    ChatId = chat.Id,
                    ProjectId = target.Project.Id,
                    TaskId = target.Task.Id,
                    RunId = targetRunId,
                    Author = RemediationChatAuthor.Agent,
                    Kind = RemediationChatMessageKind.Message,
                    Content = "answer",
                    CreatedAt = Now.AddHours(-4)
                });

            var projectAudit = new ProjectAudit
            {
                ProjectId = target.Project.Id,
                AuditTaskId = auditTask.Id,
                Title = auditTask.Title,
                Scope = AuditScope.Code,
                Mode = AuditMode.ReportOnly,
                Status = ProjectAuditStatus.Completed,
                Summary = "summary",
                CreatedBy = "human",
                CreatedAt = Now.AddHours(-3),
                UpdatedAt = Now.AddHours(-3)
            };
            db.ProjectAudits.Add(projectAudit);
            await db.SaveChangesAsync();
            auditId = projectAudit.Id;

            var findingEntity = new AuditFinding
            {
                ProjectId = target.Project.Id,
                ProjectAuditId = projectAudit.Id,
                ReportOrder = 1,
                Severity = AuditSeverity.High,
                Area = "code",
                Title = "Found issue",
                Evidence = "evidence",
                Impact = "impact",
                SuggestedFix = "fix",
                TestGap = "gap",
                SuggestedRole = "Programmer",
                Priority = 1,
                Status = AuditFindingStatus.Created,
                RemediationTaskId = target.Task.Id,
                CreatedAt = Now.AddHours(-3),
                UpdatedAt = Now.AddHours(-3)
            };
            db.AuditFindings.Add(findingEntity);
            await db.SaveChangesAsync();
            findingId = findingEntity.Id;
        }

        // Create real git worktrees and branches for the target and the surviving sibling task.
        Directory.CreateDirectory(Path.Combine(repo.Path, ".atrium", "worktrees"));
        Assert.True(repo.RunGit("worktree", "add", "-b", targetBranch, targetWorktree, ToyRepoFixture.BaseBranch).Succeeded);
        Assert.True(repo.RunGit("worktree", "add", "-b", siblingBranch, siblingWorktree, ToyRepoFixture.BaseBranch).Succeeded);

        // The real producers use Guid "N" folder names: ReviewEvidenceStore writes
        // .atrium/evidence/{runId:N} and TaskIntakeService writes .atrium/intake/{goalId:N}.
        targetEvidence = Path.Combine(repo.Path, ".atrium", "evidence", targetRunId.ToString("N"));
        targetIntake = Path.Combine(repo.Path, ".atrium", "intake", target.Task.Id.ToString("N"));
        siblingEvidence = Path.Combine(repo.Path, ".atrium", "evidence", siblingRunId.ToString("N"));
        siblingIntake = Path.Combine(repo.Path, ".atrium", "intake", siblingId.ToString("N"));
        otherEvidence = Path.Combine(otherRepo.Path, ".atrium", "evidence", Guid.NewGuid().ToString("N"));
        otherIntake = Path.Combine(otherRepo.Path, ".atrium", "intake", otherProjectTask.Task.Id.ToString("N"));
        foreach (var directory in new[] { targetEvidence, targetIntake, siblingEvidence, siblingIntake, otherEvidence, otherIntake })
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "keep.txt"), "keep");
        }

        var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);
        var result = await service.DeleteAsync(
            target.Project.Id,
            target.Task.Id,
            TaskDeleteActors.Human,
            "  Delete this task  ");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(TaskDeleteError.None, result.Error);
        Assert.NotNull(result.Removed);
        Assert.Equal(1, result.Removed!.Runs);
        Assert.Equal(1, result.Removed.RunEvents);
        Assert.Equal(1, result.Removed.Approvals);
        Assert.Equal(1, result.Removed.ReviewAttempts);
        Assert.Equal(1, result.Removed.ReviewCosts);
        Assert.Equal(1, result.Removed.RetryGuidanceAudits);
        Assert.Equal(1, result.Removed.TaskRecoveries);
        Assert.Equal(1, result.Removed.RemediationChats);
        Assert.Equal(2, result.Removed.RemediationChatMessages);
        Assert.Equal(1, result.Removed.BudgetReservations);
        Assert.Equal(1, result.Removed.Worktrees);
        Assert.Equal(1, result.Removed.Branches);
        Assert.Equal(1, result.Removed.EvidenceDirectories);
        Assert.Equal(1, result.Removed.IntakeDirectories);

        // Only the task's own recorded artifacts and rows are gone.
        Assert.False(Directory.Exists(targetWorktree));
        Assert.False(Directory.Exists(targetEvidence));
        Assert.False(Directory.Exists(targetIntake));
        Assert.False(repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + targetBranch).Succeeded);

        Assert.True(Directory.Exists(repo.Path));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "README.md")));
        Assert.True(Directory.Exists(siblingWorktree));
        Assert.True(Directory.Exists(siblingEvidence));
        Assert.True(Directory.Exists(siblingIntake));
        Assert.True(repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + siblingBranch).Succeeded);
        Assert.True(Directory.Exists(otherEvidence));
        Assert.True(Directory.Exists(otherIntake));

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(row => row.Id == target.Task.Id));
        Assert.False(await verify.Runs.AnyAsync(row => row.Id == targetRunId));
        Assert.False(await verify.RunEvents.AnyAsync(row => row.Id == targetEventId));
        Assert.False(await verify.Approvals.AnyAsync(row => row.Id == targetApprovalId));
        Assert.False(await verify.RunReviewCosts.AnyAsync(row => row.Id == targetReviewCostId));
        Assert.False(await verify.ReviewAttempts.AnyAsync(row => row.Id == targetReviewAttemptId));
        Assert.False(await verify.RetryGuidanceAudits.AnyAsync(row => row.Id == targetRetryAuditId));
        Assert.False(await verify.TaskRecoveries.AnyAsync(row => row.Id == targetRecoveryId));
        Assert.False(await verify.RemediationChats.AnyAsync(row => row.Id == targetChatId));
        Assert.False(await verify.RemediationChatMessages.AnyAsync(row => row.TaskId == target.Task.Id));
        Assert.False(await verify.BudgetReservations.AnyAsync(row => row.Id == targetReservationId));

        var parent = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == parentGoalId);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.NotNull(parent.CompletedAt);

        var sibling = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == siblingId);
        Assert.Equal("Sibling task", sibling.Title);
        Assert.True(await verify.Runs.AnyAsync(row => row.Id == siblingRunId));

        var dependency = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == dependencyTaskId);
        Assert.Equal([siblingId], dependency.DependsOnTaskIds);

        var boost = await verify.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.Id == boostId);
        Assert.Equal([siblingId], boost.TaskSetTaskIds);

        var otherRecovery = await verify.TaskRecoveries.AsNoTracking().SingleAsync(row => row.Id == siblingRecoveryId);
        Assert.Equal([siblingId], otherRecovery.RemediationTaskIds);

        var audit = await verify.ProjectAudits.AsNoTracking().SingleAsync(row => row.Id == auditId);
        Assert.Equal(target.Project.Id, audit.ProjectId);
        var finding = await verify.AuditFindings.AsNoTracking().SingleAsync(row => row.Id == findingId);
        Assert.Null(finding.RemediationTaskId);
        Assert.Equal(AuditFindingStatus.Open, finding.Status);

        Assert.True(await verify.Projects.AnyAsync(row => row.Id == otherProjectTask.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(row => row.Id == otherProjectTask.Task.Id));
    }

    [Fact]
    public async Task Delete_TreatsMissingWorktreeBranchEvidenceAndIntakeAsClean()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        Run run;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "missing-artifacts",
                "Missing artifact task",
                repo.Path,
                configureTask: task => task.Status = WorkItemStatus.Done);
            run = new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddHours(-2),
                EndedAt = Now.AddHours(-1),
                WorktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", seeded.Task.Id.ToString("N")),
                BranchName = "atrium/" + seeded.Task.Id.ToString("N")
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
        }

        var result = await TaskDeleteTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .DeleteAsync(seeded.Project.Id, seeded.Task.Id, TaskDeleteActors.Human, seeded.Task.Title);

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.FailedArtifacts);
        Assert.NotNull(result.Removed);
        Assert.Equal(1, result.Removed!.Worktrees);
        Assert.Equal(1, result.Removed.Branches);
        Assert.Equal(0, result.Removed.EvidenceDirectories);
        Assert.Equal(0, result.Removed.IntakeDirectories);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(row => row.Id == seeded.Task.Id));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));
    }

    [Fact]
    public async Task Delete_RefusesRecordedWorktreeOutsideTheSafeRoots_WithNoRowsOrFilesChanged()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        Run run;
        var outside = Path.Combine(Path.GetTempPath(), "agentatrium-task-delete-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);

        try
        {
            await using (var db = Database.CreateDbContext())
            {
                seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                    db,
                    "containment",
                    "Containment task",
                    repo.Path,
                    configureTask: task => task.Status = WorkItemStatus.Done);
                run = new Run
                {
                    TaskId = seeded.Task.Id,
                    AgentInstanceId = seeded.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = Now.AddHours(-2),
                    EndedAt = Now.AddHours(-1),
                    WorktreePath = repo.Path,
                    BranchName = "atrium/" + seeded.Task.Id.ToString("N")
                };
                db.Runs.Add(run);
                await db.SaveChangesAsync();
            }

            var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);
            var checkoutRefusal = await service.DeleteAsync(
                seeded.Project.Id,
                seeded.Task.Id,
                TaskDeleteActors.Human,
                seeded.Task.Title);
            Assert.Equal(TaskDeleteError.InvalidWorktreePath, checkoutRefusal.Error);
            Assert.True(File.Exists(Path.Combine(repo.Path, "README.md")));
            Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));

            await using (var db = Database.CreateDbContext())
            {
                var storedRun = await db.Runs.SingleAsync(row => row.Id == run.Id);
                storedRun.WorktreePath = outside;
                await db.SaveChangesAsync();
            }

            var outsideRefusal = await service.DeleteAsync(
                seeded.Project.Id,
                seeded.Task.Id,
                TaskDeleteActors.Human,
                seeded.Task.Title);
            Assert.Equal(TaskDeleteError.InvalidWorktreePath, outsideRefusal.Error);

            await using var verify = Database.CreateDbContext();
            Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
            Assert.True(await verify.Runs.AnyAsync(row => row.Id == run.Id));
            Assert.True(Directory.Exists(outside));
        }
        finally
        {
            try
            {
                Directory.Delete(outside, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Delete_ReportsTypedPartialFailureWhenPostCommitCleanupFails()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        SeededTaskDelete other;
        string worktreePath;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "partial-target",
                "Partial failure task",
                repo.Path,
                configureTask: task => task.Status = WorkItemStatus.Done);
            other = await TaskDeleteTestSupport.SeedTaskAsync(db, "partial-other", "Other task");
            worktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", seeded.Task.Id.ToString("N"));
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddHours(-2),
                EndedAt = Now.AddHours(-1),
                WorktreePath = worktreePath,
                BranchName = "atrium/" + seeded.Task.Id.ToString("N")
            });
            await db.SaveChangesAsync();
        }

        Directory.CreateDirectory(worktreePath);
        var failingWorktrees = new FailingRemoveWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            "simulated worktree lock");
        var service = TaskDeleteTestSupport.CreateService(
            Database.CreateFactory(),
            clock,
            worktrees: failingWorktrees);

        var result = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);

        Assert.False(result.Succeeded);
        Assert.True(result.PartialFailure);
        Assert.Equal(TaskDeleteError.CleanupFailed, result.Error);
        Assert.NotNull(result.FailedArtifacts);
        Assert.Contains(result.FailedArtifacts!, failure => failure.Contains(worktreePath, StringComparison.Ordinal));
        Assert.Contains(worktreePath, result.Message, StringComparison.Ordinal);
        Assert.Contains("simulated worktree lock", result.Message, StringComparison.Ordinal);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(row => row.Id == seeded.Task.Id));
        Assert.True(await verify.TaskItems.AnyAsync(row => row.Id == other.Task.Id));
        Assert.True(Directory.Exists(repo.Path));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));
    }

    [Fact]
    public async Task Delete_RemovesOwnedDesignAndAuditRowsAndClearsSurvivingLinks()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        Guid designStudyId;
        Guid designVariantId;
        Guid designCommentId;
        Guid designDecisionId;
        Guid designPreviewId;
        Guid designTaskId;
        Guid implementationTaskId;
        Guid implementationStudyId;
        Guid auditTaskId;
        Guid auditId;
        Guid findingId;
        Guid remediationTaskId;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "design-audit",
                "Seed holder task",
                repo.Path,
                configureTask: task => task.Status = WorkItemStatus.Done);

            var designTask = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Kind = TaskKind.DesignStudy,
                Title = "Design task",
                Description = "design",
                AcceptanceCriteria = "design",
                Status = WorkItemStatus.Done
            };
            var implementationTask = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Title = "Implementation task",
                Description = "implementation",
                AcceptanceCriteria = "implementation",
                Status = WorkItemStatus.Ready
            };
            db.TaskItems.AddRange(designTask, implementationTask);
            await db.SaveChangesAsync();
            designTaskId = designTask.Id;
            implementationTaskId = implementationTask.Id;

            var study = new DesignStudy
            {
                ProjectId = seeded.Project.Id,
                TaskId = designTask.Id,
                ImplementationTaskId = implementationTask.Id,
                Title = "Design task",
                Brief = "brief",
                Status = DesignStudyStatus.Approved,
                AdapterKey = "blazor-static",
                CreatedAt = Now.AddHours(-3),
                UpdatedAt = Now.AddHours(-3)
            };
            db.DesignStudies.Add(study);
            await db.SaveChangesAsync();
            designStudyId = study.Id;
            implementationTask.SourceDesignStudyId = study.Id;

            var variant = new DesignVariant
            {
                StudyId = study.Id,
                Round = 1,
                Index = 0,
                Name = "A",
                Rationale = "rationale",
                Status = DesignVariantStatus.Selected
            };
            var comment = new DesignComment
            {
                StudyId = study.Id,
                Body = "comment",
                AuthorKind = DesignCommentAuthorKind.Human
            };
            var decision = new DesignDecision
            {
                StudyId = study.Id,
                Decision = DesignDecisionKind.Approve,
                Note = "approved"
            };
            db.DesignVariants.Add(variant);
            db.DesignComments.Add(comment);
            db.DesignDecisions.Add(decision);
            await db.SaveChangesAsync();
            designVariantId = variant.Id;
            designCommentId = comment.Id;
            designDecisionId = decision.Id;

            var preview = new DesignPreviewSession
            {
                StudyId = study.Id,
                VariantId = variant.Id,
                Status = DesignPreviewStatus.Stopped,
                StartedAt = Now.AddHours(-3),
                ExpiresAt = Now.AddHours(-2),
                StoppedAt = Now.AddHours(-2)
            };
            db.DesignPreviewSessions.Add(preview);
            await db.SaveChangesAsync();
            designPreviewId = preview.Id;

            // A second study whose implementation task will be deleted: the study survives with a
            // null ImplementationTaskId link.
            var implementationStudyTask = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Kind = TaskKind.DesignStudy,
                Title = "Second design task",
                Description = "design",
                AcceptanceCriteria = "design",
                Status = WorkItemStatus.Done
            };
            var linkedImplementation = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Title = "Linked implementation",
                Description = "implementation",
                AcceptanceCriteria = "implementation",
                Status = WorkItemStatus.Ready
            };
            db.TaskItems.AddRange(implementationStudyTask, linkedImplementation);
            await db.SaveChangesAsync();
            remediationTaskId = linkedImplementation.Id;

            var secondStudy = new DesignStudy
            {
                ProjectId = seeded.Project.Id,
                TaskId = implementationStudyTask.Id,
                ImplementationTaskId = linkedImplementation.Id,
                Title = "Second design task",
                Brief = "brief",
                Status = DesignStudyStatus.Approved,
                AdapterKey = "blazor-static",
                CreatedAt = Now.AddHours(-3),
                UpdatedAt = Now.AddHours(-3)
            };
            db.DesignStudies.Add(secondStudy);
            await db.SaveChangesAsync();
            implementationStudyId = secondStudy.Id;
            linkedImplementation.SourceDesignStudyId = secondStudy.Id;

            var auditTask = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                Kind = TaskKind.Audit,
                Title = "Audit task",
                Description = "audit",
                AcceptanceCriteria = "audit",
                Status = WorkItemStatus.Done
            };
            db.TaskItems.Add(auditTask);
            await db.SaveChangesAsync();
            auditTaskId = auditTask.Id;

            var audit = new ProjectAudit
            {
                ProjectId = seeded.Project.Id,
                AuditTaskId = auditTask.Id,
                Title = auditTask.Title,
                Scope = AuditScope.Code,
                Mode = AuditMode.ReportOnly,
                Status = ProjectAuditStatus.Completed,
                Summary = "summary",
                CreatedBy = "human",
                CreatedAt = Now.AddHours(-2),
                UpdatedAt = Now.AddHours(-2)
            };
            db.ProjectAudits.Add(audit);
            await db.SaveChangesAsync();
            auditId = audit.Id;

            var finding = new AuditFinding
            {
                ProjectId = seeded.Project.Id,
                ProjectAuditId = audit.Id,
                ReportOrder = 1,
                Severity = AuditSeverity.High,
                Area = "code",
                Title = "Finding",
                Evidence = "evidence",
                Impact = "impact",
                SuggestedFix = "fix",
                TestGap = "gap",
                SuggestedRole = "Programmer",
                Priority = 1,
                Status = AuditFindingStatus.Created,
                RemediationTaskId = linkedImplementation.Id,
                CreatedAt = Now.AddHours(-2),
                UpdatedAt = Now.AddHours(-2)
            };
            db.AuditFindings.Add(finding);
            await db.SaveChangesAsync();
            findingId = finding.Id;
        }

        var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);

        var designDeleted = await service.DeleteAsync(
            seeded.Project.Id,
            designTaskId,
            TaskDeleteActors.Human,
            "Design task");
        Assert.True(designDeleted.Succeeded, designDeleted.Message);
        Assert.Equal(1, designDeleted.Removed!.DesignStudies);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.TaskItems.AnyAsync(row => row.Id == designTaskId));
            Assert.False(await verify.DesignStudies.AnyAsync(row => row.Id == designStudyId));
            Assert.False(await verify.DesignVariants.AnyAsync(row => row.Id == designVariantId));
            Assert.False(await verify.DesignComments.AnyAsync(row => row.Id == designCommentId));
            Assert.False(await verify.DesignDecisions.AnyAsync(row => row.Id == designDecisionId));
            Assert.False(await verify.DesignPreviewSessions.AnyAsync(row => row.Id == designPreviewId));
            var implementation = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == implementationTaskId);
            Assert.Null(implementation.SourceDesignStudyId);
        }

        // Deleting the linked implementation task clears its finding link and leaves the study row.
        var implementationDeleted = await service.DeleteAsync(
            seeded.Project.Id,
            remediationTaskId,
            TaskDeleteActors.Human,
            "Linked implementation");
        Assert.True(implementationDeleted.Succeeded, implementationDeleted.Message);

        await using (var verify = Database.CreateDbContext())
        {
            var survivingStudy = await verify.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == implementationStudyId);
            Assert.Null(survivingStudy.ImplementationTaskId);
            var finding = await verify.AuditFindings.AsNoTracking().SingleAsync(row => row.Id == findingId);
            Assert.Null(finding.RemediationTaskId);
            Assert.Equal(AuditFindingStatus.Open, finding.Status);
        }

        var auditDeleted = await service.DeleteAsync(
            seeded.Project.Id,
            auditTaskId,
            TaskDeleteActors.Human,
            "Audit task");
        Assert.True(auditDeleted.Succeeded, auditDeleted.Message);
        Assert.Equal(1, auditDeleted.Removed!.ProjectAudits);

        await using var final = Database.CreateDbContext();
        Assert.False(await final.TaskItems.AnyAsync(row => row.Id == auditTaskId));
        Assert.False(await final.ProjectAudits.AnyAsync(row => row.Id == auditId));
        Assert.False(await final.AuditFindings.AnyAsync(row => row.Id == findingId));
        Assert.True(await final.TaskItems.AnyAsync(row => row.Id == seeded.Task.Id));
    }
}
