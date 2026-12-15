using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Authorization, confirmation and active-work guards for permanent task deletion. Every refusal
/// is typed and leaves the task, its runs and its artifacts untouched; the authoritative check is
/// repeated under a lock in the delete transaction.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskDeleteServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Delete_RefusesNonHumanActorsAndNonAdminOrMachineCallers_WithoutChangingRowsOrArtifacts()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        Run run;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(db, "auth", "Guarded task", repo.Path);
            run = new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddHours(-2),
                EndedAt = Now.AddHours(-1)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
        }

        var evidence = Path.Combine(repo.Path, ".atrium", "evidence", run.Id.ToString("N"));
        var intake = Path.Combine(repo.Path, ".atrium", "intake", seeded.Task.Id.ToString("N"));
        Directory.CreateDirectory(evidence);
        Directory.CreateDirectory(intake);
        await File.WriteAllTextAsync(Path.Combine(evidence, "outcome.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(intake, "request.md"), "# keep");

        var factory = Database.CreateFactory();
        var adminService = TaskDeleteTestSupport.CreateService(factory, clock);
        foreach (var actor in new[] { "agent", "supervisor", "orchestrator", "mcp", "api", "" })
        {
            var refused = await adminService.DeleteAsync(
                seeded.Project.Id,
                seeded.Task.Id,
                actor,
                seeded.Task.Title);
            Assert.False(refused.Succeeded);
            Assert.Equal(TaskDeleteError.HumanOnly, refused.Error);
        }

        var memberAccess = new NonAdminProjectAccess();
        var memberService = TaskDeleteTestSupport.CreateService(factory, clock, access: memberAccess);
        var memberRefused = await memberService.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.False(memberRefused.Succeeded);
        Assert.Equal(TaskDeleteError.AdminOnly, memberRefused.Error);

        Guid memberAccountId;
        await using (var db = Database.CreateDbContext())
        {
            var account = new Account
            {
                DisplayName = "Member",
                Email = "task-delete-member@example.test",
                NormalizedEmail = "task-delete-member@example.test",
                PasswordHash = "not-used",
                SecurityStamp = Guid.NewGuid().ToString("N")
            };
            db.Accounts.Add(account);
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = seeded.Project.Id,
                Account = account,
                CanReview = true
            });
            await db.SaveChangesAsync();
            memberAccountId = account.Id;
        }

        var realMemberService = TaskDeleteTestSupport.CreateService(
            factory,
            clock,
            access: new ProjectAccessService(factory, new FixedCurrentAccount(memberAccountId)));
        var realMemberRefused = await realMemberService.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.AdminOnly, realMemberRefused.Error);

        var machineService = TaskDeleteTestSupport.CreateService(
            factory,
            clock,
            access: new ProjectAccessService(factory, new MachineCurrentAccount()));
        var machineRefused = await machineService.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.AdminOnly, machineRefused.Error);

        await using var verify = Database.CreateDbContext();
        var stored = await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id);
        Assert.NotNull(stored);
        Assert.Equal("Guarded task", stored!.Title);
        Assert.True(await verify.Runs.AnyAsync(row => row.Id == run.Id));
        Assert.True(File.Exists(Path.Combine(evidence, "outcome.json")));
        Assert.True(File.Exists(Path.Combine(intake, "request.md")));
    }

    [Fact]
    public async Task Delete_RefusesMissingCrossProjectAndTitleMismatch_WithNoRowChanges()
    {
        var clock = new ManualTimeProvider(Now);
        SeededTaskDelete first;
        SeededTaskDelete second;

        await using (var db = Database.CreateDbContext())
        {
            first = await TaskDeleteTestSupport.SeedTaskAsync(db, "first", "Exact case title");
            second = await TaskDeleteTestSupport.SeedTaskAsync(db, "second", "Other project title");
        }

        var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);

        var missing = await service.DeleteAsync(first.Project.Id, Guid.NewGuid(), TaskDeleteActors.Human, "x");
        Assert.Equal(TaskDeleteError.TaskNotFound, missing.Error);

        var crossProject = await service.DeleteAsync(
            second.Project.Id,
            first.Task.Id,
            TaskDeleteActors.Human,
            first.Task.Title);
        Assert.Equal(TaskDeleteError.TaskNotFound, crossProject.Error);

        foreach (var wrong in new[] { "exact case title", "Exact case title!", "Exact case title extra", " Exact case titl " })
        {
            var mismatch = await service.DeleteAsync(
                first.Project.Id,
                first.Task.Id,
                TaskDeleteActors.Human,
                wrong);
            Assert.Equal(TaskDeleteError.TitleMismatch, mismatch.Error);
        }

        await using var verify = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, first.Task.Id));
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, second.Task.Id));
    }

    [Fact]
    public async Task Delete_RefusesActiveRunsLiveLeaseDecisionClaimRunningReviewAndGoalWithChildren()
    {
        var clock = new ManualTimeProvider(Now);
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        Run run;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(db, "active", "Active work task", repo.Path);
            run = new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-5)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
        }

        var evidence = Path.Combine(repo.Path, ".atrium", "evidence", run.Id.ToString("N"));
        var intake = Path.Combine(repo.Path, ".atrium", "intake", seeded.Task.Id.ToString("N"));
        Directory.CreateDirectory(evidence);
        Directory.CreateDirectory(intake);
        await File.WriteAllTextAsync(Path.Combine(evidence, "outcome.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(intake, "request.md"), "# keep");

        var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);

        foreach (var activeStatus in new[] { RunStatus.Starting, RunStatus.Running, RunStatus.WaitingForApproval })
        {
            await using (var db = Database.CreateDbContext())
            {
                var storedRun = await db.Runs.SingleAsync(row => row.Id == run.Id);
                storedRun.Status = activeStatus;
                await db.SaveChangesAsync();
            }

            var result = await service.DeleteAsync(
                seeded.Project.Id,
                seeded.Task.Id,
                TaskDeleteActors.Human,
                seeded.Task.Title);
            Assert.Equal(TaskDeleteError.ActiveRun, result.Error);
            await AssertRowsRemainAsync(seeded.Task.Id, run.Id);
        }

        await using (var db = Database.CreateDbContext())
        {
            var storedRun = await db.Runs.SingleAsync(row => row.Id == run.Id);
            storedRun.Status = RunStatus.Succeeded;
            storedRun.EndedAt = Now;
            await db.SaveChangesAsync();
        }

        // A live lease is checked before the Running status so a claimed row reports the lease.
        await UpdateTaskAsync(seeded.Task.Id, task =>
        {
            task.Status = WorkItemStatus.Running;
            task.LeaseOwner = "worker-live";
            task.LeaseUntil = Now.AddMinutes(5);
        });
        var lease = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.LiveLease, lease.Error);
        await AssertRowsRemainAsync(seeded.Task.Id, run.Id);

        await UpdateTaskAsync(seeded.Task.Id, task =>
        {
            task.LeaseOwner = null;
            task.LeaseUntil = null;
        });
        var running = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.TaskRunning, running.Error);
        await AssertRowsRemainAsync(seeded.Task.Id, run.Id);

        await UpdateTaskAsync(seeded.Task.Id, task =>
        {
            task.Status = WorkItemStatus.Review;
            task.DecisionClaimToken = Guid.NewGuid();
            task.DecisionClaimUntil = Now.AddMinutes(10);
        });
        var claim = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.ActiveDecisionClaim, claim.Error);
        await AssertRowsRemainAsync(seeded.Task.Id, run.Id);

        await UpdateTaskAsync(seeded.Task.Id, task =>
        {
            task.DecisionClaimToken = null;
            task.DecisionClaimUntil = null;
        });
        var review = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.TaskInReview, review.Error);
        await AssertRowsRemainAsync(seeded.Task.Id, run.Id);

        await UpdateTaskAsync(seeded.Task.Id, task => task.Status = WorkItemStatus.Backlog);
        Guid childId;
        await using (var db = Database.CreateDbContext())
        {
            var child = new TaskItem
            {
                ProjectId = seeded.Project.Id,
                RoleId = seeded.Role.Id,
                ParentTaskId = seeded.Task.Id,
                Title = "Child step",
                Description = "child",
                AcceptanceCriteria = "child",
                Status = WorkItemStatus.Ready
            };
            db.TaskItems.Add(child);
            await db.SaveChangesAsync();
            childId = child.Id;
        }

        var goal = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);
        Assert.Equal(TaskDeleteError.GoalHasChildren, goal.Error);
        await AssertRowsRemainAsync(seeded.Task.Id, run.Id);
        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.TaskItems.AnyAsync(row => row.Id == childId));
        Assert.True(File.Exists(Path.Combine(evidence, "outcome.json")));
        Assert.True(File.Exists(Path.Combine(intake, "request.md")));
    }

    [Fact]
    public async Task Delete_RechecksActiveWorkUnderTheLockBeforeDeleting()
    {
        var clock = new ManualTimeProvider(Now);
        SeededTaskDelete seeded;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(db, "race", "Race task");
        }

        var inner = Database.CreateFactory();
        var factory = new MutatingDbContextFactory(inner, async token =>
        {
            await using var db = await inner.CreateDbContextAsync(token);
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-1)
            });
            await db.SaveChangesAsync(token);
        });

        var service = TaskDeleteTestSupport.CreateService(factory, clock);
        var result = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);

        Assert.Equal(TaskDeleteError.ActiveRun, result.Error);
        Assert.True(factory.Mutated);

        await using var verify = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
        Assert.Equal(1, await verify.Runs.CountAsync(row => row.TaskId == seeded.Task.Id));
    }

    [Fact]
    public async Task Delete_RefusesDesignStudyWithActivePreview_WithNoRowChanges()
    {
        var clock = new ManualTimeProvider(Now);
        SeededTaskDelete seeded;
        Guid studyId;
        Guid previewId;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "design",
                "Design task",
                configureTask: task => task.Kind = TaskKind.DesignStudy);
            var study = new DesignStudy
            {
                ProjectId = seeded.Project.Id,
                TaskId = seeded.Task.Id,
                Title = seeded.Task.Title,
                Brief = "brief",
                Status = DesignStudyStatus.Review,
                AdapterKey = "blazor-static"
            };
            db.DesignStudies.Add(study);
            await db.SaveChangesAsync();
            studyId = study.Id;

            var variant = new DesignVariant
            {
                StudyId = study.Id,
                Round = 1,
                Index = 0,
                Name = "A",
                Rationale = "rationale",
                Status = DesignVariantStatus.Rendered
            };
            db.DesignVariants.Add(variant);
            await db.SaveChangesAsync();

            var preview = new DesignPreviewSession
            {
                StudyId = study.Id,
                VariantId = variant.Id,
                Status = DesignPreviewStatus.Ready,
                ExpiresAt = Now.AddMinutes(30)
            };
            db.DesignPreviewSessions.Add(preview);
            await db.SaveChangesAsync();
            previewId = preview.Id;
        }

        var service = TaskDeleteTestSupport.CreateService(Database.CreateFactory(), clock);
        var result = await service.DeleteAsync(
            seeded.Project.Id,
            seeded.Task.Id,
            TaskDeleteActors.Human,
            seeded.Task.Title);

        Assert.Equal(TaskDeleteError.DesignPreviewActive, result.Error);

        await using var verify = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
        Assert.True(await verify.DesignStudies.AnyAsync(row => row.Id == studyId));
        Assert.True(await verify.DesignPreviewSessions.AnyAsync(row => row.Id == previewId));
        Assert.True(await verify.DesignVariants.AnyAsync(row => row.StudyId == studyId));
    }

    private async Task UpdateTaskAsync(Guid taskId, Action<TaskItem> update)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(row => row.Id == taskId);
        update(task);
        await db.SaveChangesAsync();
    }

    private async Task AssertRowsRemainAsync(Guid taskId, Guid runId)
    {
        await using var db = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(db, taskId));
        Assert.True(await db.Runs.AnyAsync(row => row.Id == runId));
    }

    private sealed class FixedCurrentAccount(Guid accountId) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine: false));
    }

    private sealed class MachineCurrentAccount : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(null, IsMachine: true));
    }

    /// <summary>
    /// Mutates the persisted row after the preflight context closes and before the delete
    /// transaction context is returned, modeling a concurrent supervisor claim between the two.
    /// </summary>
    private sealed class MutatingDbContextFactory(
        IDbContextFactory<AtriumDbContext> inner,
        Func<CancellationToken, Task> mutate) : IDbContextFactory<AtriumDbContext>
    {
        private int _calls;

        public bool Mutated { get; private set; }

        public AtriumDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 2 && !Mutated)
            {
                Mutated = true;
                await mutate(cancellationToken);
            }

            return await inner.CreateDbContextAsync(cancellationToken);
        }
    }
}
