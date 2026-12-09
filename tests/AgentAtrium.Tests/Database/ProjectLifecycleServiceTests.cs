using System.Collections.Concurrent;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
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
/// Project deletion separates server-owned worktree paths from worker-owned ones. A worker path is
/// local to the worker and must reach the worker's git.remove without passing the server's path
/// rules; a server-owned path is still checked against this server's worktree root.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecycleServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Delete_WithAWorkerOwnedRunPath_EnqueuesTheWorkerRemoveAndDeletesEveryRow()
    {
        var now = new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var systemNow = TimeProvider.System.GetUtcNow();
        var repoPath = Path.Combine(Path.GetTempPath(), "agentatrium-w7-worker", Guid.NewGuid().ToString("N"));
        var workerPath = @"D:\dev\repo\.atrium\worktrees\x";
        var branch = "atrium/" + Guid.NewGuid().ToString("N");
        SeededLifecycleProject target;
        SeededLifecycleProject other;
        WorkerNode worker;
        WorkerCommand pending;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "worker-delete-target",
                now.AddDays(-2),
                repoPath: repoPath,
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "worker-delete-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);

            worker = NewWorker("worker-delete-owner", systemNow);
            var pendingWorker = NewWorker("worker-delete-pending", systemNow);
            db.Workers.AddRange(worker, pendingWorker);
            await db.SaveChangesAsync();

            target.ParentRun.WorkerId = worker.Id;
            target.ParentRun.WorktreePath = workerPath;
            target.ParentRun.BranchName = branch;

            pending = new WorkerCommand
            {
                WorkerId = pendingWorker.Id,
                Kind = "opencode.prompt",
                PayloadJson = $$"""{"sessionId":"{{target.ParentRun.OpenCodeSessionId}}","text":"continue"}""",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now.AddMinutes(-1)
            };
            db.WorkerCommands.Add(pending);
            await db.SaveChangesAsync();
        }

        var factory = Database.CreateFactory();
        var commands = new WorkerCommandService(factory, TimeProvider.System, new PlatformMaintenanceAuditStore(factory));
        var worktrees = new WorkerGitWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            commands);
        var service = ProjectLifecycleTestSupport.CreateService(factory, clock, worktrees: worktrees);

        using var stop = new CancellationTokenSource();
        var executed = new ConcurrentQueue<ExecutedCommand>();
        var pump = Task.Run(() => PumpAsync(commands, worker.Id, executed, stop.Token));

        ProjectDeleteResult result;
        try
        {
            result = await service.DeleteAsync(
                target.Project.Id,
                ProjectLifecycleActors.Human,
                target.Project.Name);
        }
        finally
        {
            await stop.CancelAsync();
            await pump;
        }

        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(executed, command => command.Kind == WorkerCommandKinds.GitRemove);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await verify.TaskItems.AnyAsync(task => task.ProjectId == target.Project.Id));
        Assert.False(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id || run.Id == target.ChildRun.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));

        var remove = await verify.WorkerCommands.AsNoTracking().SingleAsync(command =>
            command.WorkerId == worker.Id && command.Kind == WorkerCommandKinds.GitRemove);
        Assert.Equal(WorkerCommandStatus.Completed, remove.Status);
        using (var payload = JsonDocument.Parse(remove.PayloadJson))
        {
            var handle = payload.RootElement.GetProperty("handle");
            Assert.Equal(workerPath, handle.GetProperty("path").GetString());
            Assert.Equal(worker.Id, handle.GetProperty("workerId").GetGuid());
            Assert.True(payload.RootElement.GetProperty("force").GetBoolean());
        }

        var deleteBranch = await verify.WorkerCommands.AsNoTracking().SingleAsync(command =>
            command.WorkerId == worker.Id && command.Kind == WorkerCommandKinds.GitDeleteBranch);
        Assert.Equal(WorkerCommandStatus.Completed, deleteBranch.Status);

        var expired = await verify.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == pending.Id);
        Assert.Equal(WorkerCommandStatus.Failed, expired.Status);
        Assert.Contains("project was deleted", expired.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Delete_WithAServerOwnedPathOutsideTheWorktreeRoot_IsStillRefusedBeforeAnyChange()
    {
        var now = new DateTimeOffset(2026, 12, 4, 13, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var repoPath = Path.Combine(Path.GetTempPath(), "agentatrium-w7-root", Guid.NewGuid().ToString("N"));
        var outsidePath = Path.Combine(Path.GetTempPath(), "agentatrium-w7-outside", Guid.NewGuid().ToString("N"));
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "server-path-target",
                now.AddDays(-2),
                repoPath: repoPath,
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "server-path-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);

            target.ParentRun.WorktreePath = outsidePath;
            target.ParentRun.BranchName = "atrium/" + target.ParentTask.Id.ToString("N");
            await db.SaveChangesAsync();
        }

        var result = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .DeleteAsync(
                target.Project.Id,
                ProjectLifecycleActors.Human,
                target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.InvalidWorktreePath, result.Error);
        Assert.Contains(outsidePath, result.Message);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
        Assert.Empty(await verify.WorkerCommands.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Delete_WithARevokedWorker_ReportsCleanupFailureInsteadOfInvalidWorktreePath()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var systemNow = TimeProvider.System.GetUtcNow();
        var repoPath = Path.Combine(Path.GetTempPath(), "agentatrium-w7-revoked", Guid.NewGuid().ToString("N"));
        var workerPath = @"Z:\worker\repo\.atrium\worktrees\x";
        SeededLifecycleProject target;
        SeededLifecycleProject other;
        WorkerNode worker;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "revoked-worker-target",
                now.AddDays(-2),
                repoPath: repoPath,
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "revoked-worker-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);

            worker = NewWorker("worker-delete-revoked", systemNow);
            worker.RevokedAt = systemNow;
            db.Workers.Add(worker);
            await db.SaveChangesAsync();

            target.ParentRun.WorkerId = worker.Id;
            target.ParentRun.WorktreePath = workerPath;
            target.ParentRun.BranchName = "atrium/" + target.ParentTask.Id.ToString("N");
            await db.SaveChangesAsync();
        }

        var result = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .DeleteAsync(
                target.Project.Id,
                ProjectLifecycleActors.Human,
                target.Project.Name);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLifecycleError.CleanupFailed, result.Error);
        Assert.Contains(workerPath, result.Message);
        Assert.Contains("revoked", result.Message, StringComparison.OrdinalIgnoreCase);

        // The rows are gone as designed; the worker-owned path is reported as cleanup, never as a
        // server-side path refusal.
        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task Delete_RemovesTerminalEvidenceReceiptsForTheProjectAndKeepsAnotherProjects()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var systemNow = TimeProvider.System.GetUtcNow();
        var repoPath = Path.Combine(Path.GetTempPath(), "agentatrium-w13-evidence", Guid.NewGuid().ToString("N"));
        var targetWorktree = @"D:\dev\target\.atrium\worktrees\run";
        var otherWorktree = @"D:\dev\other\.atrium\worktrees\run";
        SeededLifecycleProject target;
        SeededLifecycleProject other;
        WorkerNode targetWorker;
        WorkerNode otherWorker;
        Guid targetEvidenceId;
        Guid otherEvidenceId;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "evidence-delete-target",
                now.AddDays(-2),
                repoPath: repoPath,
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "evidence-delete-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);

            targetWorker = NewWorker("worker-evidence-target", systemNow);
            otherWorker = NewWorker("worker-evidence-other", systemNow);
            db.Workers.AddRange(targetWorker, otherWorker);
            await db.SaveChangesAsync();

            target.ParentRun.WorkerId = targetWorker.Id;
            target.ParentRun.WorktreePath = targetWorktree;
            target.ParentRun.BranchName = "atrium/" + target.ParentTask.Id.ToString("N");
            other.ParentRun.WorkerId = otherWorker.Id;
            other.ParentRun.WorktreePath = otherWorktree;
            other.ParentRun.BranchName = "atrium/" + other.ParentTask.Id.ToString("N");

            targetEvidenceId = Guid.CreateVersion7();
            otherEvidenceId = Guid.CreateVersion7();
            db.WorkerCommands.AddRange(
                new WorkerCommand
                {
                    Id = targetEvidenceId,
                    WorkerId = targetWorker.Id,
                    Kind = WorkerCommandKinds.FileCaptureEvidence,
                    PayloadJson = JsonSerializer.Serialize(
                        new WorkerEvidencePathRequest(targetWorktree + @"\.agentatrium\evidence")),
                    Status = WorkerCommandStatus.Completed,
                    ResultJson = """{"compacted":true,"files":2}""",
                    CreatedAt = now.AddHours(-1),
                    CompletedAt = now.AddHours(-1)
                },
                new WorkerCommand
                {
                    Id = otherEvidenceId,
                    WorkerId = otherWorker.Id,
                    Kind = WorkerCommandKinds.FileCaptureEvidence,
                    PayloadJson = JsonSerializer.Serialize(
                        new WorkerEvidencePathRequest(otherWorktree + @"\.agentatrium\evidence")),
                    Status = WorkerCommandStatus.Completed,
                    ResultJson = """{"compacted":true,"files":1}""",
                    CreatedAt = now.AddHours(-1),
                    CompletedAt = now.AddHours(-1)
                });
            await db.SaveChangesAsync();
        }

        var result = await ProjectLifecycleTestSupport
            .CreateService(Database.CreateFactory(), clock)
            .DeleteAsync(
                target.Project.Id,
                ProjectLifecycleActors.Human,
                target.Project.Name,
                cleanupOptions: new ProjectCleanupOptions
                {
                    RemoveWorktrees = false,
                    DeleteBranches = false
                });

        Assert.True(result.Succeeded, result.Message);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.False(await verify.WorkerCommands.AnyAsync(command => command.Id == targetEvidenceId));
        Assert.True(await verify.WorkerCommands.AnyAsync(command => command.Id == otherEvidenceId));
    }

    private static WorkerNode NewWorker(string name, DateTimeOffset now) =>
        new()
        {
            Name = name + "-" + Guid.NewGuid().ToString("N")[..8],
            TokenHash = Guid.NewGuid().ToString("N"),
            CreatedAt = now.AddDays(-1),
            LastSeenAt = now
        };

    /// <summary>
    /// A worker double: claims the two git commands the cleanup enqueues and records the payload it
    /// was asked to execute. It never touches a filesystem.
    /// </summary>
    private static async Task PumpAsync(
        WorkerCommandService commands,
        Guid workerId,
        ConcurrentQueue<ExecutedCommand> executed,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var command = await commands.NextAsync(workerId, cancellationToken);
                if (command is null)
                {
                    await Task.Delay(20, cancellationToken);
                    continue;
                }

                try
                {
                    var result = command.Kind switch
                    {
                        WorkerCommandKinds.GitRemove => "null",
                        WorkerCommandKinds.GitDeleteBranch => "true",
                        _ => throw new InvalidOperationException(
                            $"The delete cleanup enqueued an unexpected worker command '{command.Kind}'.")
                    };

                    executed.Enqueue(new ExecutedCommand(command.Kind, command.PayloadJson));
                    await commands.CompleteAsync(
                        workerId,
                        command.Id,
                        new WorkerCommandResultRequest(true, result, null),
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await commands.CompleteAsync(
                        workerId,
                        command.Id,
                        new WorkerCommandResultRequest(false, null, WorkerCommandErrors.Encode(ex)),
                        CancellationToken.None);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The test stopped the pump.
        }
    }

    private sealed record ExecutedCommand(string Kind, string PayloadJson);
}
