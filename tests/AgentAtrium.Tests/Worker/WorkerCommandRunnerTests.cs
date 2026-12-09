using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using AgentAtrium.Worker.Core;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The server's generic command runner must send a worker-backed project's shared-checkout
/// commands to that project's worker. A server-local fallback can read a missing or different
/// clone; the review merge guard depends on this path for its default-branch head.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerCommandRunnerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ProjectCheckoutCommand_RunsOnTheProjectWorker()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var worker = await CreateOnlineWorkerAsync(factory, "runner-project-worker");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Projects.Add(new Project
            {
                Name = "runner-project-" + Guid.NewGuid().ToString("N"),
                RepoPath = repo.Path,
                DefaultBranch = ToyRepoFixture.BaseBranch,
                DefaultWorkerId = worker.Id,
                VerifyCommand = repo.WorktreeVerifyCommandLine
            });
            await db.SaveChangesAsync();
        }

        var commands = new WorkerCommandService(
            factory,
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(factory));
        using var stop = new CancellationTokenSource();
        var executor = new WorkerGitExecutor(new WorkerConfig { PathMappings = [] });
        var loop = Task.Run(() => WorkerCommandPump.RunAsync(commands, worker.Id, executor, stop.Token));

        try
        {
            var runner = new WorkerCommandRunner(factory, commands, new ProcessCommandRunner());
            var expected = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
            var result = await runner.RunAsync(
                $"git rev-parse --verify \"refs/heads/{ToyRepoFixture.BaseBranch}\"",
                repo.Path,
                TimeSpan.FromSeconds(30),
                environment: null,
                CancellationToken.None);

            Assert.True(result.Succeeded, result.Stderr);
            Assert.Equal(expected, result.Stdout.Trim());

            await using var db = await factory.CreateDbContextAsync();
            var command = await db.WorkerCommands.AsNoTracking()
                .SingleAsync(row => row.WorkerId == worker.Id);
            Assert.Equal(WorkerCommandKinds.CommandRun, command.Kind);
            var payload = JsonSerializer.Deserialize<WorkerProcessRequest>(
                command.PayloadJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(payload);
            Assert.Equal(repo.Path, payload.WorkingDirectory);
            Assert.Equal(WorkerCommandStatus.Completed, command.Status);
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
    }

    [Fact]
    public async Task UnownedDirectory_StillRunsOnTheServer()
    {
        using var repo = new ToyRepoFixture();
        var factory = Database.CreateFactory();
        var commands = new WorkerCommandService(
            factory,
            TimeProvider.System,
            new PlatformMaintenanceAuditStore(factory));
        var runner = new WorkerCommandRunner(factory, commands, new ProcessCommandRunner());

        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunAsync(
            "git rev-parse --verify HEAD",
            repo.Path,
            TimeSpan.FromSeconds(10),
            environment: null,
            bounded.Token);

        Assert.True(result.Succeeded, result.Stderr);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Empty(await db.WorkerCommands.AsNoTracking().ToListAsync());
    }

    private static async Task<WorkerNode> CreateOnlineWorkerAsync(
        IDbContextFactory<AtriumDbContext> factory,
        string name)
    {
        var worker = new WorkerNode
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            TokenHash = new string('a', 64),
            LastSeenAt = DateTimeOffset.UtcNow
        };

        await using var db = await factory.CreateDbContextAsync();
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }
}
