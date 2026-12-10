namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Renders the shared knowledge section exactly once. The section is framed as untrusted reference
/// data before any entry text appears, and the caller places it after the task and acceptance
/// criteria so it cannot redefine them. The renderer only consumes sections already bounded by
/// <see cref="KnowledgeCaps"/>; it never enlarges or reorders them.
/// </summary>
public static class KnowledgePromptLayout
{
    /// <summary>
    /// Returns the knowledge lines, or an empty list when neither scope has content. The role
    /// section is printed before the project section so a role guideline is read first.
    /// </summary>
    public static IReadOnlyList<string> Render(string? roleSection, string? projectSection)
    {
        var role = CapScope(roleSection?.Trim() ?? string.Empty, KnowledgeCaps.PerScopeBytes);
        var project = CapScope(projectSection?.Trim() ?? string.Empty, KnowledgeCaps.PerScopeBytes);

        if (role.Length == 0 && project.Length == 0)
        {
            return [];
        }

        // The service already applies the shared cap. This is the renderer's own fence so a caller
        // that hands it raw text can never blow the prompt budget or silently drop a section.
        var projectAllowance = Math.Max(0, KnowledgeCaps.TotalBytes - KnowledgeText.Utf8Length(role));
        project = CapScope(project, projectAllowance);

        var lines = new List<string>
        {
            KnowledgeCaps.Heading,
            string.Empty,
            KnowledgeCaps.Guard,
            string.Empty
        };

        if (role.Length > 0)
        {
            lines.Add(role);
            lines.Add(string.Empty);
        }

        if (project.Length > 0)
        {
            lines.Add(project);
            lines.Add(string.Empty);
        }

        return lines;
    }

    private static string CapScope(string text, int cap)
    {
        if (cap <= 0 || KnowledgeText.Utf8Length(text) <= cap)
        {
            return cap <= 0 ? string.Empty : text;
        }

        var marker = "\n" + KnowledgeCaps.TruncationMarker;
        var allowance = Math.Max(0, cap - KnowledgeText.Utf8Length(marker));
        var trimmed = KnowledgeText.TakeUtf8Prefix(text, allowance).TrimEnd();
        return trimmed.EndsWith(KnowledgeCaps.TruncationMarker, StringComparison.Ordinal)
            ? trimmed
            : trimmed + marker;
    }
}
