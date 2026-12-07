using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// End-to-end lifecycle proof: archive retains every row and file, restore brings the project
/// back, and a confirmed delete removes exactly the recorded rows and workspace artifacts while
/// leaving the repository checkout and every other project intact.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecycleCleanupTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Archive_StopsTheLoopHidesTheProjectAndKeepsEveryRowAndFile_ThenRestoreReturnsIt()
    {
        var now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        using var repo = new ToyRepoFixture();
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "archive-target",
                now.AddDays(-2),
                repoPath: repo.Path,
                loopStatus: LoopStatus.Running,
                withWorktree: true,
                repo: repo);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "archive-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);
        }

        var archive = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .ArchiveAsync(target.Project.Id, ProjectLifecycleActors.Human);

        Assert.True(archive.Succeeded, archive.Message);
        Assert.Equal(now, archive.ArchivedAt);
        Assert.Equal(2, archive.Counts!.Tasks);
        Assert.Equal(2, archive.Counts.Runs);
        Assert.Equal(2, archive.Counts.RunEvents);
        Assert.Equal(2, archive.Counts.Approvals);
        Assert.Equal(1, archive.Counts.Agents);
        Assert.Equal(1, archive.Counts.Worktrees);
        Assert.Equal(1, archive.Counts.Branches);
        Assert.Equal(1, archive.Counts.EvidenceDirectories);
        Assert.Equal(1, archive.Counts.IntakeDirectories);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
            Assert.Equal(now, stored.ArchivedAt);

            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);
            Assert.Equal(LoopStopReason.StoppedByHuman, loop.StopReason);
            Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);

            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == target.ChildTask.Id));
            Assert.True(await db.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
            Assert.True(await db.Runs.AnyAsync(run => run.Id == target.ChildRun.Id));
            Assert.True(await db.RunEvents.AnyAsync(runEvent => runEvent.Id == target.ParentEvent.Id));
            Assert.True(await db.RunEvents.AnyAsync(runEvent => runEvent.Id == target.ChildEvent.Id));
            Assert.True(await db.Approvals.AnyAsync(approval => approval.Id == target.ParentApproval.Id));
            Assert.True(await db.Approvals.AnyAsync(approval => approval.Id == target.ChildApproval.Id));
            Assert.True(await db.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        }

        Assert.True(Directory.Exists(target.WorktreePath));
        Assert.True(File.Exists(Path.Combine(target.EvidenceDirectory!, "outcome.json")));
        Assert.True(File.Exists(Path.Combine(target.IntakeDirectory!, "request.md")));
        Assert.True(repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + target.BranchName).Succeeded);

        var directory = new ProjectDirectory(Database.CreateFactory());
        var listed = await directory.ListAsync();
        Assert.Equal([other.Project.Id], listed.Select(option => option.Id).ToArray());

        var snapshot = await new DashboardService(
                Database.CreateFactory(),
                new EmptyOpenCodeClient(),
                new SupervisorState(clock))
            .GetSnapshotAsync();
        Assert.NotNull(snapshot);
        Assert.Equal(other.Project.Id, snapshot.ProjectId);

        Assert.Equal(
            other.Project.Id,
            await SupervisorProjectSelector.FindProjectIdAsync(Database.CreateFactory(), default));

        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        Assert.Null(await queue.TryClaimAsync(target.Project.Id, "worker-archived", TimeSpan.FromMinutes(5)));
        Assert.Equal(0, await queue.CountReadyAsync(target.Project.Id));
        Assert.Null(await queue.GetNextReadyAtAsync(target.Project.Id));

        await using (var verify = Database.CreateDbContext())
        {
            var child = await verify.TaskItems.AsNoTracking().SingleAsync(task => task.Id == target.ChildTask.Id);
            Assert.Equal(WorkItemStatus.Ready, child.Status);
            Assert.Null(child.LeaseOwner);
        }

        var restore = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .RestoreAsync(target.Project.Id, ProjectLifecycleActors.Human);

        Assert.True(restore.Succeeded, restore.Message);

        await using (var verify = Database.CreateDbContext())
        {
            var stored = await verify.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
            Assert.Null(stored.ArchivedAt);

            var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);

            Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ChildTask.Id));
            Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        }

        Assert.True(File.Exists(Path.Combine(target.EvidenceDirectory!, "outcome.json")));
        Assert.True(File.Exists(Path.Combine(target.IntakeDirectory!, "request.md")));
        Assert.True(Directory.Exists(target.WorktreePath));

        var restored = await directory.ListAsync();
        Assert.Contains(restored, option => option.Id == target.Project.Id);
        Assert.Contains(restored, option => option.Id == other.Project.Id);
    }

    [Fact]
    public async Task Delete_RefusesAnActiveRunAndALiveLease_ThenCleanupRemovesTheProject()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject other;
        var runApi = new RecordingOpenCodeRunApi();

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "delete-blocked-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running,
                activeRun: true);
            other = await ProjectLifecycleTestSupport.SeedAsync(db, "delete-blocked-other", now.AddDays(-1));
        }

        var service = ProjectLifecycleTestSupport.CreateService(Database.CreateFactory(), clock, runApi: runApi);

        var activeRun = await service.DeleteAsync(
            target.Project.Id,
            ProjectLifecycleActors.Human,
            target.Project.Name);

        Assert.False(activeRun.Succeeded);
        Assert.Equal(ProjectLifecycleError.ActiveRun, activeRun.Error);
        Assert.Contains(target.ParentRun.Id.ToString("N")[..8], activeRun.Message);
        Assert.Contains(target.ParentTask.Title, activeRun.Message);

        await using (var db = Database.CreateDbContext())
        {
            var run = await db.Runs.SingleAsync(row => row.Id == target.ParentRun.Id);
            run.Status = RunStatus.Succeeded;
            run.EndedAt = now;
            var child = await db.TaskItems.SingleAsync(row => row.Id == target.ChildTask.Id);
            child.Status = WorkItemStatus.Running;
            child.LeaseOwner = "worker-live";
            child.LeaseUntil = now.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        var liveLease = await service.DeleteAsync(
            target.Project.Id,
            ProjectLifecycleActors.Human,
            target.Project.Name);

        Assert.False(liveLease.Succeeded);
        Assert.Equal(ProjectLifecycleError.LiveLease, liveLease.Error);
        Assert.Contains(target.ChildTask.Title, liveLease.Message);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ChildTask.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        Assert.True(await verify.ProjectLoops.AnyAsync(loop => loop.ProjectId == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));

        // The delete preflight stops the loop before it refuses live work, so a refused delete
        // never leaves a Running loop behind an untouched project.
        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == target.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);

        var cleaned = await service.DeleteAsync(
            target.Project.Id,
            ProjectLifecycleActors.Human,
            target.Project.Name,
            cleanupOptions: ProjectCleanupOptions.Full);

        Assert.True(cleaned.Succeeded, cleaned.Message);
        Assert.Contains(target.ParentRun.OpenCodeSessionId, runApi.InterruptedSessionIds);
        Assert.Contains(target.ChildRun.OpenCodeSessionId, runApi.InterruptedSessionIds);

        await using var after = Database.CreateDbContext();
        Assert.False(await after.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await after.Agents.AnyAsync(agent => agent.ProjectId == target.Project.Id));
        Assert.False(await after.TaskItems.AnyAsync(task => task.ProjectId == target.Project.Id));
        Assert.False(await after.Runs.AnyAsync(run => run.Id == target.ParentRun.Id || run.Id == target.ChildRun.Id));
        Assert.False(await after.RunEvents.AnyAsync(runEvent => runEvent.RunId == target.ParentRun.Id || runEvent.RunId == target.ChildRun.Id));
        Assert.False(await after.Approvals.AnyAsync(approval => approval.RunId == target.ParentRun.Id || approval.RunId == target.ChildRun.Id));
        Assert.False(await after.ProjectLoops.AnyAsync(row => row.ProjectId == target.Project.Id));
        Assert.True(await after.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Delete_RemovesEveryRowAndArtifactLeavesTheCheckoutAndOtherProject_AndOrphanAuditIsZero()
    {
        var now = new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        using var repo = new ToyRepoFixture();
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "delete-clean-target",
                now.AddDays(-2),
                repoPath: repo.Path,
                loopStatus: LoopStatus.Running,
                withWorktree: true,
                repo: repo);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "delete-clean-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);
        }

        var result = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .DeleteAsync(
                target.Project.Id,
                ProjectLifecycleActors.Human,
                target.Project.Name,
                cleanupOptions: ProjectCleanupOptions.Full);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, result.Removed!.Tasks);
        Assert.Equal(2, result.Removed.Runs);
        Assert.Equal(2, result.Removed.RunEvents);
        Assert.Equal(2, result.Removed.Approvals);
        Assert.Equal(1, result.Removed.Agents);
        Assert.Equal(1, result.Removed.Worktrees);
        Assert.Equal(1, result.Removed.Branches);

        Assert.False(Directory.Exists(target.WorktreePath));
        Assert.False(Directory.Exists(target.EvidenceDirectory));
        Assert.False(Directory.Exists(target.IntakeDirectory));
        Assert.False(repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + target.BranchName).Succeeded);

        // The checkout is never a delete target.
        Assert.True(Directory.Exists(repo.Path));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".git")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "README.md")));
        Assert.True(Directory.Exists(Path.Combine(repo.Path, ".atrium")));

        var orphans = await AuditOrphansAsync(target, repo);
        Assert.Empty(orphans);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == other.ParentTask.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == other.ParentRun.Id));
        Assert.True(await verify.RunEvents.AnyAsync(runEvent => runEvent.Id == other.ParentEvent.Id));
        Assert.True(await verify.Approvals.AnyAsync(approval => approval.Id == other.ParentApproval.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == other.Agent.Id));
    }

    [Fact]
    public async Task Delete_LastActiveProject_IsRefusedWithoutReplacementAndSucceedsWithOne()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject archivedReplacement;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "last-active-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            archivedReplacement = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "last-active-replacement",
                now.AddDays(-3),
                archivedAt: now.AddHours(-2),
                loopStatus: LoopStatus.Stopped);
        }

        var service = ProjectLifecycleTestSupport.CreateService(Database.CreateFactory(), clock);

        var refused = await service.DeleteAsync(
            target.Project.Id,
            ProjectLifecycleActors.Human,
            target.Project.Name);

        Assert.False(refused.Succeeded);
        Assert.Equal(ProjectLifecycleError.ReplacementRequired, refused.Error);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
            var replacement = await verify.Projects.AsNoTracking()
                .SingleAsync(project => project.Id == archivedReplacement.Project.Id);
            Assert.NotNull(replacement.ArchivedAt);
        }

        var deleted = await service.DeleteAsync(
            target.Project.Id,
            ProjectLifecycleActors.Human,
            target.Project.Name,
            replacementProjectId: archivedReplacement.Project.Id);

        Assert.True(deleted.Succeeded, deleted.Message);
        Assert.Equal(archivedReplacement.Project.Id, deleted.ReplacementProjectId);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
            Assert.True(await verify.Projects.AnyAsync(project => project.Id == archivedReplacement.Project.Id));
            var restored = await verify.Projects.AsNoTracking()
                .SingleAsync(project => project.Id == archivedReplacement.Project.Id);
            Assert.Null(restored.ArchivedAt);
            Assert.True(await verify.Projects.CountAsync() >= 1);
        }
    }

    /// <summary>
    /// One SQL and filesystem audit over every table and artifact the delete claims to remove.
    /// A non-empty list is the orphan report, naming each surviving row or path.
    /// </summary>
    private async Task<List<string>> AuditOrphansAsync(
        SeededLifecycleProject seeded,
        ToyRepoFixture repo)
    {
        var issues = new List<string>();
        var projectId = seeded.Project.Id;
        var runIds = new[] { seeded.ParentRun.Id, seeded.ChildRun.Id };
        var taskIds = new[] { seeded.ParentTask.Id, seeded.ChildTask.Id };

        await using var db = Database.CreateDbContext();

        if (await db.Projects.AnyAsync(row => row.Id == projectId))
        {
            issues.Add("Projects row survived.");
        }

        if (await db.Agents.AnyAsync(row => row.ProjectId == projectId))
        {
            issues.Add("Agents row survived.");
        }

        if (await db.TaskItems.AnyAsync(row => row.ProjectId == projectId))
        {
            issues.Add("TaskItems row survived.");
        }

        if (await db.Runs.AnyAsync(row => runIds.Contains(row.Id)))
        {
            issues.Add("Runs row survived.");
        }

        if (await db.RunEvents.AnyAsync(row => runIds.Contains(row.RunId)))
        {
            issues.Add("RunEvents row survived.");
        }

        if (await db.Approvals.AnyAsync(row => runIds.Contains(row.RunId)))
        {
            issues.Add("Approvals row survived.");
        }

        if (await db.ProjectLoops.AnyAsync(row => row.ProjectId == projectId))
        {
            issues.Add("ProjectLoops row survived.");
        }

        foreach (var taskId in taskIds)
        {
            var intake = Path.Combine(seeded.Project.RepoPath, ".atrium", "intake", taskId.ToString());
            if (Directory.Exists(intake))
            {
                issues.Add($"Intake directory survived: {intake}");
            }
        }

        foreach (var runId in runIds)
        {
            var evidence = Path.Combine(seeded.Project.RepoPath, ".atrium", "evidence", runId.ToString());
            if (Directory.Exists(evidence))
            {
                issues.Add($"Evidence directory survived: {evidence}");
            }
        }

        if (seeded.WorktreePath is not null && Directory.Exists(seeded.WorktreePath))
        {
            issues.Add($"Worktree survived: {seeded.WorktreePath}");
        }

        if (seeded.BranchName is not null &&
            repo.RunGit("show-ref", "--verify", "--quiet", "refs/heads/" + seeded.BranchName).Succeeded)
        {
            issues.Add($"Branch survived: {seeded.BranchName}");
        }

        return issues;
    }
}
