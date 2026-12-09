using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Hosts the durable auto-boost capacity pass. The supervisor worker calls
/// <see cref="IAutoBoostScheduler.ReconcileAsync"/> on every wake and the
/// <see cref="TemporaryBoostReaper"/> calls it on its bounded interval, so an active auto boost
/// reacts to new waiting work without a human action or a process restart.
/// </summary>
/// <remarks>
/// The pass is a scoped service read through a fresh scope. A failure is logged and swallowed: an
/// unavailable database must not stop the supervisor from claiming work on its next tick, and the
/// same durable boost row is retried by the next pass.
/// </remarks>
public sealed class TemporaryBoostAutoScheduler(
    IServiceScopeFactory scopeFactory,
    ILogger<TemporaryBoostAutoScheduler> logger) : IAutoBoostScheduler
{
    public Task ReconcileAsync(CancellationToken cancellationToken = default) =>
        ReconcileAsync(TemporaryBoostActors.Supervisor, cancellationToken);

    public async Task ReconcileAsync(string actor, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<TemporaryBoostService>();
            var views = await service.ReconcileAutoAsync(actor, cancellationToken);
            foreach (var view in views)
            {
                logger.LogInformation(
                    "Auto boost {BoostId} now holds {AgentCount} externalist(s) across {RoleCount} role(s).",
                    view.Id,
                    view.GrantedAgents,
                    view.Roles.Count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The auto temporary-boost pass failed; the durable boosts retry on the next supervisor wake.");
        }
    }
}
