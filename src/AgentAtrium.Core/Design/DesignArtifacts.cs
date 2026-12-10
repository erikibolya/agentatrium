namespace AgentAtrium.Core.Design;

/// <summary>One auxiliary file rendered next to a variant (image, font, extra stylesheet).</summary>
public sealed record DesignArtifactAsset(string RelativePath, byte[] Content, string ContentType);

/// <summary>
/// A fully rendered variant, still in memory. The adapter has already rejected scripts, frames,
/// forms and external resources; the store applies the file, extension, count and size caps.
/// </summary>
public sealed record DesignRenderedVariant(
    string Id,
    string Name,
    string Rationale,
    string? ComponentPath,
    string Html,
    string Css,
    string? ComponentSource,
    IReadOnlyList<DesignArtifactAsset> Assets);

/// <summary>One durable variant after a successful store write.</summary>
public sealed record DesignStoredVariant(
    string RenderPath,
    string CssPath,
    string ContentHash,
    string VariantDirectory,
    long TotalBytes);

/// <summary>One artifact file served to an authorised project member.</summary>
public sealed record DesignArtifactFile(string Path, string ContentType, long Length);

/// <summary>
/// Durable, content-addressed design artifacts below <c>designs/&lt;project&gt;/&lt;study&gt;/&lt;round&gt;/&lt;variant&gt;</c>.
/// Every write and read is proven inside the store root; traversal, symlinks, unknown extensions
/// and oversized files are rejected.
/// </summary>
public interface IDesignArtifactStore
{
    /// <summary>The absolute store root, for diagnostics only.</summary>
    string RootPath { get; }

    /// <summary>
    /// Writes one variant atomically: a temporary folder is built and moved into place only when
    /// every file passed the caps. The returned hash covers the HTML, the CSS and the component
    /// source.
    /// </summary>
    Task<DesignStoredVariant> SaveAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        DesignRenderedVariant variant,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens one stored file for a project member. Returns null for a missing file, a traversal,
    /// a symlink, an unknown extension or a file above the cap.
    /// </summary>
    Task<DesignArtifactFile?> OpenAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one stored file without the preview extension allowlist. This is how the handoff
    /// copies the stored component source, which has a source extension the preview endpoint never
    /// serves. Path safety, symlink rejection and the artifact size cap still apply.
    /// </summary>
    Task<byte[]?> ReadRawAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        string relativePath,
        CancellationToken cancellationToken = default);
}
