using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Sends a worker-owned design render over the durable command bridge and waits for its result.
/// The worker does the worktree read, validation and render; this class only transports the typed
/// payload and parses the returned variants. The app stores the artifacts afterwards.
/// </summary>
public sealed class WorkerDesignRenderer(IWorkerCommandBridge bridge) : IDesignWorkerRenderer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkerDesignRenderResult> RenderAsync(
        DesignWorkerRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resultJson = await bridge.EnqueueAndWaitAsync(
            request.WorkerId,
            WorkerCommandKinds.DesignRender,
            request.Payload,
            WorkerCommandTimeouts.DesignRenderWaiter,
            cancellationToken);

        WorkerDesignRenderResult? result;
        try
        {
            result = JsonSerializer.Deserialize<WorkerDesignRenderResult>(resultJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new WorkerCommandFailedException(
                "The worker returned an unreadable design render result: " + ex.Message);
        }

        return result
            ?? throw new WorkerCommandFailedException(
                "The worker returned an empty design render result.");
    }
}
