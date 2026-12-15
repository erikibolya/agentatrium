using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using AgentAtrium.Worker.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Worker;

/// <summary>The server routes git worktree operations to a worker that owns the local checkout.</summary>
[Collection(DatabaseCollectionD.Name)]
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

        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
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
        var worker = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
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

            // The review merge guard reads the default-branch head through this exact worker
            // command. It must return the worker checkout's tip; a missing branch is null, while
            // an unreachable worker is a typed failure.
            var workerHead = await remote.ResolveBranchHeadAsync(
                project,
                project.DefaultBranch,
                CancellationToken.None,
                workerId);
            Assert.Equal(repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(), workerHead);
            Assert.Null(await remote.ResolveBranchHeadAsync(
                project,
                "no-such-branch",
                CancellationToken.None,
                workerId));

            await using (var verify = Database.CreateDbContext())
            {
                Assert.True(
                    await verify.WorkerCommands.AsNoTracking().AnyAsync(row =>
                        row.WorkerId == workerId &&
                        row.Kind == WorkerCommandKinds.GitResolveBranchHead &&
                        row.Status == WorkerCommandStatus.Completed),
                    "The branch head must be read by the worker, not the server.");
            }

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

    [Fact]
    public async Task IntegrateAndReset_RunOnTheWorkerWorktree()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("erik-pc-integration");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var workerId = created.Worker!.Id;

        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var remote = new WorkerGitWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            commands);
        var project = new Project
        {
            Name = "worker-integration-project",
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine
        };
        var task = new TaskItem
        {
            ProjectId = project.Id,
            Title = "Worker-owned merge integration",
            Description = "Integrate the default branch through the worker.",
            AcceptanceCriteria = "The worker integrates and resets the run branch.",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            MaxAttempts = 1
        };

        using var stop = new CancellationTokenSource();
        var worker = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
        var loop = Task.Run(() => PumpAsync(commands, workerId, worker, stop.Token));

        try
        {
            var ensured = await remote.EnsureWithResultAsync(
                project,
                task,
                cancellationToken: CancellationToken.None,
                workerId: workerId);

            await File.WriteAllTextAsync(Path.Combine(ensured.Handle.Path, "conflict.txt"), "run\n");
            var runSha = await remote.CommitAllAsync(ensured.Handle, "test: run change");

            await File.WriteAllTextAsync(Path.Combine(repo.Path, "conflict.txt"), "base\n");
            var runner = new ProcessCommandRunner();
            var commit = await runner.RunAsync(
                "git add conflict.txt && git commit -m \"test: base change\"",
                repo.Path,
                TimeSpan.FromSeconds(30),
                null,
                CancellationToken.None);
            Assert.True(commit.ExitCode == 0, commit.Stderr);

            var integration = await remote.IntegrateDefaultBranchAsync(
                project,
                ensured.Handle,
                runSha,
                WorktreeIntegrationStrategy.Ours);
            Assert.True(integration.Succeeded, integration.Detail);
            Assert.Equal(WorktreeIntegrationOutcome.Integrated, integration.Outcome);
            Assert.Contains("run", await File.ReadAllTextAsync(Path.Combine(ensured.Handle.Path, "conflict.txt")));

            await remote.ResetToCommitAsync(ensured.Handle, runSha);
            Assert.Equal(runSha, await remote.ResolveHeadAsync(ensured.Handle));

            await remote.RemoveAsync(ensured.Handle, force: true);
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

    [Fact]
    public async Task CheckoutInspectionAndSync_RunOnTheWorker()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("erik-pc-checkout");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var workerId = created.Worker!.Id;

        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var checkout = new WorkerProjectCheckoutService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            commands);
        var project = new Project
        {
            Name = "worker-checkout-project",
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine
        };

        using var stop = new CancellationTokenSource();
        var worker = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
        var loop = Task.Run(() => PumpAsync(commands, workerId, worker, stop.Token));

        try
        {
            var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
            repo.WriteFile("local-only.txt", "local\n");
            Assert.True(repo.Commit("chore: local integration work").Succeeded);
            repo.AddBareOrigin();
            var basePush = repo.PushToOrigin(baseSha, ToyRepoFixture.BaseBranch);
            Assert.True(basePush.Succeeded, basePush.StandardError);
            var baseFetch = repo.FetchOrigin();
            Assert.True(baseFetch.Succeeded, baseFetch.StandardError);

            var inspected = await checkout.InspectAsync(
                project,
                workerId,
                CancellationToken.None);
            Assert.Equal(ProjectCheckoutState.Ready, inspected.State);
            Assert.Equal(1, inspected.Ahead);

            var synced = await checkout.SynchronizeAsync(
                project,
                replaceStaleAutoSyncBranches: true,
                workerId,
                CancellationToken.None);

            Assert.True(synced.Succeeded, synced.Message);
            Assert.Equal(ProjectSyncOutcome.AutoSyncBranchReplaced, synced.Outcome);
            var branch = Assert.Single(synced.CreatedBranches);
            Assert.Contains(branch, synced.ActiveLocalBranches);
            Assert.Equal(
                repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(),
                repo.RunGit("rev-parse", branch).StandardOutput.Trim());
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
    }

    [Fact]
    public async Task Evidence_IsUploadedFromTheWorkerIntoTheServerStore()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("erik-pc-evidence");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var workerId = created.Worker!.Id;

        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        using var stop = new CancellationTokenSource();
        var worker = new WorkerGitExecutor(new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] });
        var loop = Task.Run(() => PumpAsync(commands, workerId, worker, stop.Token));

        try
        {
            // The worktree is worker-local. The server only ever names its path; it never opens it.
            var worktree = Path.Combine(repo.Path, "worker-evidence-worktree");
            Directory.CreateDirectory(worktree);
            var evidence = Path.Combine(worktree, ".agentatrium", "evidence");
            var transport = new WorkerCommandEvidenceFiles(commands);

            await transport.PrepareAsync(workerId, evidence);
            Assert.True(Directory.Exists(evidence), "The worker must create its own evidence folder.");
            Assert.True(File.Exists(Path.Combine(worktree, ".agentatrium", ".gitignore")));

            await File.WriteAllBytesAsync(Path.Combine(evidence, "office.png"), [137, 80, 78, 71]);
            await File.WriteAllTextAsync(
                Path.Combine(evidence, ReviewEvidenceLimits.ManifestFileName),
                """
                {"items":[{"file":"office.png","title":"Office","caption":"Captured on the worker."}]}
                """);

            var serverRoot = Path.Combine(repo.Path, "server-evidence");
            var store = new ReviewEvidenceStore(
                NullLogger<ReviewEvidenceStore>.Instance,
                Options.Create(new ReviewEvidenceOptions { RootPath = serverRoot }),
                transport);
            var run = new Run { WorkerId = workerId, WorktreePath = worktree };

            var capture = await store.CaptureAsync(run);

            Assert.Null(capture.Warning);
            var screenshot = Assert.Single(capture.Screenshots);
            Assert.Equal("Office", screenshot.Title);
            Assert.Equal("Captured on the worker.", screenshot.Caption);
            var stored = Path.Combine(serverRoot, run.Id.ToString("N"), screenshot.FileName);
            Assert.Equal([137, 80, 78, 71], await File.ReadAllBytesAsync(stored));

            // The transport row is compacted after the caller reads it; the evidence store is the
            // only durable copy of the bytes.
            await using var db = Database.CreateDbContext();
            var command = await db.WorkerCommands
                .AsNoTracking()
                .SingleAsync(row => row.Kind == WorkerCommandKinds.FileCaptureEvidence);
            Assert.Equal(WorkerCommandStatus.Completed, command.Status);
            Assert.NotNull(command.ResultJson);
            using (var receipt = JsonDocument.Parse(command.ResultJson!))
            {
                Assert.True(receipt.RootElement.GetProperty("compacted").GetBoolean());
                Assert.Contains(
                    "Evidence bytes were persisted in the server evidence store",
                    receipt.RootElement.GetProperty("note").GetString(),
                    StringComparison.Ordinal);
                Assert.Equal(1, receipt.RootElement.GetProperty("files").GetInt32());
                Assert.Equal(4, receipt.RootElement.GetProperty("bytes").GetInt64());
            }

            Assert.DoesNotContain("\"base64\"", command.ResultJson, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                command.ResultJson!.Length < 1024,
                $"The compacted receipt should be a summary, but was {command.ResultJson.Length} characters.");

            // A lost completion response can retry the original payload; the compacted receipt
            // must still answer with the idempotent ack instead of a mismatch.
            var duplicate = await commands.CompleteAsync(
                workerId,
                command.Id,
                new WorkerCommandResultRequest(true, """{"path":"retry","files":[]}""", null));
            Assert.NotNull(duplicate);
            Assert.Equal(WorkerCommandCompletionOutcome.AlreadyCompleted, duplicate!.Outcome);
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
