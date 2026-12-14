using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Runs once at app startup. A new container resumes the project loops the previous container
/// paused for a deployment and marks the durable drain Resumed, so the deployer can observe a
/// healthy, honestly resumed app.
/// </summary>
public sealed class MaintenanceStartupService(
    MaintenanceCoordinator coordinator,
    ILogger<MaintenanceStartupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await coordinator.RecoverAfterRestartAsync(cancellationToken);
            logger.LogInformation(
                "Deployment drain startup check: state {State}, {ActiveRuns} active run(s), {Reviews} reviewer session(s), {DecisionClaims} review decision(s), {WorkerCommands} live worker command(s).",
                status.State,
                status.ActiveRunCount,
                status.ReviewerSessionCount,
                status.DecisionClaimCount,
                status.WorkerCommandCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Failing to resume must not take the host down; the loops stay paused and a human or
            // the deployer can call POST /api/maintenance/resume once the database is reachable.
            logger.LogError(
                ex,
                "Could not recover a deployment drain at startup; paused loops stay paused until an explicit resume.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
