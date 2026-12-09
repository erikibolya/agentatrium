namespace AgentAtrium.Core.Design;

/// <summary>
/// The one definition of where design work lives. The Designer may only change files below the
/// study's Design Lab folder; the artifact store uses the same study id so the branch copy and the
/// review copy can be matched one to one.
/// </summary>
public static class DesignStudioLayout
{
    /// <summary>The repository-relative Design Lab root.</summary>
    public const string DesignLabRoot = "src/AgentAtrium.Web/Components/DesignLab";

    /// <summary>The repository-relative Web project root the manifest paths are relative to.</summary>
    public const string WebProjectRoot = "src/AgentAtrium.Web";

    /// <summary>The Blazor project file the renderer builds.</summary>
    public const string WebProjectFile = "src/AgentAtrium.Web/AgentAtrium.Web.csproj";

    /// <summary>
    /// The Tailwind input the renderer rebuilds for every render. It scans the real Web project,
    /// including the study's Design Lab components, so a class used only by a new variant exists
    /// in the rendered stylesheet.
    /// </summary>
    public const string WebStylesheetSource = "web/src/app.css";

    /// <summary>Companion manifest file name inside the study folder.</summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>
    /// A C#-safe folder segment. Razor namespaces cannot start a segment with a digit, so the
    /// segment starts with <c>Study</c> and keeps the first eight characters of the study id.
    /// </summary>
    public static string StudyFolderSegment(Guid studyId) =>
        "Study" + studyId.ToString("N")[..8];

    /// <summary>Repository-relative study folder, for example <c>src/.../DesignLab/Study5e52d6d5</c>.</summary>
    public static string StudyFolder(Guid studyId) =>
        DesignLabRoot + "/" + StudyFolderSegment(studyId);

    /// <summary>Repository-relative manifest path inside the study folder.</summary>
    public static string ManifestPath(Guid studyId) =>
        StudyFolder(studyId) + "/" + ManifestFileName;

    /// <summary>
    /// True when a changed repository path stays inside the study's Design Lab folder. The design
    /// task may add, edit or remove only files under that folder.
    /// </summary>
    public static bool IsAllowedChangedPath(string? changedPath, Guid studyId)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
        {
            return false;
        }

        var normalized = changedPath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("../", StringComparison.Ordinal)
            || normalized.Contains("/..", StringComparison.Ordinal))
        {
            return false;
        }

        var folder = StudyFolder(studyId);
        return normalized.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalizes a manifest component path to the repository-relative form used by git and the
    /// renderer. The manifest may use the Web-project-relative form from the design contract
    /// (<c>Components/DesignLab/Study.../VariantA.razor</c>) or a file name inside the study folder.
    /// </summary>
    public static string? NormalizeComponentPath(string? componentPath, Guid studyId)
    {
        if (string.IsNullOrWhiteSpace(componentPath))
        {
            return null;
        }

        var normalized = componentPath.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0 || normalized.Contains("../", StringComparison.Ordinal))
        {
            return null;
        }

        if (!normalized.StartsWith(WebProjectRoot + "/", StringComparison.OrdinalIgnoreCase)
            && !normalized.StartsWith("Components/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = StudyFolder(studyId) + "/" + normalized;
        }
        else if (!normalized.StartsWith(WebProjectRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = WebProjectRoot + "/" + normalized;
        }

        return normalized;
    }

    /// <summary>Artifact-store-relative HTML path of one rendered variant.</summary>
    public static string VariantRenderPath(Guid projectId, Guid studyId, int round, Guid variantId) =>
        VariantDirectoryPath(projectId, studyId, round, variantId) + "/index.html";

    /// <summary>Artifact-store-relative stylesheet path of one rendered variant.</summary>
    public static string VariantCssPath(Guid projectId, Guid studyId, int round, Guid variantId) =>
        VariantDirectoryPath(projectId, studyId, round, variantId) + "/app.css";

    /// <summary>Artifact-store-relative folder of one rendered variant.</summary>
    public static string VariantDirectoryPath(Guid projectId, Guid studyId, int round, Guid variantId) =>
        $"{projectId:N}/{studyId:N}/{round}/{variantId:N}";
}
