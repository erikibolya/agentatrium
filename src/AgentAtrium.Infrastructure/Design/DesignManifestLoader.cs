using System.Text;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Design;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>One validated manifest variant with repository- and disk-relative paths resolved.</summary>
internal sealed record DesignManifestEntry(
    string Id,
    string Name,
    string Rationale,
    string? ComponentPath,
    string? ComponentFullPath,
    string? ComponentSource,
    string? HtmlPath,
    string? HtmlFullPath,
    string? HtmlSource,
    string? CssPath,
    string? CssFullPath,
    string? CssSource);

/// <summary>The validated manifest and its entries.</summary>
internal sealed record DesignManifestLoadResult(
    DesignManifest? Manifest,
    string StudyFolder,
    IReadOnlyList<DesignManifestEntry> Entries,
    IReadOnlyList<DesignValidationIssue> Issues)
{
    public bool Succeeded => Issues.Count == 0 && Manifest is not null;
}

/// <summary>
/// Shared manifest and allowed-path validation for every adapter. The Designer owns one folder
/// below <c>Components/DesignLab</c>; the manifest may reference only files inside it and every
/// reference is proven relative, non-symlinked and below the size caps.
/// </summary>
internal static class DesignManifestLoader
{
    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxComponentBytes = 256 * 1024;
    internal const int MaxNameLength = 200;
    internal const int MaxRationaleLength = 2000;

    private static readonly Regex VariantIdPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static DesignManifestLoadResult Load(
        DesignValidationContext context,
        DesignStudioOptions options,
        bool requireManifestStudy,
        string? defaultKind = null)
    {
        var issues = new List<DesignValidationIssue>();
        var studyFolder = DesignStudioLayout.StudyFolder(context.StudyId);
        var worktree = Path.GetFullPath(context.WorktreePath);

        // The design run may only change files below its own Design Lab folder. This is the
        // contract that keeps production pages, services, migrations and configuration untouched.
        foreach (var changedPath in context.ChangedPaths)
        {
            if (!DesignStudioLayout.IsAllowedChangedPath(changedPath, context.StudyId))
            {
                issues.Add(new DesignValidationIssue(
                    "path_not_allowed",
                    $"The design run changed '{changedPath}', which is outside the allowed folder '{studyFolder}/'. A design task may only write inside its Design Lab folder."));
            }
        }

        if (!DesignPathPolicy.TryResolveUnderRoot(worktree, DesignStudioLayout.ManifestPath(context.StudyId), out var manifestPath))
        {
            return Failed(studyFolder, issues);
        }

        if (!File.Exists(manifestPath))
        {
            issues.Add(new DesignValidationIssue(
                "manifest_missing",
                $"The study folder '{studyFolder}' has no {DesignStudioLayout.ManifestFileName}. Add a manifest that lists the variants."));
            return Failed(studyFolder, issues);
        }

        if (DesignPathPolicy.IsReparsePoint(manifestPath))
        {
            issues.Add(new DesignValidationIssue(
                "symlink_rejected",
                $"The manifest '{studyFolder}/{DesignStudioLayout.ManifestFileName}' is a symlink; design files must be real files inside the study folder."));
            return Failed(studyFolder, issues);
        }

        var manifestBytes = new FileInfo(manifestPath).Length;
        if (manifestBytes > MaxManifestBytes)
        {
            issues.Add(new DesignValidationIssue(
                "size_cap",
                $"The manifest is {manifestBytes} bytes; the limit is {MaxManifestBytes} bytes."));
            return Failed(studyFolder, issues);
        }

        string manifestText;
        try
        {
            manifestText = File.ReadAllText(manifestPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new DesignValidationIssue("manifest_unreadable", $"The manifest could not be read: {ex.Message}"));
            return Failed(studyFolder, issues);
        }

        var manifest = DesignManifest.TryRead(manifestText, out var jsonError);
        if (manifest is null)
        {
            issues.Add(new DesignValidationIssue("manifest_invalid", jsonError ?? "The manifest is invalid."));
            return Failed(studyFolder, issues);
        }

        if (requireManifestStudy &&
            !string.Equals(manifest.Study, context.StudyId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(manifest.Study, DesignStudioLayout.StudyFolderSegment(context.StudyId), StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new DesignValidationIssue(
                "manifest_study_mismatch",
                $"The manifest study '{manifest.Study}' does not match this study ('{context.StudyId:N}')."));
        }

        if (manifest.Variants.Count == 0)
        {
            issues.Add(new DesignValidationIssue("variant_missing", "The manifest lists no variants."));
        }

        if (manifest.Variants.Count > Math.Max(1, options.VariantCount))
        {
            issues.Add(new DesignValidationIssue(
                "variant_limit",
                $"The manifest lists {manifest.Variants.Count} variants; a round holds at most {options.VariantCount}."));
        }

        var entries = new List<DesignManifestEntry>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var variant in manifest.Variants)
        {
            var id = variant.Id?.Trim() ?? string.Empty;
            if (!VariantIdPattern.IsMatch(id))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_id_invalid",
                    $"Variant id '{id}' is invalid; use 1-40 letters, digits, '-' or '_' starting with a letter or digit."));
                continue;
            }

            if (!seenIds.Add(id))
            {
                issues.Add(new DesignValidationIssue("variant_id_duplicate", $"Variant id '{id}' appears more than once."));
                continue;
            }

            var name = variant.Name?.Trim() ?? string.Empty;
            if (name.Length is 0 or > MaxNameLength)
            {
                issues.Add(new DesignValidationIssue(
                    "variant_name_invalid",
                    $"Variant '{id}' needs a name of 1-{MaxNameLength} characters."));
                continue;
            }

            var rationale = variant.Rationale?.Trim() ?? string.Empty;
            if (rationale.Length > MaxRationaleLength)
            {
                issues.Add(new DesignValidationIssue(
                    "variant_rationale_invalid",
                    $"Variant '{id}' rationale is longer than {MaxRationaleLength} characters."));
            }

            var kind = string.IsNullOrWhiteSpace(manifest.Kind)
                ? defaultKind ?? options.Adapter
                : manifest.Kind.Trim();
            if (string.Equals(kind, DesignStudioOptions.StaticHtmlAdapterKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveStudyFile(
                        worktree,
                        context.StudyId,
                        variant.Html,
                        requireRazor: false,
                        options.MaxHtmlBytes,
                        out var htmlPath,
                        out var htmlFull,
                        out var htmlSource,
                        out var htmlIssue))
                {
                    issues.Add(htmlIssue!);
                    continue;
                }

                string? cssPath = null;
                string? cssFull = null;
                string? cssSource = null;
                if (!string.IsNullOrWhiteSpace(variant.Css)
                    && !TryResolveStudyFile(
                        worktree,
                        context.StudyId,
                        variant.Css,
                        requireRazor: false,
                        options.MaxCssBytes,
                        out cssPath,
                        out cssFull,
                        out cssSource,
                        out var cssIssue))
                {
                    issues.Add(cssIssue!);
                    continue;
                }

                entries.Add(new DesignManifestEntry(
                    id,
                    name,
                    rationale,
                    null,
                    null,
                    null,
                    htmlPath,
                    htmlFull,
                    htmlSource,
                    cssPath,
                    cssFull,
                    cssSource));
                continue;
            }

            if (!TryResolveStudyFile(
                    worktree,
                    context.StudyId,
                    variant.Component,
                    requireRazor: true,
                    MaxComponentBytes,
                    out var componentPath,
                    out var componentFull,
                    out var componentSource,
                    out var componentIssue))
            {
                issues.Add(componentIssue!);
                continue;
            }

            string? designCssPath = null;
            string? designCssFull = null;
            string? designCssSource = null;
            if (!string.IsNullOrWhiteSpace(variant.Css)
                && !TryResolveStudyFile(
                    worktree,
                    context.StudyId,
                    variant.Css,
                    requireRazor: false,
                    options.MaxCssBytes,
                    out designCssPath,
                    out designCssFull,
                    out designCssSource,
                    out var designCssIssue))
            {
                issues.Add(designCssIssue!);
                continue;
            }

            entries.Add(new DesignManifestEntry(
                id,
                name,
                rationale,
                componentPath,
                componentFull,
                componentSource,
                null,
                null,
                null,
                designCssPath,
                designCssFull,
                designCssSource));
        }

        return new DesignManifestLoadResult(manifest, studyFolder, entries, issues);
    }

    private static bool TryResolveStudyFile(
        string worktree,
        Guid studyId,
        string? manifestPath,
        bool requireRazor,
        int maxBytes,
        out string? relativePath,
        out string? fullPath,
        out string? content,
        out DesignValidationIssue? issue)
    {
        relativePath = null;
        fullPath = null;
        content = null;
        issue = null;

        var normalized = DesignStudioLayout.NormalizeComponentPath(manifestPath, studyId);
        if (normalized is null)
        {
            issue = new DesignValidationIssue(
                "path_invalid",
                $"The manifest path '{manifestPath}' is empty or escapes the study folder.");
            return false;
        }

        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        if (!normalized.StartsWith(studyFolder + "/", StringComparison.OrdinalIgnoreCase))
        {
            issue = new DesignValidationIssue(
                "path_not_allowed",
                $"The manifest path '{normalized}' is outside the allowed folder '{studyFolder}/'.");
            return false;
        }

        if (requireRazor && !normalized.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
        {
            issue = new DesignValidationIssue(
                "component_not_razor",
                $"The component path '{normalized}' must point at a .razor file.");
            return false;
        }

        if (!requireRazor && !normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            && !normalized.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
        {
            issue = new DesignValidationIssue(
                "asset_extension",
                $"The manifest path '{normalized}' must point at an .html or .css file.");
            return false;
        }

        if (!DesignPathPolicy.TryResolveUnderRoot(worktree, normalized, out var full))
        {
            issue = new DesignValidationIssue(
                "path_invalid",
                $"The manifest path '{normalized}' is not a safe relative path below the worktree.");
            return false;
        }

        if (!File.Exists(full))
        {
            issue = new DesignValidationIssue(
                "file_missing",
                $"The manifest references '{normalized}', which does not exist in the run worktree.");
            return false;
        }

        if (DesignPathPolicy.HasReparsePointOnPath(worktree, full))
        {
            issue = new DesignValidationIssue(
                "symlink_rejected",
                $"The manifest references '{normalized}', which is or passes through a symlink; design files must be real files inside the study folder.");
            return false;
        }

        var size = new FileInfo(full).Length;
        if (size > maxBytes)
        {
            issue = new DesignValidationIssue(
                "size_cap",
                $"The design file '{normalized}' is {size} bytes; the limit is {maxBytes} bytes.");
            return false;
        }

        try
        {
            relativePath = normalized;
            fullPath = full;
            content = File.ReadAllText(full, Encoding.UTF8);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issue = new DesignValidationIssue(
                "file_unreadable",
                $"The design file '{normalized}' could not be read: {ex.Message}");
            return false;
        }
    }

    private static DesignManifestLoadResult Failed(
        string studyFolder,
        List<DesignValidationIssue> issues) =>
        new(null, studyFolder, [], issues);
}
