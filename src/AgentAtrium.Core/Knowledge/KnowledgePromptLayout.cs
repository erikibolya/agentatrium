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
        // The same complete-block budget the service applies: the heading, the guard and the
        // joining newlines are paid for before either section, so a caller that hands this
        // renderer raw text can never blow the 8 KB prompt budget.
        var bodyBudget = KnowledgeCaps.BodyBudgetBytes;
        var role = CapScope(
            roleSection?.Trim() ?? string.Empty,
            Math.Min(KnowledgeCaps.PerScopeBytes, bodyBudget));
        var project = CapScope(
            projectSection?.Trim() ?? string.Empty,
            Math.Min(
                KnowledgeCaps.PerScopeBytes,
                Math.Max(0, bodyBudget - KnowledgeText.Utf8Length(role))));

        if (role.Length == 0 && project.Length == 0)
        {
            return [];
        }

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
