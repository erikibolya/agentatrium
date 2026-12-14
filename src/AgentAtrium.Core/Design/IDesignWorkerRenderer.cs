using AgentAtrium.Core.Workers;

namespace AgentAtrium.Core.Design;

/// <summary>
/// Renders a worker-owned design run where its worktree lives. The server never opens the worker
/// path and never runs the design adapter for this run. The Web host implements this over the
/// durable worker command bridge; a host without a worker bridge fails closed.
/// </summary>
public sealed record DesignWorkerRenderRequest(
    Guid WorkerId,
    WorkerDesignRenderPayload Payload);

/// <summary>
/// The transport seam between the supervisor's design run service and a remote worker. A design
/// run whose <c>Run.WorkerId</c> is set must use this path; a server-local run keeps the adapter.
/// </summary>
public interface IDesignWorkerRenderer
{
    Task<WorkerDesignRenderResult> RenderAsync(
        DesignWorkerRenderRequest request,
        CancellationToken cancellationToken = default);
}
