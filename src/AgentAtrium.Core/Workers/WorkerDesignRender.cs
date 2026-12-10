using AgentAtrium.Core.Design;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// One worker-side design render. The server sends the worktree path it has persisted (possibly a
/// server path the worker must map), the study inputs and the exact git range it wants validated.
/// The payload carries no token, connection string or other secret; the worker path is not secret.
/// </summary>
/// <param name="WorktreePath">
/// The run worktree as stored by the server. The worker maps it through its configured
/// <c>WorkerPathMapper</c> before reading or building anything.
/// </param>
/// <param name="AdapterKey">The project-native design adapter, for example <c>blazor-static</c>.</param>
/// <param name="BaseRef">The worktree base ref the run started from.</param>
/// <param name="CommitSha">The commit the design run produced; the allowed-path diff ends here.</param>
public sealed record WorkerDesignRenderPayload(
    Guid ProjectId,
    Guid StudyId,
    string WorktreePath,
    string AdapterKey,
    int Round,
    int VariantCount,
    string? BaseRef,
    string? CommitSha,
    Guid? RunId = null,
    Guid? TaskId = null);

/// <summary>One auxiliary design file returned by the worker (currently unused by the built-in adapters).</summary>
public sealed record WorkerDesignAsset(string RelativePath, string Base64, string ContentType);

/// <summary>
/// One variant rendered where the worktree lives. The HTML and CSS travel as UTF-8 text and also
/// carry their byte counts; the hash is <see cref="DesignContentHash"/> over the same three parts
/// the artifact store persists.
/// </summary>
public sealed record WorkerDesignRenderedVariant(
    string Id,
    string Name,
    string Rationale,
    string? ComponentPath,
    string Html,
    string Css,
    string? ComponentSource,
    int HtmlBytes,
    int CssBytes,
    string ContentHash,
    IReadOnlyList<WorkerDesignAsset>? Assets = null)
{
    public DesignRenderedVariant ToRenderedVariant()
    {
        var assets = (Assets ?? [])
            .Select(asset => new DesignArtifactAsset(
                asset.RelativePath,
                Convert.FromBase64String(asset.Base64),
                asset.ContentType))
            .ToArray();

        return new DesignRenderedVariant(
            Id,
            Name,
            Rationale,
            ComponentPath,
            Html,
            Css,
            ComponentSource,
            assets);
    }

    public static WorkerDesignRenderedVariant FromRenderedVariant(DesignRenderedVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);

        return new WorkerDesignRenderedVariant(
            variant.Id,
            variant.Name,
            variant.Rationale,
            variant.ComponentPath,
            variant.Html,
            variant.Css,
            variant.ComponentSource,
            System.Text.Encoding.UTF8.GetByteCount(variant.Html),
            System.Text.Encoding.UTF8.GetByteCount(variant.Css),
            DesignContentHash.Compute(variant.Html, variant.Css, variant.ComponentSource),
            variant.Assets
                .Select(asset => new WorkerDesignAsset(
                    asset.RelativePath,
                    Convert.ToBase64String(asset.Content),
                    asset.ContentType))
                .ToArray());
    }
}

/// <summary>The stable stages reported by the worker design executor.</summary>
public static class WorkerDesignRenderStages
{
    /// <summary>The render completed and every variant is present.</summary>
    public const string Completed = "completed";

    /// <summary>The changed-path contract could not be read or proved.</summary>
    public const string ChangedPaths = "changed_paths";

    /// <summary>The requested adapter is not registered on the worker.</summary>
    public const string AdapterMissing = "adapter_missing";

    /// <summary>The manifest or a referenced design file failed validation.</summary>
    public const string Validation = "validation";

    /// <summary>The adapter or renderer process failed.</summary>
    public const string Render = "render";
}

/// <summary>
/// The worker's design render result. <see cref="Error"/> is the exact final feedback the server
/// passes to the design run failure path, already carrying the stage prefix. The worker does not
/// write artifacts or rows; the app stores the returned variants through its artifact store.
/// </summary>
public sealed record WorkerDesignRenderResult(
    bool Succeeded,
    bool InfrastructureFailure,
    string Stage,
    string? Error,
    string AdapterKey,
    DesignManifest? Manifest,
    IReadOnlyList<DesignValidationIssue> Issues,
    IReadOnlyList<WorkerDesignRenderedVariant> Variants)
{
    public static WorkerDesignRenderResult Failed(
        string stage,
        string error,
        string adapterKey,
        IReadOnlyList<DesignValidationIssue>? issues = null,
        bool infrastructure = false) =>
        new(false, infrastructure, stage, error, adapterKey, null, issues ?? [], []);

    public static WorkerDesignRenderResult Ok(
        string adapterKey,
        DesignManifest? manifest,
        IReadOnlyList<WorkerDesignRenderedVariant> variants) =>
        new(true, false, WorkerDesignRenderStages.Completed, null, adapterKey, manifest, [], variants);
}
