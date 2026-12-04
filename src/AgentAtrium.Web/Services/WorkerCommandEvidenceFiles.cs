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
    private static readonly TimeSpan Timeout = WorkerCommandTimeouts.Evidence;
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
            Timeout,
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
            Timeout,
            cancellationToken);

        return JsonSerializer.Deserialize<WorkerEvidenceSnapshot>(json, JsonOptions);
    }
}
