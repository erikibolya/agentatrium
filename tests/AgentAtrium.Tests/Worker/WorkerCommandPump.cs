using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Services;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// Runs one worker's real durable command loop against the shared test database. Tests use it to
/// prove a server call crossed the worker bridge instead of running in the test process.
/// </summary>
internal static class WorkerCommandPump
{
    public static async Task RunAsync(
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
