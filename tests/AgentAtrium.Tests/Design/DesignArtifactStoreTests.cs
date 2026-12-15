using AgentAtrium.Core.Design;
using AgentAtrium.Infrastructure.Design;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Design;

/// <summary>
/// The durable design artifact store: traversal, rooted paths, symlinks, unknown extensions and
/// oversized artifacts are rejected, and every stored variant has a SHA-256 hash.
/// </summary>
public sealed class DesignArtifactStoreTests
{
    [Fact]
    public async Task DS12_PathTraversalRootedPathsAndSymlinksAreRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "atrium-design-store", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            ArtifactRoot = root,
            MaxArtifactBytes = 5 * 1024 * 1024
        };
        var store = new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance);
        var projectId = Guid.NewGuid();
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();

        var stored = await store.SaveAsync(
            projectId,
            studyId,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                "src/AgentAtrium.Web/Components/DesignLab/StudyX/VariantA.razor",
                "<div data-design-variant=\"a\"><p>ok</p></div>",
                ".variant { color: rgb(17 24 39); }",
                "<div>ok</div>",
                []));

        Assert.Matches("^[0-9a-f]{64}$", stored.ContentHash);

        // Valid reads still work.
        var html = await store.OpenAsync(projectId, studyId, 1, variantId, "index.html");
        Assert.NotNull(html);
        Assert.Contains("data-design-variant", await File.ReadAllTextAsync(html!.Path));

        var traversal = new[]
        {
            "../index.html",
            "../../etc/passwd",
            "..\\..\\index.html",
            "/etc/passwd",
            "C:\\Windows\\win.ini",
            "assets/../../index.html",
            ".",
            ".."
        };

        foreach (var path in traversal)
        {
            Assert.Null(await store.OpenAsync(projectId, studyId, 1, variantId, path));
        }

        // An unknown extension is never served even when the file exists inside the variant folder.
        await File.WriteAllTextAsync(Path.Combine(stored.VariantDirectory, "secret.txt"), "secret");
        Assert.Null(await store.OpenAsync(projectId, studyId, 1, variantId, "secret.txt"));

        // A symlink inside the variant folder cannot expose a file outside it.
        var outside = Path.Combine(root, "outside.html");
        await File.WriteAllTextAsync(outside, "<div>outside</div>");
        var link = Path.Combine(stored.VariantDirectory, "escape.html");
        if (TryCreateFileSymlink(link, outside))
        {
            Assert.Null(await store.OpenAsync(projectId, studyId, 1, variantId, "escape.html"));
        }

        // A directory symlink is rejected even when the requested path is textually inside.
        var outsideDirectory = Path.Combine(root, "outside-directory");
        Directory.CreateDirectory(outsideDirectory);
        await File.WriteAllTextAsync(Path.Combine(outsideDirectory, "page.html"), "<div>outside</div>");
        var directoryLink = Path.Combine(stored.VariantDirectory, "linked");
        if (TryCreateDirectorySymlink(directoryLink, outsideDirectory))
        {
            Assert.Null(await store.OpenAsync(projectId, studyId, 1, variantId, "linked/page.html"));
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task DS12_SaveRejectsUnsafeHtmlAndAnOversizedVariant()
    {
        var root = Path.Combine(Path.GetTempPath(), "atrium-design-store", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            ArtifactRoot = root,
            MaxArtifactBytes = 256
        };
        var store = new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance);

        var unsafeVariant = await Assert.ThrowsAsync<DesignArtifactStoreException>(() =>
            store.SaveAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                new DesignRenderedVariant(
                    "a",
                    "Bad",
                    "Bad",
                    null,
                    "<script>alert(1)</script>",
                    ".x { color: red; }",
                    "source",
                    [])));
        Assert.Contains(unsafeVariant.Issues, issue => issue.Code == "script");
        Assert.Contains("remove it", unsafeVariant.Message, StringComparison.OrdinalIgnoreCase);

        var oversized = await Assert.ThrowsAsync<DesignArtifactStoreException>(() =>
            store.SaveAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                new DesignRenderedVariant(
                    "a",
                    "Huge",
                    "Huge",
                    null,
                    "<div>" + new string('x', 1024) + "</div>",
                    ".x { color: red; }",
                    "source",
                    [])));
        Assert.Contains("limit is 256 bytes", oversized.Message);
    }

    [Fact]
    public async Task DS12_ReconstructedPlaceholderOutputIsRejectedInsteadOfStored()
    {
        var root = Path.Combine(Path.GetTempPath(), "atrium-design-store", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            ArtifactRoot = root
        };
        var store = new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance);

        var exception = await Assert.ThrowsAsync<DesignArtifactStoreException>(() =>
            store.SaveAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                new DesignRenderedVariant(
                    "a",
                    "Compact rail",
                    "Keeps the queue visible.",
                    "src/AgentAtrium.Web/Components/DesignLab/StudyX/VariantA.razor",
                    "<div data-design-variant=\"a\"><p>Reconstructed placeholder: renderer unavailable.</p></div>",
                    ".variant { color: rgb(17 24 39); }",
                    "<section>placeholder</section>",
                    [])));

        Assert.Contains(exception.Issues, issue => issue.Code == "placeholder_output");
        Assert.Contains("placeholder", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(root, ".tmp")) && Directory.EnumerateFiles(Path.Combine(root, ".tmp")).Any());
    }

    private static bool TryCreateFileSymlink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
