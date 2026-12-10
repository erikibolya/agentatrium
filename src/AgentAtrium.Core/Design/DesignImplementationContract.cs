namespace AgentAtrium.Core.Design;

/// <summary>
/// The deterministic text of the implementation task an approved design creates. The description
/// names the approved variant and the reference copy; the acceptance criteria require real data,
/// the project verify command, a screenshot comparison and a final tree without Design Lab files.
/// </summary>
public static class DesignImplementationContract
{
    /// <summary>The title prefix of every implementation task created by an approval.</summary>
    public const string TitlePrefix = "Implement approved design: ";

    public static string BuildTitle(string studyTitle) =>
        TitlePrefix + (string.IsNullOrWhiteSpace(studyTitle) ? "(untitled study)" : studyTitle.Trim());

    public static string BuildDescription(
        string studyTitle,
        string brief,
        string variantName,
        string variantRationale,
        string? componentPath,
        string contentHash,
        string referencePath)
    {
        var lines = new List<string>
        {
            "This task implements one approved Design Studio variant. The approved component is the starting point; reuse its structure and Tailwind classes and integrate it into the real page.",
            string.Empty,
            "## Approved variant",
            string.Empty,
            "- Study: " + (string.IsNullOrWhiteSpace(studyTitle) ? "(untitled study)" : studyTitle.Trim()),
            "- Variant: " + (string.IsNullOrWhiteSpace(variantName) ? "(unnamed variant)" : variantName.Trim()),
            "- Rationale: " + (string.IsNullOrWhiteSpace(variantRationale) ? "(not recorded)" : variantRationale.Trim()),
            "- Component on the design branch: " + (string.IsNullOrWhiteSpace(componentPath) ? "(not recorded)" : componentPath),
            "- Approved content hash: " + contentHash,
            "- Reference copy: " + referencePath + " (" + ApprovedDesignLayout.ComponentDirectory + ", " +
                ApprovedDesignLayout.HtmlFileName + ", " + ApprovedDesignLayout.CssFileName + ", " +
                ApprovedDesignLayout.ManifestFileName + ", " + ApprovedDesignLayout.HashFileName + ")",
            string.Empty,
            "## Requirements",
            string.Empty,
            "- Integrate the approved variant into the real page with the real data, bindings and services. The variant's mock values are references, not a substitute for production data.",
            "- Remove the Design Lab wrapper and every unselected variant. The final diff must not contain any file under `" +
                DesignStudioLayout.DesignLabRoot + "/`.",
            "- Keep the approved visual direction. A deliberate visual departure must be called out in the run summary.",
            string.Empty,
            "## Design brief",
            string.Empty,
            string.IsNullOrWhiteSpace(brief) ? "(not provided)" : brief.Trim()
        };

        return string.Join("\n", lines);
    }

    public static string BuildAcceptanceCriteria(string? verifyCommand)
    {
        var verify = string.IsNullOrWhiteSpace(verifyCommand)
            ? "Run the project build and tests before reporting done."
            : $"Run `{verifyCommand.Trim()}` in the worktree and make it pass.";

        return string.Join("\n",
        [
            "- The implementation uses the real page data, bindings and services rather than the variant's mock values.",
            "- The approved variant's structure and Tailwind classes are reused; a visual departure is explained.",
            "- The Design Lab wrapper and every unselected variant are removed; the final diff contains no files under `src/AgentAtrium.Web/Components/DesignLab/`.",
            "- " + verify,
            "- Capture at least one screenshot of the changed view and compare it with the approved variant in the run summary."
        ]);
    }
}
