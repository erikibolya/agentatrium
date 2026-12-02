using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Processes;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Runs the project verify command on the worker that owns the run worktree, or locally when the
/// run has no worker. The working directory is the worker-local worktree path stored on the run.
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
        var workerId = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorktreePath == workingDirectory && run.WorkerId != null)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .Select(run => run.WorkerId)
            .FirstOrDefaultAsync(cancellationToken);

        if (workerId is not { } id)
        {
            return await local.RunAsync(
                commandLine,
                workingDirectory,
                timeout,
                environment,
                cancellationToken);
        }

        var timeoutMs = timeout == Timeout.InfiniteTimeSpan
            ? -1
            : (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        try
        {
            var result = await commands.EnqueueAndWaitAsync(
                id,
                WorkerCommandKinds.CommandRun,
                new WorkerProcessRequest(commandLine, workingDirectory, timeoutMs, environment),
                timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromHours(6) : timeout + TimeSpan.FromMinutes(5),
                cancellationToken);
            var process = System.Text.Json.JsonSerializer.Deserialize<WorkerProcessResult>(
                result,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return process?.ToCommandResult()
                ?? new CommandResult(-1, string.Empty, "The worker returned an empty process result.", TimeSpan.Zero, false, false);
        }
        catch (WorkerUnavailableException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, false, false);
        }
        catch (WorkerCommandFailedException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, false, false);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, true, false);
        }
    }
}
