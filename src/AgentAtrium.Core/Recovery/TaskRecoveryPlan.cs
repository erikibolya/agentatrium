using System.Text.Json;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Recovery;

/// <summary>One Programmer remediation task requested by a recovery plan.</summary>
public sealed record TaskRecoveryRemediation(
    string Title,
    string Role,
    string Description,
    string AcceptanceCriteria,
    int Priority,
    int MaxAttempts);

/// <summary>A validated recovery plan. R1 supplies it as a fixture; R2 will parse the triage run's output.</summary>
public sealed record TaskRecoveryPlan(
    TaskRecoveryAction Action,
    string Summary,
    string? Guidance,
    IReadOnlyList<TaskRecoveryRemediation> Remediation);

/// <summary>The parsed plan or the validation error that makes the recovery escalate.</summary>
public sealed record TaskRecoveryPlanParseResult(TaskRecoveryPlan? Plan, string? Error)
{
    public bool Succeeded => Plan is not null;

    public static TaskRecoveryPlanParseResult Success(TaskRecoveryPlan plan) => new(plan, null);

    public static TaskRecoveryPlanParseResult Failure(string error) => new(null, error);
}

/// <summary>
/// Parses and validates the one JSON plan the coordinator accepts. Every field is bounded and the
/// action/schema rules are enforced here, not by the model, so an oversized, malformed or unsafe
/// plan can never reach the retry or remediation writes.
/// </summary>
public static class TaskRecoveryPlanParser
{
    public const int MaxPlanChars = 64_000;
    public const int MaxSummaryChars = 4000;
    public const int MaxGuidanceChars = 1000;
    public const int MaxRemediationTasks = 3;
    public const int MaxTitleChars = 300;
    public const int MaxDescriptionChars = 8000;
    public const int MaxAcceptanceChars = 4000;
    public const int MinPriority = 1;
    public const int MaxPriority = 5;
    public const int MaxAttempts = 10;
    public const string ProgrammerRole = "Programmer";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };

    public static TaskRecoveryPlanParseResult Parse(string? json, Guid blockedTaskId)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return TaskRecoveryPlanParseResult.Failure("The recovery plan is empty.");
        }

        if (json.Length > MaxPlanChars)
        {
            return TaskRecoveryPlanParseResult.Failure(
                $"The recovery plan is larger than {MaxPlanChars} characters.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, DocumentOptions);
        }
        catch (JsonException ex)
        {
            return TaskRecoveryPlanParseResult.Failure($"The recovery plan is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return TaskRecoveryPlanParseResult.Failure("The recovery plan must be one JSON object.");
            }

            if (!TryReadString(root, "action", out var actionText) || string.IsNullOrWhiteSpace(actionText))
            {
                return TaskRecoveryPlanParseResult.Failure("The recovery plan has no action.");
            }

            TaskRecoveryAction action;
            switch (actionText.Trim().ToLowerInvariant())
            {
                case "retry":
                    action = TaskRecoveryAction.Retry;
                    break;
                case "remediate":
                    action = TaskRecoveryAction.Remediate;
                    break;
                case "escalate":
                    action = TaskRecoveryAction.Escalate;
                    break;
                default:
                    return TaskRecoveryPlanParseResult.Failure(
                        $"Unknown recovery action '{actionText}'; expected retry, remediate or escalate.");
            }

            if (!TryReadString(root, "summary", out var summary) || string.IsNullOrWhiteSpace(summary))
            {
                return TaskRecoveryPlanParseResult.Failure("The recovery plan has no summary.");
            }

            summary = summary.Trim();
            if (summary.Length > MaxSummaryChars)
            {
                return TaskRecoveryPlanParseResult.Failure(
                    $"The recovery summary is longer than {MaxSummaryChars} characters.");
            }

            var guidance = TryReadString(root, "guidance", out var rawGuidance) && !string.IsNullOrWhiteSpace(rawGuidance)
                ? rawGuidance.Trim()
                : null;

            if (guidance is { Length: > MaxGuidanceChars })
            {
                return TaskRecoveryPlanParseResult.Failure(
                    $"The retry guidance is longer than {MaxGuidanceChars} characters.");
            }

            var remediations = new List<TaskRecoveryRemediation>();
            if (action == TaskRecoveryAction.Retry)
            {
                if (string.IsNullOrWhiteSpace(guidance))
                {
                    return TaskRecoveryPlanParseResult.Failure("A retry plan needs guidance for the next attempt.");
                }
            }
            else if (action == TaskRecoveryAction.Remediate)
            {
                if (!root.TryGetProperty("remediation", out var remediationElement) ||
                    remediationElement.ValueKind != JsonValueKind.Array)
                {
                    return TaskRecoveryPlanParseResult.Failure(
                        "A remediate plan needs a remediation array with 1 to 3 tasks.");
                }

                var count = remediationElement.GetArrayLength();
                if (count is < 1 or > MaxRemediationTasks)
                {
                    return TaskRecoveryPlanParseResult.Failure(
                        $"A remediate plan needs 1 to {MaxRemediationTasks} remediation tasks; it has {count}.");
                }

                var ordinal = 0;
                foreach (var item in remediationElement.EnumerateArray())
                {
                    ordinal++;
                    var parsed = ParseRemediation(item, ordinal, blockedTaskId);
                    if (parsed.Error is not null)
                    {
                        return TaskRecoveryPlanParseResult.Failure(parsed.Error);
                    }

                    remediations.Add(parsed.Remediation!);
                }
            }

            return TaskRecoveryPlanParseResult.Success(
                new TaskRecoveryPlan(action, summary, guidance, remediations));
        }
    }

    private static (TaskRecoveryRemediation? Remediation, string? Error) ParseRemediation(
        JsonElement item,
        int ordinal,
        Guid blockedTaskId)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return (null, $"Remediation task {ordinal} is not a JSON object.");
        }

        if (!TryReadString(item, "title", out var title) || string.IsNullOrWhiteSpace(title))
        {
            return (null, $"Remediation task {ordinal} has no title.");
        }

        title = title.Trim();
        if (title.Length > MaxTitleChars)
        {
            return (null, $"Remediation task {ordinal} title is longer than {MaxTitleChars} characters.");
        }

        if (!TryReadString(item, "role", out var role) || string.IsNullOrWhiteSpace(role))
        {
            return (null, $"Remediation task {ordinal} has no role.");
        }

        role = role.Trim();
        if (!string.Equals(role, ProgrammerRole, StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"Remediation task {ordinal} role must be {ProgrammerRole}; '{role}' is refused.");
        }

        if (!TryReadString(item, "description", out var description) || string.IsNullOrWhiteSpace(description))
        {
            return (null, $"Remediation task {ordinal} has no description.");
        }

        description = description.Trim();
        if (description.Length > MaxDescriptionChars)
        {
            return (null, $"Remediation task {ordinal} description is longer than {MaxDescriptionChars} characters.");
        }

        if (!TryReadString(item, "acceptanceCriteria", out var acceptance) || string.IsNullOrWhiteSpace(acceptance))
        {
            return (null, $"Remediation task {ordinal} has no acceptance criteria.");
        }

        acceptance = acceptance.Trim();
        if (acceptance.Length > MaxAcceptanceChars)
        {
            return (null, $"Remediation task {ordinal} acceptance criteria is longer than {MaxAcceptanceChars} characters.");
        }

        var priority = TryReadInt(item, "priority", out var rawPriority) ? rawPriority : 3;
        if (priority is < MinPriority or > MaxPriority)
        {
            return (null, $"Remediation task {ordinal} priority must be between {MinPriority} and {MaxPriority}.");
        }

        var maxAttempts = TryReadInt(item, "maxAttempts", out var rawMaxAttempts) ? rawMaxAttempts : 3;
        if (maxAttempts is < 1 or > MaxAttempts)
        {
            return (null, $"Remediation task {ordinal} maxAttempts must be between 1 and {MaxAttempts}.");
        }

        // A plan may fix the blocked task; it may not ask the coordinator to recover the blocked
        // task as its own remediation task.
        var blockedD = blockedTaskId.ToString("D");
        var blockedN = blockedTaskId.ToString("N");
        if (Contains(description, blockedD) || Contains(description, blockedN) ||
            Contains(title, blockedD) || Contains(title, blockedN))
        {
            return (null, $"Remediation task {ordinal} refers to the blocked task itself; self-recovery is refused.");
        }

        return (new TaskRecoveryRemediation(title, ProgrammerRole, description, acceptance, priority, maxAttempts), null);
    }

    private static bool Contains(string value, string needle) =>
        value.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static bool TryReadString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadInt(JsonElement element, string name, out int value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number)
        {
            return property.TryGetInt32(out value);
        }

        value = 0;
        return false;
    }
}
