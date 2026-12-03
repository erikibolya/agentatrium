using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Evidence;

/// <summary>
/// The screenshot evidence store against a real git repository: the builder folder is ignored,
/// the durable copy carries the manifest captions, and a request can never escape the run folder.
/// </summary>
public sealed class ReviewEvidenceStoreTests
{
    [Fact]
    public async Task PrepareAsync_CreatesASelfIgnoringEvidenceFolder()
    {
        using var repo = new ToyRepoFixture();
        var store = CreateStore();

        var path = await store.PrepareAsync(repo.Path);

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
        var store = CreateStore();
        var worktree = Path.Combine(repo.Path, "worktree");
        var evidence = await store.PrepareAsync(worktree);

        await File.WriteAllBytesAsync(Path.Combine(evidence, "office-1440.png"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "board.webp"), [4, 5]);
        await File.WriteAllTextAsync(
            Path.Combine(evidence, ReviewEvidenceStore.ManifestFileName),
            """
            {
              "items": [
                { "file": "office-1440.png", "title": "Office at 1440 px", "caption": "Larger sidebar and readable names." },
                { "file": "board.webp", "title": "Board", "caption": "New palette." }
              ]
            }
            """);

        var project = new Project { RepoPath = repo.Path };
        var run = new Run { WorktreePath = worktree };

        var captured = await store.CaptureAsync(run, project);

        Assert.Equal(2, captured.Count);
        Assert.Equal("Office at 1440 px", captured[0].Title);
        Assert.Equal("Larger sidebar and readable names.", captured[0].Caption);
        Assert.Equal("image/png", captured[0].ContentType);
        Assert.Equal("Board", captured[1].Title);
        Assert.Equal("image/webp", captured[1].ContentType);

        var durable = Path.Combine(repo.Path, ".atrium", "evidence", run.Id.ToString("N"));
        Assert.True(File.Exists(Path.Combine(durable, captured[0].FileName)));
        Assert.True(File.Exists(Path.Combine(durable, ReviewEvidenceStore.ManifestFileName)));
        Assert.True(File.Exists(Path.Combine(repo.Path, ".atrium", ".gitignore")));

        var listed = await store.ListAsync(repo.Path, run.Id);
        Assert.Equal(captured, listed);

        var opened = await store.OpenAsync(repo.Path, run.Id, captured[0].FileName);
        Assert.NotNull(opened);
        Assert.Equal("image/png", opened!.ContentType);
        Assert.True(File.Exists(opened.Path));
    }

    [Fact]
    public async Task OpenAsync_RejectsPathTraversalAndUnknownFiles()
    {
        using var repo = new ToyRepoFixture();
        var store = CreateStore();
        var worktree = Path.Combine(repo.Path, "worktree");
        var evidence = await store.PrepareAsync(worktree);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "ok.png"), [1]);
        var project = new Project { RepoPath = repo.Path };
        var run = new Run { WorktreePath = worktree };
        await store.CaptureAsync(run, project);

        Assert.Null(await store.OpenAsync(repo.Path, run.Id, "../ok.png"));
        Assert.Null(await store.OpenAsync(repo.Path, run.Id, "missing.png"));
        Assert.Null(await store.OpenAsync(repo.Path, run.Id, "ok.txt"));
    }

    [Fact]
    public async Task CaptureAsync_WithoutEvidence_LeavesAnEmptyGalleryAndNoThrowing()
    {
        using var repo = new ToyRepoFixture();
        var store = CreateStore();
        var project = new Project { RepoPath = repo.Path };
        var run = new Run { WorktreePath = Path.Combine(repo.Path, "missing-worktree") };

        var captured = await store.CaptureAsync(run, project);

        Assert.Empty(captured);
        Assert.Empty(await store.ListAsync(repo.Path, run.Id));
    }

    private static ReviewEvidenceStore CreateStore() =>
        new(NullLogger<ReviewEvidenceStore>.Instance);
}
