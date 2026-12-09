using System.Text.Json;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Reaches the builder's evidence folder on the worker that owns the run. The server enqueues one
/// worker command and receives the folder contents; it never mounts the worker checkout.
/// </summary>
public sealed class WorkerCommandEvidenceFiles(WorkerCommandService commands) : IWorkerEvidenceFiles
{
    private static readonly TimeSpan PrepareTimeout = WorkerCommandTimeouts.Evidence;

    // The capture result can be ~33 MiB of base64 JSON. The worker keeps its five-minute
    // execution deadline; the server waits two extra minutes so the post can finish.
    private static readonly TimeSpan CaptureTimeout = WorkerCommandTimeouts.EvidenceWaiter;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task PrepareAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default)
    {
        await commands.EnqueueAndWaitAsync(
            workerId,
            WorkerCommandKinds.FilePrepareEvidence,
            new WorkerEvidencePathRequest(evidencePath),
            PrepareTimeout,
            cancellationToken);
    }

    public async Task<WorkerEvidenceSnapshot?> CaptureAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default)
    {
        var json = await commands.EnqueueAndWaitAsync(
            workerId,
            WorkerCommandKinds.FileCaptureEvidence,
            new WorkerEvidencePathRequest(evidencePath),
            CaptureTimeout,
            cancellationToken);

        return JsonSerializer.Deserialize<WorkerEvidenceSnapshot>(json, JsonOptions);
    }
}
