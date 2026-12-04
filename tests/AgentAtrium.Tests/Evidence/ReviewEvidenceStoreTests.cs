using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Evidence;

/// <summary>
/// The screenshot evidence store against a real git repository: the builder folder is ignored,
/// the durable copy carries the manifest captions, and a request can never escape the run folder.
/// It also proves that a worker-owned run is captured through the worker transport and that the
/// app never creates or reads the worker's host worktree path.
/// </summary>
public sealed class ReviewEvidenceStoreTests
{
    [Fact]
    public async Task PrepareAsync_CreatesASelfIgnoringEvidenceFolderForALocalRun()
    {
        using var repo = new ToyRepoFixture();
        using var root = new TestRoot();
        var store = CreateStore(root);

        var path = await store.PrepareAsync(repo.Path, workerId: null);

        Assert.Equal(Path.Combine(repo.Path, ".agentatrium", "evidence"), path);
        Assert.True(Directory.Exists(path));
        Assert.Equal("*\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, ".agentatrium", ".gitignore")));

        await File.WriteAllBytesAsync(Path.Combine(path, "office.png"), [1, 2, 3]);
        Assert.True(
            string.IsNullOrWhiteSpace(repo.RunGit("status", "--porcelain").StandardOutput),
            "Visual evidence must never make the worktree dirty.");
    }

    [Fact]
    public async Task CaptureAsync_CopiesImagesAndNormalizesTheManifestCaptions()
    {
        using var repo = new ToyRepoFixture();
        using var root = new TestRoot();
        var store = CreateStore(root);
        var worktree = Path.Combine(repo.Path, "worktree");
        var evidence = await store.PrepareAsync(worktree, workerId: null);

        await File.WriteAllBytesAsync(Path.Combine(evidence, "office-1440.png"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "board.webp"), [4, 5]);
        await File.WriteAllTextAsync(
            Path.Combine(evidence, ReviewEvidenceStore.ManifestFileName),
            Manifest(
                ("office-1440.png", "Office at 1440 px", "Larger sidebar and readable names."),
                ("board.webp", "Board", "New palette.")));

        var run = new Run { WorktreePath = worktree };

        var capture = await store.CaptureAsync(run);

        Assert.Null(capture.Warning);
        Assert.Equal(2, capture.Screenshots.Count);
        Assert.Equal("Office at 1440 px", capture.Screenshots[0].Title);
        Assert.Equal("Larger sidebar and readable names.", capture.Screenshots[0].Caption);
        Assert.Equal("image/png", capture.Screenshots[0].ContentType);
        Assert.Equal("Board", capture.Screenshots[1].Title);
        Assert.Equal("image/webp", capture.Screenshots[1].ContentType);

        var durable = Path.Combine(root.Path, run.Id.ToString("N"));
        Assert.True(File.Exists(Path.Combine(durable, capture.Screenshots[0].FileName)));
        Assert.True(File.Exists(Path.Combine(durable, ReviewEvidenceStore.ManifestFileName)));

        var listed = await store.ListAsync(run.Id);
        Assert.Equal(capture.Screenshots, listed);

        var opened = await store.OpenAsync(run.Id, capture.Screenshots[0].FileName);
        Assert.NotNull(opened);
        Assert.Equal("image/png", opened!.ContentType);
        Assert.True(File.Exists(opened.Path));
    }

    [Fact]
    public async Task RemoteRun_PreparesAndCapturesOnTheWorkerWithoutTouchingItsHostPath()
    {
        // The worktree below is a real local directory only as a stand-in for the worker. Old code
        // created '<worktree>/.agentatrium/evidence' here on the app host; the fix must not.
        using var repo = new ToyRepoFixture();
        using var root = new TestRoot();
        var workerId = Guid.NewGuid();
        var workerWorktree = Path.Combine(repo.Path, "worker-worktree");
        Directory.CreateDirectory(workerWorktree);
        var transport = new FakeWorkerEvidenceFiles
        {
            Snapshot = new WorkerEvidenceSnapshot(
                Path.Combine(workerWorktree, ".agentatrium", "evidence"),
                Manifest(("worker-office.png", "Office from the worker", "Captured on the worker machine.")),
                [
                    new WorkerEvidenceFile("worker-office.png", Convert.ToBase64String([9, 8, 7]), 3)
                ])
        };
        var store = CreateStore(root, transport);
        var run = new Run { WorkerId = workerId, WorktreePath = workerWorktree };

        var evidencePath = await store.PrepareAsync(workerWorktree, workerId);

        Assert.Equal(Path.Combine(workerWorktree, ".agentatrium", "evidence"), evidencePath);
        Assert.Equal(1, transport.PrepareCalls);
        Assert.False(
            Directory.Exists(Path.Combine(workerWorktree, ".agentatrium")),
            "The app must never create the worker's evidence folder on its own filesystem.");

        var capture = await store.CaptureAsync(run);

        Assert.Equal(1, transport.CaptureCalls);
        var screenshot = Assert.Single(capture.Screenshots);
        Assert.Equal("Office from the worker", screenshot.Title);
        Assert.Equal("Captured on the worker machine.", screenshot.Caption);
        Assert.Equal(3, screenshot.ByteLength);
        Assert.Null(capture.Warning);

        var durable = Path.Combine(root.Path, run.Id.ToString("N"), screenshot.FileName);
        Assert.Equal([9, 8, 7], await File.ReadAllBytesAsync(durable));
        Assert.False(Directory.Exists(Path.Combine(workerWorktree, ".agentatrium")));
    }

    [Fact]
    public async Task RemoteFailure_KeepsThePreviousGalleryAndReturnsAClearWarning()
    {
        using var root = new TestRoot();
        var workerId = Guid.NewGuid();
        var transport = new FakeWorkerEvidenceFiles
        {
            Snapshot = new WorkerEvidenceSnapshot(
                "D:\\worker\\run\\.agentatrium\\evidence",
                Manifest(("before.png", "Before", "Still visible.")),
                [new WorkerEvidenceFile("before.png", Convert.ToBase64String([1]), 1)])
        };
        var store = CreateStore(root, transport);
        var run = new Run
        {
            WorkerId = workerId,
            WorktreePath = "D:\\worker\\run"
        };

        var first = await store.CaptureAsync(run);
        Assert.Single(first.Screenshots);
        Assert.Null(first.Warning);

        transport.Failure = new WorkerCommandFailedException("The worker 'erik-pc' stopped responding.");

        var second = await store.CaptureAsync(run);

        Assert.Single(second.Screenshots);
        Assert.Equal("Before", second.Screenshots[0].Title);
        Assert.NotNull(second.Warning);
        Assert.Contains("worker", second.Warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("visual evidence", second.Warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_RejectsPathTraversalAndUnknownFiles()
    {
        using var repo = new ToyRepoFixture();
        using var root = new TestRoot();
        var store = CreateStore(root);
        var worktree = Path.Combine(repo.Path, "worktree");
        var evidence = await store.PrepareAsync(worktree, workerId: null);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "ok.png"), [1]);
        var run = new Run { WorktreePath = worktree };
        await store.CaptureAsync(run);

        Assert.Null(await store.OpenAsync(run.Id, "../ok.png"));
        Assert.Null(await store.OpenAsync(run.Id, "missing.png"));
        Assert.Null(await store.OpenAsync(run.Id, "ok.txt"));
    }

    [Fact]
    public async Task CaptureAsync_WithoutEvidence_LeavesAnEmptyGalleryAndNoThrowing()
    {
        using var repo = new ToyRepoFixture();
        using var root = new TestRoot();
        var store = CreateStore(root);
        var run = new Run { WorktreePath = Path.Combine(repo.Path, "missing-worktree") };

        var capture = await store.CaptureAsync(run);

        Assert.Empty(capture.Screenshots);
        Assert.Null(capture.Warning);
        Assert.Empty(await store.ListAsync(run.Id));
    }

    private static ReviewEvidenceStore CreateStore(TestRoot root, IWorkerEvidenceFiles? workerFiles = null) =>
        new(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = root.Path }),
            workerFiles);

    private static string Manifest(params (string File, string Title, string Caption)[] items) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            items = items.Select(item => new
            {
                file = item.File,
                title = item.Title,
                caption = item.Caption
            })
        });

    private sealed class FakeWorkerEvidenceFiles : IWorkerEvidenceFiles
    {
        public int PrepareCalls { get; private set; }
        public int CaptureCalls { get; private set; }
        public WorkerEvidenceSnapshot? Snapshot { get; init; }
        public Exception? Failure { get; set; }

        public Task PrepareAsync(
            Guid workerId,
            string evidencePath,
            CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public Task<WorkerEvidenceSnapshot?> CaptureAsync(
            Guid workerId,
            string evidencePath,
            CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            return Failure is null
                ? Task.FromResult(Snapshot)
                : Task.FromException<WorkerEvidenceSnapshot?>(Failure);
        }
    }

    private sealed class TestRoot : IDisposable
    {
        public TestRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentatrium-evidence-" + Guid.NewGuid().ToString("N"));
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception)
            {
                // Best effort cleanup.
            }
        }
    }
}
