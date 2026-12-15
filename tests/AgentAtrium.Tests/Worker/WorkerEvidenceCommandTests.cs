using System.Text.Json;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The worker side of visual evidence: it creates the ignored folder in its own worktree and
/// uploads the accepted images with the builder's manifest, without the server touching the path.
/// </summary>
public sealed class WorkerEvidenceCommandTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PrepareAndCapture_RunOnTheWorkerAndUploadTheManifest()
    {
        using var directory = new TemporaryDirectory();
        var worktree = Path.Combine(directory.Path, "worktree");
        Directory.CreateDirectory(worktree);
        var executor = new WorkerGitExecutor(new WorkerConfig
        {
            PathMappings = [new WorkerPathMapping("/server", directory.Path)]
        });
        var evidence = "/server/worktree/.agentatrium/evidence";

        var preparedJson = await executor.ExecuteAsync(
            WorkerCommandKinds.FilePrepareEvidence,
            JsonSerializer.Serialize(new WorkerEvidencePathRequest(evidence), JsonOptions));
        var prepared = JsonSerializer.Deserialize<WorkerEvidencePathResult>(preparedJson, JsonOptions);

        Assert.NotNull(prepared);
        Assert.Equal(
            Path.Combine(worktree, ".agentatrium", "evidence"),
            prepared!.Path);
        Assert.True(Directory.Exists(prepared.Path));
        Assert.Equal(
            "*\n",
            await File.ReadAllTextAsync(Path.Combine(worktree, ".agentatrium", ".gitignore")));

        await File.WriteAllBytesAsync(Path.Combine(prepared.Path, "office.png"), [137, 80, 78, 71]);
        await File.WriteAllTextAsync(
            Path.Combine(prepared.Path, ReviewEvidenceLimits.ManifestFileName),
            """
            {"items":[{"file":"office.png","title":"Office","caption":"New palette."}]}
            """);
        await File.WriteAllTextAsync(Path.Combine(prepared.Path, "notes.txt"), "not an image");

        var capturedJson = await executor.ExecuteAsync(
            WorkerCommandKinds.FileCaptureEvidence,
            JsonSerializer.Serialize(new WorkerEvidencePathRequest(evidence), JsonOptions));
        var snapshot = JsonSerializer.Deserialize<WorkerEvidenceSnapshot>(capturedJson, JsonOptions);

        Assert.NotNull(snapshot);
        Assert.Contains("New palette.", snapshot!.ManifestJson);
        var file = Assert.Single(snapshot.Files);
        Assert.Equal("office.png", file.FileName);
        Assert.Equal([137, 80, 78, 71], Convert.FromBase64String(file.Base64));
        Assert.Equal(4, file.ByteLength);
    }

    [Fact]
    public async Task Capture_WithoutAFolder_ReturnsAnEmptySnapshot()
    {
        using var directory = new TemporaryDirectory();
        var executor = new WorkerGitExecutor(new WorkerConfig { RepoRoot = directory.Path });
        var missing = Path.Combine(directory.Path, "missing", ".agentatrium", "evidence");

        var json = await executor.ExecuteAsync(
            WorkerCommandKinds.FileCaptureEvidence,
            JsonSerializer.Serialize(new WorkerEvidencePathRequest(missing), JsonOptions));
        var snapshot = JsonSerializer.Deserialize<WorkerEvidenceSnapshot>(json, JsonOptions);

        Assert.NotNull(snapshot);
        Assert.Empty(snapshot!.Files);
        Assert.Null(snapshot.ManifestJson);
    }

    [Fact]
    public void MaximumEvidenceSnapshot_FitsTheCompletionTransportWithAMargin()
    {
        // Five files at the per-file cap are exactly the 25 MiB total cap. The base64 transport is
        // ~33.3 MiB before the JSON envelope, above Kestrel's old 30,000,000-byte default and
        // below the raised completion limit.
        var bytes = new byte[ReviewEvidenceLimits.MaxFileBytes];
        var files = Enumerable.Range(0, 5)
            .Select(index => new WorkerEvidenceFile(
                $"capture-{index}.png",
                Convert.ToBase64String(bytes),
                bytes.Length))
            .ToArray();
        var snapshot = new WorkerEvidenceSnapshot(
            @"D:\dev\repo\.atrium\worktrees\run\.agentatrium\evidence",
            """{"items":[]}""",
            files);

        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);

        Assert.True(
            json.Length > 30_000_000,
            $"The old Kestrel limit must be exceeded by a maximum capture, but the payload was {json.Length} bytes.");
        Assert.True(
            json.Length < WorkerCommandLimits.CompletionBodyBytes,
            $"A maximum capture must fit the completion body limit with margin: {json.Length} >= {WorkerCommandLimits.CompletionBodyBytes}.");
        Assert.True(json.Length < ReviewEvidenceLimits.MaxBase64TransportBytes);
    }

    [Fact]
    public void EvidenceCommands_UseTheFileLaneAndTheEvidenceDeadline()
    {
        Assert.Equal(WorkerCommandLane.FileWrite, WorkerCommandLanes.Resolve(WorkerCommandKinds.FilePrepareEvidence));
        Assert.Equal(WorkerCommandLane.FileWrite, WorkerCommandLanes.Resolve(WorkerCommandKinds.FileCaptureEvidence));
        Assert.Equal(
            WorkerCommandTimeouts.Evidence,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.FileCaptureEvidence, "{}"));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentatrium-worker-evidence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }
    }
}
