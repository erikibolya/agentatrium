using AgentAtrium.Core.Queue;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The production work source: claims the next ready task of the project through the durable
/// PostgreSQL queue and hands the exact <see cref="TaskClaim"/> to the supervisor loop.
/// </summary>
/// <remarks>
/// The lease length comes from <see cref="SupervisorOptions.LeaseSeconds"/>. The queue decides
/// eligibility, priority and the attempt number; this class only maps the claim, so a task that
/// is not claimable (status, available-at, attempt budget, another claimant's lock) is reported as
/// no work and never executed.
/// </remarks>
public sealed class QueueWorkSource(
    ITaskQueue queue,
    IOptions<SupervisorOptions> options) : IWorkSource
{
    public async Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        var lease = TimeSpan.FromSeconds(options.Value.LeaseSeconds);
        var claim = await queue.TryClaimAsync(projectId, workerId, lease, cancellationToken);

        return claim is null
            ? null
            : new WorkItem(claim.TaskId, claim.ProjectId, claim.Task.Title, claim);
    }
}
