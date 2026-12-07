using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecycleTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Archive_HidesTheProjectAndRetainsEveryHistoryRowAndFile()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        using var repo = new ToyRepoFixture();
        SeededProject archivedCandidate;
        SeededProject stillActive;

        await using (var db = Database.CreateDbContext())
        {
            archivedCandidate = await SeedProjectAsync(
                db,
                "archive-target",
                now.AddDays(-2),
                repoPath: repo.Path,
                loopStatus: LoopStatus.Running);
            stillActive = await SeedProjectAsync(db, "archive-other", now.AddDays(-1));
        }

        var evidenceDirectory = Path.Combine(repo.Path, ".atrium", "evidence", archivedCandidate.Run!.Id.ToString());
        var intakeDirectory = Path.Combine(repo.Path, ".atrium", "intake", archivedCandidate.Task.Id.ToString());
        Directory.CreateDirectory(evidenceDirectory);
        Directory.CreateDirectory(intakeDirectory);
        File.WriteAllText(Path.Combine(evidenceDirectory, "outcome.json"), "{}");
        File.WriteAllText(Path.Combine(intakeDirectory, "request.md"), "# request");

        var service = CreateService(clock);

        var result = await service.ArchiveAsync(archivedCandidate.Project.Id, "human");

        Assert.True(result.Succeeded);
        Assert.Equal(now, result.ArchivedAt);
        Assert.NotNull(result.Counts);
        Assert.Equal(1, result.Counts.Tasks);
        Assert.Equal(1, result.Counts.Runs);
        Assert.Equal(1, result.Counts.RunEvents);
        Assert.Equal(1, result.Counts.Approvals);
        Assert.Equal(1, result.Counts.Agents);
        Assert.Equal(1, result.Counts.EvidenceDirectories);
        Assert.Equal(1, result.Counts.IntakeDirectories);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == archivedCandidate.Project.Id);
            Assert.Equal(now, stored.ArchivedAt);

            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == archivedCandidate.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);
            Assert.Equal(LoopStopReason.StoppedByHuman, loop.StopReason);
            Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);

            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == archivedCandidate.Task.Id));
            Assert.True(await db.Runs.AnyAsync(run => run.Id == archivedCandidate.Run.Id));
            Assert.True(await db.Agents.AnyAsync(agent => agent.Id == archivedCandidate.Agent.Id));
            Assert.True(await db.RunEvents.AnyAsync(runEvent => runEvent.Id == archivedCandidate.RunEvent!.Id));
            Assert.True(await db.Approvals.AnyAsync(approval => approval.Id == archivedCandidate.Approval!.Id));
        }

        Assert.True(Directory.Exists(evidenceDirectory));
        Assert.True(File.Exists(Path.Combine(intakeDirectory, "request.md")));

        var directory = await new ProjectDirectory(Database.CreateFactory()).ListAsync();
        Assert.Equal([stillActive.Project.Id], directory.Select(option => option.Id));

        var snapshot = await new DashboardService(
                Database.CreateFactory(),
                new EmptyOpenCodeClient(),
                new SupervisorState(clock))
            .GetSnapshotAsync();
        Assert.NotNull(snapshot);
        Assert.Equal(stillActive.Project.Id, snapshot.ProjectId);

        var selected = await SupervisorProjectSelector.FindProjectIdAsync(Database.CreateFactory(), default);
        Assert.Equal(stillActive.Project.Id, selected);
    }

    [Fact]
    public async Task Directory_CountsOnlyEvidenceAndIntakeFoldersThatStillExist()
    {
        var now = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        using var repo = new ToyRepoFixture();
        SeededProject project;

        await using (var db = Database.CreateDbContext())
        {
            project = await SeedProjectAsync(db, "count-target", now.AddDays(-2), repoPath: repo.Path);
        }

        var directory = new ProjectDirectory(Database.CreateFactory());
        var switcher = await directory.ListAsync();
        var switcherOption = Assert.Single(switcher);
        Assert.Null(switcherOption.Counts);

        var before = Assert.Single(await directory.ListWithCountsAsync());
        Assert.Equal(0, before.Counts!.EvidenceDirectories);
        Assert.Equal(0, before.Counts.IntakeDirectories);

        var evidenceDirectory = Path.Combine(repo.Path, ".atrium", "evidence", project.Run!.Id.ToString());
        var intakeDirectory = Path.Combine(repo.Path, ".atrium", "intake", project.Task.Id.ToString());
        Directory.CreateDirectory(evidenceDirectory);
        Directory.CreateDirectory(intakeDirectory);

        var withFolders = Assert.Single(await directory.ListWithCountsAsync());
        Assert.Equal(1, withFolders.Counts!.EvidenceDirectories);
        Assert.Equal(1, withFolders.Counts.IntakeDirectories);

        Directory.Delete(evidenceDirectory, recursive: true);
        Directory.Delete(intakeDirectory, recursive: true);

        var after = Assert.Single(await directory.ListWithCountsAsync());
        Assert.Equal(0, after.Counts!.EvidenceDirectories);
        Assert.Equal(0, after.Counts.IntakeDirectories);
    }

    [Fact]
    public async Task Archive_WhenTheProjectHasNoLoopRow_CreatesAStoppedLoopWithTheHumanActor()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "archive-no-loop-target", now.AddDays(-2));
            await SeedProjectAsync(db, "archive-no-loop-other", now.AddDays(-1));
        }

        var result = await CreateService(clock).ArchiveAsync(target.Project.Id, "human");

        Assert.True(result.Succeeded);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            now,
            (await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id)).ArchivedAt);

        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
    }

    [Fact]
    public async Task Archive_WhenTheLoopCannotBeStopped_ReturnsConflictWithoutSettingArchivedAt()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 45, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;
        var function = "fail_loop_stop_" + Guid.NewGuid().ToString("N");

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(
                db,
                "archive-stop-failure-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await SeedProjectAsync(db, "archive-stop-failure-other", now.AddDays(-1));

            await db.Database.ExecuteSqlRawAsync(
                $"""
                CREATE FUNCTION "{function}"() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'loop stop refused by test trigger';
                END;
                $$ LANGUAGE plpgsql
                """);

            await db.Database.ExecuteSqlRawAsync(
                $"""
                CREATE TRIGGER "trg_{function}"
                BEFORE UPDATE ON "ProjectLoops"
                FOR EACH ROW EXECUTE FUNCTION "{function}"()
                """);
        }

        try
        {
            var result = await CreateService(clock).ArchiveAsync(target.Project.Id, "human");

            Assert.False(result.Succeeded);
            Assert.Equal(ProjectLifecycleError.Conflict, result.Error);
        }
        finally
        {
            await using var cleanup = Database.CreateDbContext();
            await cleanup.Database.ExecuteSqlRawAsync(
                $"""DROP TRIGGER IF EXISTS "trg_{function}" ON "ProjectLoops" """);
            await cleanup.Database.ExecuteSqlRawAsync($"""DROP FUNCTION IF EXISTS "{function}"()""");
        }

        await using var verify = Database.CreateDbContext();
        var stored = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
        Assert.Null(stored.ArchivedAt);
        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Archive_WhenItIsTheOnlyNonArchivedProject_IsRefusedWithoutChangingTheLoop()
    {
        var now = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject onlyProject;

        await using (var db = Database.CreateDbContext())
        {
            onlyProject = await SeedProjectAsync(
                db,
                "only-project",
                now.AddDays(-1),
                loopStatus: LoopStatus.Running);
        }

        var result = await CreateService(clock).ArchiveAsync(onlyProject.Project.Id, "human");

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.LastActiveProject, result.Error);

        await using var verify = Database.CreateDbContext();
        var stored = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == onlyProject.Project.Id);
        Assert.Null(stored.ArchivedAt);

        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == onlyProject.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);
    }

    [Fact]
    public async Task Restore_ReturnsTheProjectToTheDirectoryAndKeepsTheLoopStopped()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject archived;
        SeededProject active;

        await using (var db = Database.CreateDbContext())
        {
            archived = await SeedProjectAsync(
                db,
                "restore-target",
                now.AddDays(-2),
                archivedAt: now.AddHours(-1),
                loopStatus: LoopStatus.Stopped);
            active = await SeedProjectAsync(db, "restore-other", now.AddDays(-1));
        }

        var directoryBefore = await new ProjectDirectory(Database.CreateFactory()).ListAsync();
        Assert.DoesNotContain(directoryBefore, option => option.Id == archived.Project.Id);

        var result = await CreateService(clock).RestoreAsync(archived.Project.Id, "human");

        Assert.True(result.Succeeded);
        Assert.Equal(now, result.RestoredAt);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == archived.Project.Id);
            Assert.Null(stored.ArchivedAt);

            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == archived.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);

            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == archived.Task.Id));
            Assert.True(await db.Runs.AnyAsync(run => run.Id == archived.Run!.Id));
        }

        var directoryAfter = await new ProjectDirectory(Database.CreateFactory()).ListAsync();
        Assert.Contains(directoryAfter, option => option.Id == archived.Project.Id);
        Assert.Contains(directoryAfter, option => option.Id == active.Project.Id);
    }

    [Fact]
    public async Task Delete_WithAnActiveRun_StopsTheLoopThenRefusesAndKeepsEveryRow()
    {
        var now = new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(
                db,
                "delete-active-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await SeedProjectAsync(db, "delete-active-other", now.AddDays(-1));
            target.Run!.Status = RunStatus.Running;
            target.Run.EndedAt = null;
            await db.SaveChangesAsync();
        }

        var result = await CreateService(clock).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.ActiveRun, result.Error);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.Task.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.Run.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));

        // The delete stops the loop before it checks active work; the refusal keeps every row.
        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);
    }

    [Fact]
    public async Task Delete_WhenTheOtherActiveProjectIsArchivedAfterPreflight_RequiresAReplacementUnderTheLock()
    {
        var now = new DateTimeOffset(2026, 12, 3, 13, 45, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "delete-last-race-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "delete-last-race-other", now.AddDays(-1));
        }

        // The preflight sees two active projects, so no replacement is required. This mutation
        // archives the other project in the window before the delete transaction locks Projects;
        // the delete must re-evaluate the last-active rule under that lock and refuse.
        var racer = new MutatingOpenCodeClient(() =>
        {
            using var db = Database.CreateDbContext();
            var row = db.Projects.Single(candidate => candidate.Id == other.Project.Id);
            row.ArchivedAt = now;
            db.SaveChanges();
        });

        var result = await CreateService(clock, openCodeClient: racer).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.ReplacementRequired, result.Error);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(item => item.Id == target.Task.Id));
        var otherRow = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == other.Project.Id);
        Assert.Equal(now, otherRow.ArchivedAt);
    }

    [Fact]
    public async Task Delete_WhenARunStartsAfterThePreflight_IsRefusedUnderTheDeleteLock()
    {
        var now = new DateTimeOffset(2026, 12, 3, 13, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(
                db,
                "delete-race-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await SeedProjectAsync(db, "delete-race-other", now.AddDays(-1));
        }

        // The first OpenCode query happens after the preflight active-run check. This client
        // simulates a supervisor tick that claims and starts the run in exactly that window. The
        // delete must stop the loop, then re-check under its row lock and refuse instead of
        // deleting the fresh work.
        var racer = new MutatingOpenCodeClient(() =>
        {
            using var db = Database.CreateDbContext();
            var run = db.Runs.Single(candidate => candidate.Id == target.Run!.Id);
            run.Status = RunStatus.Running;
            run.EndedAt = null;
            var task = db.TaskItems.Single(candidate => candidate.Id == target.Task.Id);
            task.Status = WorkItemStatus.Running;
            task.LeaseOwner = "supervisor-race";
            task.LeaseUntil = now.AddMinutes(5);
            db.SaveChanges();
        });

        var result = await CreateService(clock, openCodeClient: racer).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.ActiveRun, result.Error);

        // The loop was stopped before the authoritative check; the refused delete keeps every row.
        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(item => item.Id == target.Task.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.Run!.Id));
    }

    [Fact]
    public async Task Delete_WithAnActiveRunAndExplicitCleanup_InterruptsTheSessionAndDeletesTheProject()
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;
        var runApi = new RecordingOpenCodeRunApi();

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(
                db,
                "delete-cleanup-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await SeedProjectAsync(db, "delete-cleanup-other", now.AddDays(-1));
            target.Run!.Status = RunStatus.Running;
            target.Run.EndedAt = null;
            await db.SaveChangesAsync();
        }

        var result = await CreateService(clock, runApi: runApi).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name,
            cleanupOptions: new ProjectCleanupOptions { CleanupActiveWork = true });

        Assert.True(result.Succeeded);
        Assert.Contains(target.Run.OpenCodeSessionId, runApi.InterruptedSessionIds);
        Assert.Null(result.ReplacementProjectId);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await verify.TaskItems.AnyAsync(task => task.ProjectId == target.Project.Id));
        Assert.False(await verify.Runs.AnyAsync(run => run.TaskId == target.Task.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Delete_WithALiveLease_StopsTheLoopThenRefusesAndKeepsTheLease()
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "delete-lease-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "delete-lease-other", now.AddDays(-1));
            var task = await db.TaskItems.SingleAsync(item => item.Id == target.Task.Id);
            task.Status = WorkItemStatus.Running;
            task.LeaseOwner = "worker-live";
            task.LeaseUntil = now.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        var result = await CreateService(clock).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.LiveLease, result.Error);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        var stored = await verify.TaskItems.AsNoTracking().SingleAsync(item => item.Id == target.Task.Id);
        Assert.Equal("worker-live", stored.LeaseOwner);
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));

        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
    }

    [Fact]
    public async Task Delete_WithAnActiveOpenCodeSession_IsRefusedUnlessCleanupIsSelected()
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 45, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;
        var runApi = new RecordingOpenCodeRunApi();

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "delete-session-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "delete-session-other", now.AddDays(-1));
        }

        var activeSession = new OpenCodeSessionInfo(target.Run!.OpenCodeSessionId!, null, null, "running");
        var service = CreateService(
            clock,
            openCodeClient: new FixedActiveSessionsClient(activeSession),
            runApi: runApi);

        var refused = await service.DeleteAsync(target.Project.Id, "human", target.Project.Name);

        Assert.False(refused.Succeeded);
        Assert.Equal(ProjectLifecycleError.ActiveSession, refused.Error);
        Assert.Empty(runApi.InterruptedSessionIds);

        await using (var verifyRefusal = Database.CreateDbContext())
        {
            var loop = await verifyRefusal.ProjectLoops.AsNoTracking()
                .SingleAsync(loop => loop.ProjectId == target.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);
        }

        var deleted = await service.DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name,
            cleanupOptions: ProjectCleanupOptions.Full);

        Assert.True(deleted.Succeeded);
        Assert.Contains(target.Run.OpenCodeSessionId, runApi.InterruptedSessionIds);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Delete_RemovesEveryDependentRowAndWorkspaceArtifactButKeepsTheCheckout()
    {
        var now = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        using var repo = new ToyRepoFixture();
        SeededProject target;
        SeededProject other;

        var taskKey = Guid.NewGuid().ToString("N");
        var worktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", taskKey);
        var branch = "atrium/" + taskKey;
        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
        var add = repo.RunGit("worktree", "add", "-b", branch, worktreePath, ToyRepoFixture.BaseBranch);
        Assert.True(add.Succeeded, add.ToString());

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(
                db,
                "delete-full-target",
                now.AddDays(-2),
                repoPath: repo.Path,
                loopStatus: LoopStatus.Running,
                taskId: Guid.ParseExact(taskKey, "N"));
            other = await SeedProjectAsync(db, "delete-full-other", now.AddDays(-1));
            target.Run!.WorktreePath = worktreePath;
            target.Run.BranchName = branch;
            await db.SaveChangesAsync();
        }

        var evidenceDirectory = Path.Combine(repo.Path, ".atrium", "evidence", target.Run.Id.ToString());
        var intakeDirectory = Path.Combine(repo.Path, ".atrium", "intake", target.Task.Id.ToString());
        Directory.CreateDirectory(evidenceDirectory);
        Directory.CreateDirectory(intakeDirectory);
        File.WriteAllText(Path.Combine(evidenceDirectory, "outcome.json"), "{}");
        File.WriteAllText(Path.Combine(intakeDirectory, "request.md"), "# request");

        var result = await CreateService(clock).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Removed);
        Assert.Equal(1, result.Removed.Tasks);
        Assert.Equal(1, result.Removed.Runs);
        Assert.Equal(1, result.Removed.RunEvents);
        Assert.Equal(1, result.Removed.Approvals);
        Assert.Equal(1, result.Removed.Agents);
        Assert.Equal(1, result.Removed.Worktrees);
        Assert.Equal(1, result.Removed.Branches);

        Assert.False(Directory.Exists(worktreePath));
        Assert.False(Directory.Exists(evidenceDirectory));
        Assert.False(Directory.Exists(intakeDirectory));

        // The checkout and everything AgentAtrium did not create stay.
        Assert.True(Directory.Exists(repo.Path));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "README.md")));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".atrium")));

        var branchCheck = repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + branch);
        Assert.False(branchCheck.Succeeded);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await verify.TaskItems.AnyAsync(task => task.ProjectId == target.Project.Id));
        Assert.False(await verify.Runs.AnyAsync(run => run.TaskId == target.Task.Id));
        Assert.False(await verify.RunEvents.AnyAsync(runEvent => runEvent.RunId == target.Run.Id));
        Assert.False(await verify.Approvals.AnyAsync(approval => approval.Id == target.Approval!.Id));
        Assert.False(await verify.Agents.AnyAsync(agent => agent.ProjectId == target.Project.Id));
        Assert.False(await verify.ProjectLoops.AnyAsync(loop => loop.ProjectId == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Delete_LastNonArchivedProject_RequiresAndRestoresAReplacement()
    {
        var now = new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject archivedReplacement;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "last-active-target", now.AddDays(-2));
            archivedReplacement = await SeedProjectAsync(
                db,
                "last-active-replacement",
                now.AddDays(-3),
                archivedAt: now.AddHours(-2));
        }

        var service = CreateService(clock);

        var missing = await service.DeleteAsync(target.Project.Id, "human", target.Project.Name);
        Assert.False(missing.Succeeded);
        Assert.Equal(ProjectLifecycleError.ReplacementRequired, missing.Error);

        var same = await service.DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name,
            replacementProjectId: target.Project.Id);
        Assert.False(same.Succeeded);
        Assert.Equal(ProjectLifecycleError.ReplacementInvalid, same.Error);

        var deleted = await service.DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name,
            replacementProjectId: archivedReplacement.Project.Id);

        Assert.True(deleted.Succeeded);
        Assert.Equal(archivedReplacement.Project.Id, deleted.ReplacementProjectId);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        var restored = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == archivedReplacement.Project.Id);
        Assert.Null(restored.ArchivedAt);
    }

    [Fact]
    public async Task Delete_WithAReplacementButAnotherActiveProject_IsRefusedAndChangesNothing()
    {
        var now = new DateTimeOffset(2026, 12, 3, 15, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "delete-extra-replacement-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "delete-extra-replacement-other", now.AddDays(-1));
        }

        var result = await CreateService(clock).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name,
            replacementProjectId: other.Project.Id);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.ReplacementInvalid, result.Error);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
        var replacement = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == other.Project.Id);
        Assert.Null(replacement.ArchivedAt);
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.Task.Id));
    }

    [Fact]
    public async Task Delete_ExpiresOnlyPendingWorkerCommandsThatReferenceTheDeletedProject()
    {
        var now = new DateTimeOffset(2026, 12, 3, 15, 45, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;
        WorkerCommand matching;
        WorkerCommand unrelated;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "delete-command-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "delete-command-other", now.AddDays(-1));

            var worker = new WorkerNode
            {
                Name = "worker-" + Guid.NewGuid().ToString("N"),
                TokenHash = Guid.NewGuid().ToString("N"),
                CreatedAt = now.AddDays(-1)
            };
            db.Workers.Add(worker);

            matching = new WorkerCommand
            {
                WorkerId = worker.Id,
                Kind = "opencode.prompt",
                PayloadJson = $$"""{"sessionId":"{{target.Run!.OpenCodeSessionId}}","text":"continue"}""",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now.AddMinutes(-1)
            };
            unrelated = new WorkerCommand
            {
                WorkerId = worker.Id,
                Kind = "opencode.prompt",
                PayloadJson = """{"sessionId":"ses-unrelated-project","text":"continue"}""",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now.AddMinutes(-1)
            };
            db.WorkerCommands.AddRange(matching, unrelated);
            await db.SaveChangesAsync();
        }

        var result = await CreateService(clock).DeleteAsync(
            target.Project.Id,
            "human",
            target.Project.Name);

        Assert.True(result.Succeeded);

        await using var verify = Database.CreateDbContext();
        var expired = await verify.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == matching.Id);
        Assert.Equal(WorkerCommandStatus.Failed, expired.Status);
        Assert.Contains("project was deleted", expired.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(now, expired.CompletedAt);
        Assert.Null(expired.LeaseUntil);

        var untouched = await verify.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == unrelated.Id);
        Assert.Equal(WorkerCommandStatus.Pending, untouched.Status);
        Assert.Null(untouched.CompletedAt);
    }

    [Fact]
    public async Task TryClaim_ForAnArchivedProject_ReturnsNoTaskAndNoReadyCount()
    {
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "archived-queue-" + Guid.NewGuid().ToString("N"),
            RepoPath = Path.Combine(Path.GetTempPath(), "agentatrium-lifecycle-queue"),
            DefaultBranch = "dev",
            CreatedAt = now.AddDays(-1),
            ArchivedAt = now
        };
        var task = TestData.NewTask(project, "archived-ready", priority: 1);

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.Add(task);
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());

        Assert.Null(await queue.TryClaimAsync(project.Id, "worker-archived", TimeSpan.FromMinutes(5)));
        Assert.Equal(0, await queue.CountReadyAsync(project.Id));
        Assert.Null(await queue.GetNextReadyAtAsync(project.Id));

        await using var verify = Database.CreateDbContext();
        var stored = await verify.TaskItems.AsNoTracking().SingleAsync(item => item.Id == task.Id);
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.Null(stored.LeaseOwner);
    }

    [Fact]
    public async Task LifecycleActions_WithANonHumanActor_AreRefusedBeforeAnyStateChanges()
    {
        var now = new DateTimeOffset(2026, 12, 3, 17, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededProject target;
        SeededProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await SeedProjectAsync(db, "human-only-target", now.AddDays(-2));
            other = await SeedProjectAsync(db, "human-only-other", now.AddDays(-1));
        }

        var service = CreateService(clock);

        Assert.Equal(ProjectLifecycleError.HumanOnly, (await service.ArchiveAsync(target.Project.Id, "agent")).Error);
        Assert.Equal(ProjectLifecycleError.HumanOnly, (await service.RestoreAsync(target.Project.Id, "supervisor")).Error);
        Assert.Equal(
            ProjectLifecycleError.HumanOnly,
            (await service.DeleteAsync(target.Project.Id, "api", target.Project.Name)).Error);

        await using var verify = Database.CreateDbContext();
        var stored = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
        Assert.Null(stored.ArchivedAt);
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.Task.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.Run!.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    private ProjectLifecycleService CreateService(
        TimeProvider clock,
        IOpenCodeClient? openCodeClient = null,
        IOpenCodeRunApi? runApi = null,
        IWorktreeService? worktreeService = null)
    {
        var factory = Database.CreateFactory();

        return new ProjectLifecycleService(
            factory,
            new ProjectLoopStore(factory, clock),
            worktreeService ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            openCodeClient ?? new EmptyOpenCodeClient(),
            runApi ?? new RecordingOpenCodeRunApi(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            NullLogger<ProjectLifecycleService>.Instance);
    }

    private static async Task<SeededProject> SeedProjectAsync(
        AtriumDbContext db,
        string name,
        DateTimeOffset createdAt,
        DateTimeOffset? archivedAt = null,
        string? repoPath = null,
        LoopStatus? loopStatus = null,
        Guid? taskId = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = name,
            RepoPath = repoPath ?? Path.Combine(Path.GetTempPath(), "agentatrium-project-lifecycle", suffix),
            DefaultBranch = "dev",
            CreatedAt = createdAt,
            ArchivedAt = archivedAt
        };

        var role = new Role
        {
            Name = "role-" + suffix,
            AgentName = "agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Agent",
            Initials = "AG",
            Color = "#ffffff",
            DeskIndex = 0
        };

        var task = new TaskItem
        {
            Id = taskId ?? Guid.NewGuid(),
            Project = project,
            Role = role,
            Title = "task-" + suffix,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Done
        };

        db.AddRange(project, role, agent, task);
        await db.SaveChangesAsync();

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            OpenCodeSessionId = "ses-" + suffix,
            Status = RunStatus.Succeeded,
            StartedAt = createdAt.AddMinutes(1),
            EndedAt = createdAt.AddMinutes(2)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        var runEvent = new RunEvent
        {
            RunId = run.Id,
            Type = "run.succeeded",
            PayloadJson = "{}",
            CreatedAt = createdAt.AddMinutes(2)
        };

        var approval = new Approval
        {
            RunId = run.Id,
            Kind = "review",
            PayloadJson = "{}",
            Status = ApprovalStatus.Approved,
            CreatedAt = createdAt.AddMinutes(2)
        };

        db.AddRange(runEvent, approval);

        ProjectLoop? loop = null;
        if (loopStatus is { } status)
        {
            loop = new ProjectLoop
            {
                ProjectId = project.Id,
                Status = status,
                StartedAt = status == LoopStatus.Running ? createdAt.AddMinutes(1) : null,
                UpdatedAt = createdAt.AddMinutes(2),
                UpdatedBy = ProjectLoopActors.Human
            };
            db.ProjectLoops.Add(loop);
        }

        await db.SaveChangesAsync();

        return new SeededProject(project, role, agent, task, run, runEvent, approval, loop);
    }

    private sealed record SeededProject(
        Project Project,
        Role Role,
        AgentInstance Agent,
        TaskItem Task,
        Run? Run,
        RunEvent? RunEvent,
        Approval? Approval,
        ProjectLoop? Loop);

    private sealed class EmptyOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "test", null));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedActiveSessionsClient(params OpenCodeSessionInfo[] sessions) : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "test", null));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>(sessions);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Runs a mutation once, when the delete's OpenCode preflight queries sessions.</summary>
    private sealed class MutatingOpenCodeClient(Action onGetActiveSessions) : IOpenCodeClient
    {
        private int _mutated;

        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "test", null));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _mutated, 1) == 0)
            {
                onGetActiveSessions();
            }

            return Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);
        }

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingOpenCodeRunApi : IOpenCodeRunApi
    {
        public List<string> InterruptedSessionIds { get; } = [];

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            InterruptedSessionIds.Add(sessionId);
            return Task.CompletedTask;
        }
    }
}
