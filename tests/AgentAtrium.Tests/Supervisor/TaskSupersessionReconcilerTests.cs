using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The post-merge superseded-task pass against real git and PostgreSQL: a task whose branch or
/// commit is already on the default branch is closed, while a task with unmerged or uncommitted
/// work stays blocked for a human.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskSupersessionReconcilerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ReconcileAfterMerge_ClosesMergedTasksAndKeepsUnmergedWorkBlocked()
    {
        using var repo = new ToyRepoFixture();
        var project = await SeedProjectAsync(repo);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);

        var mergedSucceeded = await SeedBlockedTaskAsync(
            project,
            worktrees,
            repo,
            "already merged",
            RunStatus.Succeeded,
            merge: true);
        var mergedFailed = await SeedBlockedTaskAsync(
            project,
            worktrees,
            repo,
            "merged while failed",
            RunStatus.Failed,
            merge: true);
        var unmerged = await SeedBlockedTaskAsync(
            project,
            worktrees,
            repo,
            "not merged",
            RunStatus.Succeeded,
            merge: false);
        var mergedDirty = await SeedBlockedTaskAsync(
            project,
            worktrees,
            repo,
            "merged but has uncommitted work",
            RunStatus.Succeeded,
            merge: true);
        await File.WriteAllTextAsync(
            Path.Combine(mergedDirty.WorktreePath, "uncommitted.txt"),
            "never lose me\n");

        var reconciler = CreateReconciler();
        var changes = await reconciler.ReconcileAfterMergeAsync(
            project.Id,
            Guid.NewGuid(),
            repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim(),
            ToyRepoFixture.BaseBranch);

        Assert.Contains(changes, change => change.TaskId == mergedSucceeded.TaskId);
        Assert.Contains(changes, change => change.TaskId == mergedFailed.TaskId);
        Assert.DoesNotContain(changes, change => change.TaskId == unmerged.TaskId);
        Assert.DoesNotContain(changes, change => change.TaskId == mergedDirty.TaskId);

        await using var db = Database.CreateDbContext();
        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == project.Id)
            .ToDictionaryAsync(task => task.Id);

        var done = tasks[mergedSucceeded.TaskId];
        Assert.Equal(WorkItemStatus.Done, done.Status);
        Assert.NotNull(done.CompletedAt);
        Assert.Null(done.StopReason);

        var cancelled = tasks[mergedFailed.TaskId];
        Assert.Equal(WorkItemStatus.Cancelled, cancelled.Status);
        Assert.Equal(TaskStopReason.Superseded, cancelled.StopReason);
        Assert.Contains("already on the default branch", cancelled.StopDetail, StringComparison.Ordinal);
        Assert.NotNull(cancelled.CompletedAt);

        var stillBlocked = tasks[unmerged.TaskId];
        Assert.Equal(WorkItemStatus.Blocked, stillBlocked.Status);
        Assert.Null(stillBlocked.CompletedAt);

        var dirty = tasks[mergedDirty.TaskId];
        Assert.Equal(WorkItemStatus.Blocked, dirty.Status);
        Assert.True(File.Exists(Path.Combine(mergedDirty.WorktreePath, "uncommitted.txt")));

        var events = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.Type == TaskSupersessionReconciler.EventType)
            .Select(row => row.RunId)
            .ToListAsync();
        Assert.Contains(mergedSucceeded.RunId, events);
        Assert.Contains(mergedFailed.RunId, events);
        Assert.DoesNotContain(unmerged.RunId, events);
        Assert.DoesNotContain(mergedDirty.RunId, events);
    }

    [Fact]
    public async Task ReconcileAfterMerge_WhenTheBranchWasPruned_UsesTheMergedRunCommit()
    {
        using var repo = new ToyRepoFixture();
        var project = await SeedProjectAsync(repo);
        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);

        var merged = await SeedBlockedTaskAsync(
            project,
            worktrees,
            repo,
            "branch pruned after merge",
            RunStatus.Succeeded,
            merge: true);
        await worktrees.RemoveAsync(
            new AgentAtrium.Core.Worktrees.WorktreeHandle(merged.WorktreePath, merged.BranchName, string.Empty),
            force: false);
        var deleteBranch = repo.RunGit("branch", "-D", merged.BranchName);
        Assert.True(deleteBranch.Succeeded, deleteBranch.ToString());

        var changes = await CreateReconciler().ReconcileAfterMergeAsync(
            project.Id,
            Guid.NewGuid(),
            repo.RunGit("rev-parse", ToyRepoFixture.BaseBranch).StandardOutput.Trim(),
            ToyRepoFixture.BaseBranch);

        Assert.Contains(changes, change => change.TaskId == merged.TaskId);
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == merged.TaskId);
        Assert.Equal(WorkItemStatus.Done, task.Status);
    }

    private TaskSupersessionReconciler CreateReconciler()
    {
        var factory = Database.CreateFactory();
        return new TaskSupersessionReconciler(
            factory,
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(factory, TimeProvider.System),
            TimeProvider.System,
            NullLogger<TaskSupersessionReconciler>.Instance);
    }

    private async Task<Project> SeedProjectAsync(ToyRepoFixture repo)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "supersession-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine
        };
        var role = new Role
        {
            Name = "programmer-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build one task."
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Supersession Builder",
            Initials = "SB",
            Color = "#67e8f9",
            DeskIndex = 0
        };

        await using var db = Database.CreateDbContext();
        db.AddRange(project, role, agent);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<BlockedTask> SeedBlockedTaskAsync(
        Project project,
        GitWorktreeService worktrees,
        ToyRepoFixture repo,
        string title,
        RunStatus runStatus,
        bool merge)
    {
        var task = new TaskItem
        {
            ProjectId = project.Id,
            Title = title,
            Description = title,
            AcceptanceCriteria = "The work is on the default branch.",
            Status = WorkItemStatus.Blocked,
            StopReason = TaskStopReason.ReviewMergeFailed,
            StopDetail = "Waiting for a merge that already happened.",
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3
        };

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(task);
            await db.SaveChangesAsync();
        }

        var handle = await worktrees.CreateAsync(project, task);
        var file = "merged-" + task.Id.ToString("N") + ".txt";
        await File.WriteAllTextAsync(Path.Combine(handle.Path, file), title + "\n");
        var commitSha = await worktrees.CommitAllAsync(handle, "feat: " + title);

        if (merge)
        {
            var mergeResult = repo.RunGit(
                "merge",
                "--no-ff",
                "--no-edit",
                "-m",
                "chore: merge reviewed " + handle.Branch,
                handle.Branch);
            Assert.True(mergeResult.Succeeded, mergeResult.ToString());
        }

        Guid agentId;
        await using (var db = Database.CreateDbContext())
        {
            agentId = await db.Agents
                .Where(agent => agent.ProjectId == project.Id)
                .Select(agent => agent.Id)
                .FirstAsync();
        }

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agentId,
            Status = runStatus,
            Attempt = 1,
            WorktreePath = handle.Path,
            BranchName = handle.Branch,
            CommitSha = commitSha,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Summary = title
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(run);
            await db.SaveChangesAsync();
        }

        return new BlockedTask(task.Id, run.Id, handle.Path, handle.Branch);
    }

    private sealed record BlockedTask(
        Guid TaskId,
        Guid RunId,
        string WorktreePath,
        string BranchName);
}
