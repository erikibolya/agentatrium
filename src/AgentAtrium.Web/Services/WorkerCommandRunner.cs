using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Processes;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Runs the project verify command on the worker that owns the run worktree, or locally when the
/// run has no worker. The working directory is the worker-local worktree path stored on the run.
/// A worker-backed project's shared checkout path is routed to the project's default worker too,
/// so project-level reads (the review merge guard's <c>git rev-parse</c>) never fall back to a
/// server-local clone that may be missing or different.
/// </summary>
public sealed class WorkerCommandRunner(
    IDbContextFactory<AtriumDbContext> factory,
    WorkerCommandService commands,
    ProcessCommandRunner local) : ICommandRunner
{
    public async Task<CommandResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var runWorkerId = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorktreePath == workingDirectory && run.WorkerId != null)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .Select(run => run.WorkerId)
            .FirstOrDefaultAsync(cancellationToken);
        var workerId = runWorkerId;
        var isRunWorktree = runWorkerId is not null;

        if (workerId is not { } id)
        {
            // A worker-backed project's shared checkout lives on its worker as well. The review
            // merge guard asks for `git rev-parse` with project.RepoPath rather than a run
            // worktree path, so match the project path too. Falling back to the server here would
            // read a different checkout (or none) and silently weaken the repeated-merge cap.
            var projectWorkerId = await db.Projects
                .AsNoTracking()
                .Where(project => project.RepoPath == workingDirectory && project.DefaultWorkerId != null)
                .OrderBy(project => project.CreatedAt)
                .Select(project => project.DefaultWorkerId)
                .FirstOrDefaultAsync(cancellationToken);

            if (projectWorkerId is not { } projectWorker)
            {
                return await local.RunAsync(
                    commandLine,
                    workingDirectory,
                    timeout,
                    environment,
                    cancellationToken);
            }

            id = projectWorker;
        }

        var timeoutMs = timeout == Timeout.InfiniteTimeSpan
            ? -1
            : (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        try
        {
            var result = await commands.EnqueueAndWaitAsync(
                id,
                WorkerCommandKinds.CommandRun,
                new WorkerProcessRequest(commandLine, workingDirectory, timeoutMs, environment)
                {
                    // Run worktrees (verify builds) must not inherit test hosts an agent session
                    // left behind. Shared checkouts and project-level reads are not swept. A run
                    // worktree command is the project's full verify suite, so the worker routes it
                    // to the separate suite lane and its 2-4 cap instead of a coding slot.
                    SweepStaleTestHosts = isRunWorktree,
                    FullTestSuite = isRunWorktree
                },
                WorkerCommandTimeouts.CommandRun(timeoutMs),
                cancellationToken);
            var process = System.Text.Json.JsonSerializer.Deserialize<WorkerProcessResult>(
                result,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return process?.ToCommandResult()
                ?? new CommandResult(-1, string.Empty, "The worker returned an empty process result.", TimeSpan.Zero, false, false);
        }
        catch (WorkerUnavailableException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, false, false, true);
        }
        catch (WorkerCommandFailedException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, false, false, true);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, true, false, true);
        }
    }
}
