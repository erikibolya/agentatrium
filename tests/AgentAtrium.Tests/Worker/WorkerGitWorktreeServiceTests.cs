using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using AgentAtrium.Worker.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Worker;

/// <summary>The server routes git worktree operations to a worker that owns the local checkout.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerGitWorktreeServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task EnsureCommitMergeAndDelete_RunOnTheWorker()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var workerId = created.Worker!.Id;

        var commands = new WorkerCommandService(factory, clock);
        var remote = new WorkerGitWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            commands);
        var project = new Project
        {
            Name = "worker-git-project",
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine
        };
        var task = new TaskItem
        {
            ProjectId = project.Id,
            Title = "Worker-owned worktree",
            Description = "Create a file on the worker.",
            AcceptanceCriteria = "The worker commits the file.",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            MaxAttempts = 1
        };

        using var stop = new CancellationTokenSource();
        var worker = new WorkerGitExecutor(new WorkerConfig { PathMappings = [] });
        var loop = Task.Run(() => PumpAsync(commands, workerId, worker, stop.Token));

        try
        {
            var ensured = await remote.EnsureWithResultAsync(
                project,
                task,
                cancellationToken: CancellationToken.None,
                workerId: workerId);
            Assert.Equal(workerId, ensured.Handle.WorkerId);
            Assert.True(Directory.Exists(ensured.Handle.Path), "The worker must create a real local worktree.");

            await File.WriteAllTextAsync(
                Path.Combine(ensured.Handle.Path, "worker-owned.txt"),
                "created on the worker\n");
            var sha = await remote.CommitAllAsync(ensured.Handle, "test: worker-owned file");
            Assert.False(string.IsNullOrWhiteSpace(sha));
            Assert.Contains("worker-owned.txt", await remote.DiffStatAgainstBaseAsync(ensured.Handle));

            // A typed worker failure must stay typed on the server. The supervisor uses
            // NothingToCommit to adopt a commit the agent made itself.
            var nothing = await Assert.ThrowsAsync<WorktreeException>(
                () => remote.CommitAllAsync(ensured.Handle, "chore: nothing changed"));
            Assert.Equal(WorktreeFailureReason.NothingToCommit, nothing.Reason);

            var merge = await remote.MergeIntoDefaultBranchAsync(
                project,
                ensured.Handle.Branch,
                sha,
                cancellationToken: CancellationToken.None,
                workerId: workerId);
            Assert.False(string.IsNullOrWhiteSpace(merge.CommitSha));
            Assert.True(File.Exists(Path.Combine(repo.Path, "worker-owned.txt")));

            await remote.RemoveAsync(ensured.Handle, force: false);
            Assert.True(await remote.DeleteBranchAsync(
                project,
                ensured.Handle.Branch,
                force: true,
                cancellationToken: CancellationToken.None,
                workerId: workerId));
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
    }

    private static async Task PumpAsync(
        WorkerCommandService commands,
        Guid workerId,
        WorkerGitExecutor executor,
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
                    var result = await executor.ExecuteAsync(
                        command.Kind,
                        command.PayloadJson,
                        cancellationToken);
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
}
