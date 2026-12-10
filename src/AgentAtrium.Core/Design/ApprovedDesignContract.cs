namespace AgentAtrium.Core.Design;

/// <summary>
/// The frozen contract an approved design variant hands to its implementation task. The builder
/// and the reviewer read the same record, so the implementation cannot silently drift from the
/// variant a human approved.
/// </summary>
public sealed record ApprovedDesignContract(
    Guid StudyId,
    string StudyTitle,
    Guid VariantId,
    string VariantName,
    string VariantRationale,
    string? ComponentPath,
    string ContentHash,
    string ReferencePath,
    string? BaseBranch,
    string? BaseCommit)
{
    /// <summary>
    /// The Design Lab prefix that must not appear in the final implementation tree. The reviewer
    /// rejects a tree that still contains it; the builder is told to remove the wrapper and every
    /// unselected variant.
    /// </summary>
    public const string DesignLabDiffPrefix = "Components/DesignLab/";
}

/// <summary>
/// The one place the implementation worktree exposes the approved variant. It is ignored by git,
/// so it is a reference for the builder, never part of the final diff.
/// </summary>
public static class ApprovedDesignLayout
{
    /// <summary>The repository-relative reference folder inside the implementation worktree.</summary>
    public const string Directory = ".atrium/design/approved";

    public const string ComponentDirectory = "component";
    public const string HtmlFileName = "index.html";
    public const string CssFileName = "app.css";
    public const string ManifestFileName = "manifest.json";
    public const string HashFileName = "content-hash.txt";

    /// <summary>
    /// Builds the reference folder path below a worktree, using the separator the worktree path
    /// already uses. The path may belong to another machine, so the host separator is not used.
    /// </summary>
    public static string PathUnder(string worktreePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);

        var separator = worktreePath.Contains('\\')
            ? '\\'
            : worktreePath.Contains('/')
                ? '/'
                : Path.DirectorySeparatorChar;

        return worktreePath.TrimEnd('/', '\\')
            + separator
            + ".atrium"
            + separator
            + "design"
            + separator
            + "approved";
    }
}

/// <summary>One file the approved-design materializer writes into the implementation worktree.</summary>
public sealed record ApprovedDesignFile(string RelativePath, byte[] Content);

/// <summary>The materialized reference copy the executor offers to the implementation prompt.</summary>
public sealed record ApprovedDesignMaterial(
    ApprovedDesignContract Contract,
    IReadOnlyList<string> Files);
