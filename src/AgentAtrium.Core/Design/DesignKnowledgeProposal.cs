using System.Text;

namespace AgentAtrium.Core.Design;

/// <summary>
/// Builds the durable design-preference proposal written after an approval. It records the
/// approved direction, the rejected directions with their reasons and the human feedback that
/// shaped the decision. The proposal is plain project knowledge: it enters the existing knowledge
/// policy as <c>Proposed</c> and never reaches an agent prompt until a human approves it.
/// </summary>
public static class DesignKnowledgeProposal
{
    public const string Actor = "design-studio";

    /// <summary>Stable key so a re-run proposes a revision of the same direction, not a duplicate.</summary>
    public static string BuildKey(Guid studyId) => "design-direction-" + studyId.ToString("N");

    public static string BuildTitle(string studyTitle)
    {
        var trimmed = (studyTitle ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            trimmed = "Untitled study";
        }

        var title = "Design direction: " + trimmed;
        return title.Length <= 300 ? title : title[..300];
    }

    /// <summary>
    /// The proposal body: approved direction first, then rejected reasons and revision feedback.
    /// Every section is bounded so a long study cannot exceed the knowledge body cap.
    /// </summary>
    public static string BuildBody(DesignKnowledgeInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var body = new StringBuilder();
        body.AppendLine("## Approved design direction");
        body.AppendLine();
        body.AppendLine($"- Study: {Clip(inputs.StudyTitle, 300)}");
        body.AppendLine($"- Round: {inputs.Round}");
        body.AppendLine($"- Approved variant: {Clip(inputs.ApprovedVariantName, 200)}");
        body.AppendLine($"- Content hash: {inputs.ContentHash}");
        body.AppendLine();
        body.AppendLine("### Why this direction");
        body.AppendLine();
        body.AppendLine(Clip(inputs.ApprovedVariantRationale, 2000));
        body.AppendLine();

        if (!string.IsNullOrWhiteSpace(inputs.Brief))
        {
            body.AppendLine("### Brief");
            body.AppendLine();
            body.AppendLine(Clip(inputs.Brief, 4000));
            body.AppendLine();
        }

        if (inputs.RejectedDirections.Count > 0)
        {
            body.AppendLine("### Rejected directions and reasons");
            body.AppendLine();
            foreach (var rejected in inputs.RejectedDirections)
            {
                body.AppendLine("- " + Clip(rejected, 500));
            }

            body.AppendLine();
        }

        if (inputs.Feedback.Count > 0)
        {
            body.AppendLine("### Feedback that shaped the direction");
            body.AppendLine();
            foreach (var note in inputs.Feedback)
            {
                body.AppendLine("- " + Clip(note, 500));
            }

            body.AppendLine();
        }

        body.AppendLine("Human approval of this proposal makes it durable project knowledge.");
        return body.ToString().TrimEnd() + Environment.NewLine;
    }

    private static string Clip(string? value, int limit)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.Length <= limit ? normalized : normalized[..limit] + "…";
    }
}

/// <summary>The primitives the proposal body is built from; the caller reads them from the study.</summary>
public sealed record DesignKnowledgeInputs(
    string StudyTitle,
    string Brief,
    int Round,
    string ApprovedVariantName,
    string ApprovedVariantRationale,
    string ContentHash,
    IReadOnlyList<string> RejectedDirections,
    IReadOnlyList<string> Feedback);
