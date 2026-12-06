using System.Text.Json;

namespace AgentAtrium.Core.Delegation;

/// <summary>One child task produced by an orchestrator plan.</summary>
public sealed record DelegatedTaskSpec(
    Guid RoleId,
    string RoleName,
    string Title,
    string Description,
    string AcceptanceCriteria,
    int Priority,
    int MaxAttempts);

/// <summary>What the orchestrator decided to do with the goal.</summary>
public enum DelegationDisposition
{
    /// <summary>Create the child tasks in the plan.</summary>
    Work,

    /// <summary>The goal is already implemented; close it without creating work.</summary>
    AlreadyDone,

    /// <summary>The goal duplicates existing project work; close it without creating work.</summary>
    Duplicate,

    /// <summary>The goal cannot be planned safely; block it with the evidence.</summary>
    Blocked
}

/// <summary>A validated orchestrator plan ready for the lifecycle to persist.</summary>
public sealed record TaskDelegationPlan(
    string Summary,
    IReadOnlyList<DelegatedTaskSpec> Tasks,
    DelegationDisposition Disposition = DelegationDisposition.Work,
    string Evidence = "");

/// <summary>The parser never invents a task: a malformed or partial plan is a typed failure.</summary>
public sealed record DelegationParseResult(TaskDelegationPlan? Plan, string? Error)
{
    public bool Succeeded => Plan is not null;

    public static DelegationParseResult Parsed(TaskDelegationPlan plan) => new(plan, null);
    public static DelegationParseResult Failed(string error) => new(null, error);
}

/// <summary>
/// Parses the orchestrator's structured plan from its final assistant text. The plan is the only
/// way an orchestrator can create work; an unparseable answer never creates a task.
/// </summary>
public static class TaskDelegationParser
{
    public const int MaxTasks = 8;
    public const int MaxSummaryLength = 4000;
    public const int MaxEvidenceLength = 4000;
    public const int MaxTitleLength = 300;
    public const int MaxDescriptionLength = 4000;
    public const int MaxAcceptanceLength = 4000;

    /// <summary>
    /// Parses a plan from either a bare JSON object or the last fenced <c>json</c> block in the
    /// assistant output. <paramref name="rolesByName"/> is the project's available role library,
    /// matched case-insensitively; a role without an agent is rejected by the caller.
    /// </summary>
    public static DelegationParseResult Parse(
        string? output,
        IReadOnlyDictionary<string, Guid> rolesByName)
    {
        ArgumentNullException.ThrowIfNull(rolesByName);

        var json = ExtractJson(output);
        if (json is null)
        {
            return DelegationParseResult.Failed(
                "The orchestrator did not return a JSON plan with a tasks array.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return DelegationParseResult.Failed($"The delegation plan is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return DelegationParseResult.Failed(
                    "The delegation plan must be an object with a tasks array.");
            }

            var disposition = ReadDisposition(root, out var dispositionError);
            if (disposition is null)
            {
                return DelegationParseResult.Failed(dispositionError!);
            }

            var hasTasks = root.TryGetProperty("tasks", out var tasksElement);
            if (hasTasks && tasksElement.ValueKind != JsonValueKind.Array)
            {
                return DelegationParseResult.Failed(
                    "The delegation plan tasks property must be an array.");
            }

            var taskCount = hasTasks ? tasksElement.GetArrayLength() : 0;
            if (disposition == DelegationDisposition.Work && taskCount is < 1 or > MaxTasks)
            {
                return DelegationParseResult.Failed(
                    $"A work plan must contain between 1 and {MaxTasks} tasks.");
            }

            if (disposition != DelegationDisposition.Work && taskCount > 0)
            {
                return DelegationParseResult.Failed(
                    "An already_done, duplicate or blocked plan must not create tasks.");
            }

            var evidence = ReadString(root, "evidence");
            if (evidence.Length > MaxEvidenceLength)
            {
                evidence = evidence[..MaxEvidenceLength];
            }

            if (disposition != DelegationDisposition.Work && evidence.Length == 0)
            {
                return DelegationParseResult.Failed(
                    "A non-work disposition requires evidence (files, tests or commands).");
            }

            var summary = root.TryGetProperty("summary", out var summaryElement) &&
                summaryElement.ValueKind == JsonValueKind.String
                    ? (summaryElement.GetString() ?? string.Empty).Trim()
                    : string.Empty;
            if (summary.Length > MaxSummaryLength)
            {
                summary = summary[..MaxSummaryLength];
            }

            var tasks = new List<DelegatedTaskSpec>(taskCount);
            var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (hasTasks)
            {
                foreach (var element in tasksElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object)
                    {
                        return DelegationParseResult.Failed("Every delegated task must be an object.");
                    }

                    var roleName = ReadString(element, "role");
                    var title = ReadString(element, "title");
                    var description = ReadString(element, "description");
                    var acceptance = ReadString(element, "acceptanceCriteria");
                    var priority = ReadInt(element, "priority", 2);
                    var maxAttempts = ReadInt(element, "maxAttempts", 3);

                    if (roleName.Length == 0)
                    {
                        return DelegationParseResult.Failed("A delegated task has no role.");
                    }

                    if (!rolesByName.TryGetValue(roleName, out var roleId))
                    {
                        var available = string.Join(", ", rolesByName.Keys.Order(StringComparer.OrdinalIgnoreCase));
                        return DelegationParseResult.Failed(
                            $"The delegated role '{roleName}' is not available in this project. Available roles: {available}.");
                    }

                    if (title.Length == 0)
                    {
                        return DelegationParseResult.Failed(
                            "A delegated task title is required.");
                    }

                    title = Truncate(title, MaxTitleLength);

                    if (!titles.Add(title))
                    {
                        return DelegationParseResult.Failed(
                            $"The delegation plan contains the title '{title}' more than once.");
                    }

                    if (description.Length == 0)
                    {
                        return DelegationParseResult.Failed(
                            "A delegated task description is required.");
                    }

                    if (acceptance.Length == 0)
                    {
                        return DelegationParseResult.Failed(
                            "A delegated task's acceptance criteria are required.");
                    }

                    description = Truncate(description, MaxDescriptionLength);
                    acceptance = Truncate(acceptance, MaxAcceptanceLength);

                    if (priority is < 1 or > 5)
                    {
                        return DelegationParseResult.Failed("A delegated task priority must be between 1 and 5.");
                    }

                    if (maxAttempts is < 1 or > 10)
                    {
                        return DelegationParseResult.Failed("A delegated task maxAttempts must be between 1 and 10.");
                    }

                    var canonicalRoleName = rolesByName.Keys.First(key =>
                        string.Equals(key, roleName, StringComparison.OrdinalIgnoreCase));

                    tasks.Add(new DelegatedTaskSpec(
                        roleId,
                        canonicalRoleName,
                        title,
                        description,
                        acceptance,
                        priority,
                        maxAttempts));
                }
            }

            return DelegationParseResult.Parsed(
                new TaskDelegationPlan(summary, tasks, disposition.Value, evidence));
        }
    }

    /// <summary>Finds the last fenced json block, falling back to the first balanced object.</summary>
    private static string? ExtractJson(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var text = output.Trim();
        var fence = text.LastIndexOf("```json", StringComparison.OrdinalIgnoreCase);
        if (fence >= 0)
        {
            var start = text.IndexOf('\n', fence);
            if (start >= 0)
            {
                var end = text.IndexOf("```", start + 1, StringComparison.Ordinal);
                if (end > start)
                {
                    return text[(start + 1)..end].Trim();
                }
            }
        }

        var first = text.IndexOf('{');
        var last = text.LastIndexOf('}');
        return first >= 0 && last > first ? text[first..(last + 1)] : null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int ReadInt(JsonElement element, string name, int fallback) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : fallback;

    private static DelegationDisposition? ReadDisposition(JsonElement element, out string? error)
    {
        error = null;
        var value = ReadString(element, "disposition");
        if (value.Length == 0)
        {
            return DelegationDisposition.Work;
        }

        var normalized = value
            .Replace("-", "_", StringComparison.Ordinal)
            .Replace(" ", "_", StringComparison.Ordinal)
            .ToLowerInvariant();

        switch (normalized)
        {
            case "work":
                return DelegationDisposition.Work;
            case "already_done":
            case "done":
                return DelegationDisposition.AlreadyDone;
            case "duplicate":
                return DelegationDisposition.Duplicate;
            case "blocked":
                return DelegationDisposition.Blocked;
            default:
                error = $"Unknown disposition '{value}'. Use work, already_done, duplicate or blocked.";
                return null;
        }
    }
}
