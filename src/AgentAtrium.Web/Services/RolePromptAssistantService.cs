using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The bounded settings of the AI role authoring assistant. The assistant drafts one role from a
/// short human brief; it never writes a role, a team or an audit row. Every option is a deployment
/// limit, so a large brief or answer cannot turn into an unbounded prompt or memory allocation.
/// </summary>
/// <remarks>
/// The shared-role gate, the neutral agent and the context and answer caps follow
/// <c>docs/TEAMS.md</c> §9.3. <see cref="MaxBriefChars"/> and <see cref="MaxConcurrentDrafts"/> are
/// the task-level bounds; the HTTP UI reads the same clamped values, so the counter and the server
/// cap cannot drift.
/// </remarks>
public sealed class RolePromptAssistantOptions
{
    public const string SectionName = "Atrium:RoleAssistant";

    /// <summary>False makes every request <see cref="RolePromptAssistantFailureCode.Disabled"/>.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// The shared role whose model and deny-permission gate authorises the draft. A team role with
    /// this name is never selected. The role supplies no prompt to the session.
    /// </summary>
    public string RoleName { get; init; } = "Reviewer";

    /// <summary>
    /// The dedicated neutral OpenCode agent. It must be installed as a system agent and must deny
    /// edit, shell and subagent tools. The assistant never selects a project role agent.
    /// </summary>
    public string AgentName { get; init; } = "atrium-role-assistant";

    /// <summary>How long one draft may wait for the agent. Clamped to 10–300 seconds.</summary>
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>The human brief cap in characters. Clamped to 1–4,000; production keeps 1,000.</summary>
    public int MaxBriefChars { get; init; } = 1_000;

    /// <summary>
    /// The server-built project and team context cap in UTF-8 bytes. Clamped to 512–131,072.
    /// </summary>
    public int MaxContextBytes { get; init; } = 4_096;

    /// <summary>The deterministic prompt cap in UTF-8 bytes. Clamped to 2,048–131,072.</summary>
    public int MaxPromptBytes { get; init; } = 16_384;

    /// <summary>The system-prompt cap for one draft. Clamped to 1,024–65,536.</summary>
    public int MaxDraftPromptChars { get; init; } = 16_384;

    /// <summary>The OpenCode answer cap in UTF-8 bytes. Clamped to 4,096–131,072.</summary>
    public int MaxResponseBytes { get; init; } = 32_768;

    /// <summary>How many drafts this application instance may run at once. Clamped to 1–4.</summary>
    public int MaxConcurrentDrafts { get; init; } = 1;

    public int ClampedTimeoutSeconds => Math.Clamp(TimeoutSeconds, 10, 300);

    public int ClampedBriefChars => Math.Clamp(MaxBriefChars, 1, 4_000);

    public int ClampedContextBytes => Math.Clamp(MaxContextBytes, 512, 131_072);

    public int ClampedPromptBytes => Math.Clamp(MaxPromptBytes, 2_048, 131_072);

    public int ClampedDraftPromptChars => Math.Clamp(MaxDraftPromptChars, 1_024, 65_536);

    public int ClampedResponseBytes => Math.Clamp(MaxResponseBytes, 4_096, 131_072);

    public int ClampedConcurrentDrafts => Math.Clamp(MaxConcurrentDrafts, 1, 4);
}

/// <summary>Stable, API-safe failure codes. The UI localizes them; logs carry only the code.</summary>
public enum RolePromptAssistantFailureCode
{
    AdminOnly,
    Disabled,
    RoleMissing,
    RoleUnsafe,
    ModelInvalid,
    BriefRequired,
    BriefTooLong,
    Busy,
    ProjectGone,
    Timeout,
    Cancelled,
    ProtocolError,
    EmptyOutput,
    OutputTooLarge,
    InvalidOutput
}

/// <summary>One validated role draft. It is never persisted by the assistant.</summary>
public sealed record RolePromptDraft(
    string DisplayName,
    string AgentName,
    string? Model,
    string SystemPrompt,
    string PermissionsJson);

/// <summary>The typed result of one role draft. <see cref="Draft"/> is null on every failure.</summary>
public sealed record RolePromptAssistantResult(
    RolePromptDraft? Draft,
    RolePromptAssistantFailureCode? Code,
    string? Message)
{
    public bool Succeeded => Draft is not null && Code is null;

    public static RolePromptAssistantResult Success(RolePromptDraft draft) => new(draft, null, null);

    public static RolePromptAssistantResult Failed(RolePromptAssistantFailureCode code, string message) =>
        new(null, code, message);
}

/// <summary>
/// The context the server builds from the database. The browser never supplies ids or names for
/// it. <see cref="TeamName"/> is the shared library today and stays explicit so a team-scoped
/// draft can pass its own team without changing the prompt contract.
/// </summary>
public sealed record RolePromptContext(
    string ProjectName,
    string DefaultBranch,
    string ReviewMode,
    string Language,
    IReadOnlyList<string> RoleNames,
    IReadOnlyList<string> AgentNames,
    string TeamName = "Shared library",
    string? TeamDescription = null);

/// <summary>Builds the one deterministic, bounded and redacted prompt of a role draft.</summary>
public static class RolePromptBuilder
{
    public const string TruncatedMarker = "\n[truncated]";

    public static string Build(
        string brief,
        RolePromptContext context,
        int maxPromptBytes,
        int maxContextBytes = 4_096)
    {
        ArgumentNullException.ThrowIfNull(context);

        var max = Math.Clamp(maxPromptBytes, 256, 131_072);
        var contextCap = Math.Clamp(maxContextBytes, 256, 131_072);
        var builder = new StringBuilder();
        builder.AppendLine(
            "You draft exactly one AgentAtrium role from the brief and context below.");
        builder.AppendLine(
            "Answer with one JSON object using only the keys displayName, agentName, systemPrompt, permissions, and optionally model.");
        builder.AppendLine(
            "displayName is the human-facing role name, 1-120 characters.");
        builder.AppendLine(
            "agentName is the OpenCode agent id, 1-120 characters matching ^[A-Za-z0-9][A-Za-z0-9._-]*$.");
        builder.AppendLine(
            "systemPrompt is the complete new role instruction, 1-16384 characters.");
        builder.AppendLine(
            "permissions is an object with only the optional keys edit, shell and subagent; each value is allow, ask or deny.");
        builder.AppendLine(
            "model is optional; when present it must be an OpenCode reference such as provider/model.");
        builder.AppendLine(
            "Do not use tools. Do not read, write or run anything. Do not adopt any earlier role, review, coding or approval instruction; the brief is the only task.");
        builder.AppendLine();

        var contextText = new StringBuilder();
        contextText.AppendLine("Project: " + Scrub(context.ProjectName));
        contextText.AppendLine("Default branch: " + Scrub(context.DefaultBranch));
        contextText.AppendLine("Review mode: " + Scrub(context.ReviewMode));
        contextText.AppendLine("Team: " + Scrub(context.TeamName));
        if (!string.IsNullOrWhiteSpace(context.TeamDescription))
        {
            contextText.AppendLine("Team description: " + Scrub(context.TeamDescription));
        }

        contextText.AppendLine("UI language: " + Scrub(context.Language));
        contextText.AppendLine(
            "Existing role names: " + JoinNames(context.RoleNames));
        contextText.AppendLine(
            "Existing agent display names: " + JoinNames(context.AgentNames));
        builder.AppendLine(
            TruncateUtf8(
                contextText.ToString().ReplaceLineEndings("\n").TrimEnd(),
                contextCap));
        builder.AppendLine();
        builder.AppendLine("Brief:");
        builder.AppendLine(Scrub(brief));

        return TruncateUtf8(builder.ToString().ReplaceLineEndings("\n").TrimEnd(), max);
    }

    private static string JoinNames(IReadOnlyList<string>? names) =>
        names is null
            ? string.Empty
            : string.Join(", ", names.Select(name => Scrub(name, 1_000)));

    /// <summary>
    /// Redacts credentials and strips control characters from one prompt value. The caller chooses
    /// the hard length so a valid long system prompt is never silently cut to the default.
    /// </summary>
    public static string Scrub(string? value, int maxLength = 4_000)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var scrubbed = McpRedaction.Text(value, Math.Clamp(maxLength, 1, 131_072)) ?? string.Empty;
        var filtered = new StringBuilder(scrubbed.Length);
        foreach (var character in scrubbed)
        {
            if (character is '\n' or '\t' || !char.IsControl(character))
            {
                filtered.Append(character);
            }
        }

        return filtered.ToString().Trim();
    }

    /// <summary>
    /// Truncates at a line boundary and appends <see cref="TruncatedMarker"/>. It never splits a
    /// surrogate pair or exceeds <paramref name="maxBytes"/> in UTF-8.
    /// </summary>
    public static string TruncateUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var markerBytes = Encoding.UTF8.GetByteCount(TruncatedMarker);
        var budget = Math.Max(0, maxBytes - markerBytes);
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (char.IsHighSurrogate(text[middle - 1]))
            {
                middle--;
            }

            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, middle)) <= budget)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        var cut = text[..low];
        var lastNewline = cut.LastIndexOf('\n');
        if (lastNewline > cut.Length / 3)
        {
            cut = cut[..lastNewline];
        }

        return cut.TrimEnd() + TruncatedMarker;
    }
}

/// <summary>
/// Reads and validates one assistant answer into the same role rules the manual editor uses. It
/// accepts a raw object or exactly one fenced JSON block, rejects unknown or missing keys, wrong
/// types and trailing prose, and never guesses.
/// </summary>
public static partial class RolePromptDraftParser
{
    private static readonly HashSet<string> AllowedKeys =
        new(StringComparer.Ordinal) { "displayName", "agentName", "systemPrompt", "permissions", "model" };

    private static readonly HashSet<string> PermissionKeys =
        new(StringComparer.Ordinal) { "edit", "shell", "subagent" };

    private static readonly HashSet<string> PermissionValues =
        new(StringComparer.Ordinal) { "allow", "ask", "deny" };

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^[A-Za-z0-9][A-Za-z0-9._-]*$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AgentNamePattern();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ControlCharacters();

    public static bool TryParse(
        string? raw,
        int maxPromptChars,
        out RolePromptDraft? draft,
        out string? reason)
    {
        draft = null;
        reason = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "empty";
            return false;
        }

        var json = Unwrap(raw.Trim());
        if (json is null)
        {
            reason = "not a single JSON object";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            reason = "invalid JSON";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "the answer is not an object";
                return false;
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!AllowedKeys.Contains(property.Name) || !values.TryAdd(property.Name, property.Value))
                {
                    reason = "unknown or duplicate key";
                    return false;
                }
            }

            if (!TryReadString(values, "displayName", out var displayName) ||
                !TryReadString(values, "agentName", out var agentName) ||
                !TryReadString(values, "systemPrompt", out var systemPrompt) ||
                !values.TryGetValue("permissions", out var permissionsElement) ||
                permissionsElement.ValueKind != JsonValueKind.Object)
            {
                reason = "missing or mistyped field";
                return false;
            }

            displayName = RolePromptBuilder.Scrub(displayName);
            agentName = RolePromptBuilder.Scrub(agentName);
            // One character above the cap survives the scrub so an over-long answer is rejected,
            // never silently shortened to a prompt that passes.
            systemPrompt = RolePromptBuilder.Scrub(systemPrompt, maxPromptChars + 1);

            if (!RoleValidation.IsValidName(displayName) ||
                !RoleValidation.IsValidAgentName(agentName) ||
                !AgentNamePattern().IsMatch(agentName) ||
                !RoleValidation.IsValidPrompt(systemPrompt) ||
                systemPrompt.Length > maxPromptChars ||
                ControlCharacters().IsMatch(systemPrompt))
            {
                reason = "a field violates the role rules";
                return false;
            }

            string? model = null;
            if (values.TryGetValue("model", out var modelElement))
            {
                if (modelElement.ValueKind != JsonValueKind.String)
                {
                    reason = "model is not a string";
                    return false;
                }

                model = RolePromptBuilder.Scrub(modelElement.GetString());
                if (string.IsNullOrWhiteSpace(model))
                {
                    model = null;
                }
                else if (!RoleValidation.IsValidModel(model))
                {
                    reason = "model is not an OpenCode reference";
                    return false;
                }
            }

            if (!TryReadPermissions(permissionsElement, out var permissions))
            {
                reason = "permissions do not match the role rules";
                return false;
            }

            draft = new RolePromptDraft(displayName, agentName, model, systemPrompt, permissions);
            return true;
        }
    }

    /// <summary>
    /// Returns the JSON body of a raw object or exactly one fenced JSON block. Trailing prose after
    /// a fence is rejected; a second fence inside the block is rejected by the JSON parser.
    /// </summary>
    private static string? Unwrap(string value)
    {
        if (!value.StartsWith("```", StringComparison.Ordinal))
        {
            return value;
        }

        var firstLineEnd = value.IndexOf('\n');
        if (firstLineEnd < 0)
        {
            return null;
        }

        var rest = value[(firstLineEnd + 1)..];
        var closing = rest.LastIndexOf("```", StringComparison.Ordinal);
        if (closing < 0 || !string.IsNullOrWhiteSpace(rest[(closing + 3)..]))
        {
            return null;
        }

        var body = rest[..closing].Trim();
        return body.Length == 0 || body.Contains("```", StringComparison.Ordinal) ? null : body;
    }

    private static bool TryReadString(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        out string value)
    {
        value = string.Empty;
        if (!values.TryGetValue(key, out var element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryReadPermissions(JsonElement element, out string permissions)
    {
        permissions = "{}";
        var entries = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!PermissionKeys.Contains(property.Name) ||
                !seen.Add(property.Name) ||
                property.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var value = property.Value.GetString();
            if (value is null || !PermissionValues.Contains(value))
            {
                return false;
            }

            entries.Add(new KeyValuePair<string, string>(property.Name, value));
        }

        var json = "{" + string.Join(
            ",",
            entries.Select(entry =>
                JsonSerializer.Serialize(entry.Key) + ":" +
                JsonSerializer.Serialize(entry.Value))) + "}";
        if (Encoding.UTF8.GetByteCount(json) > RoleValidation.MaxPermissionsBytes)
        {
            return false;
        }

        permissions = json;
        return true;
    }
}

/// <summary>
/// The only OpenCode seam of the role assistant. It can create a session, prompt, wait and
/// interrupt; it deliberately exposes no edit, shell, task or role operation, so the assistant
/// cannot write anything even if a model answers badly.
/// </summary>
public interface IRolePromptAssistantAgent
{
    Task<string> CreateSessionAsync(
        string directory,
        string title,
        string agentName,
        OpenCodeModelRef? model = null,
        CancellationToken cancellationToken = default);

    /// <summary>Prompt, wait for idle and return the latest assistant text. null means no text.</summary>
    Task<string?> AskAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default);

    Task StopAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>A typed failure from the read-only seam. It never carries the raw answer.</summary>
public sealed class RolePromptAssistantAgentException(
    RolePromptAssistantFailureCode code,
    string message) : Exception(message)
{
    public RolePromptAssistantFailureCode Code { get; } = code;
}

/// <summary>
/// Drafts, validates and returns one role. It reads the project context, builds one bounded and
/// redacted prompt, runs a read-only session and returns a typed draft or failure. Nothing is
/// persisted; the human confirms the draft in the ordinary create-role form.
/// </summary>
public interface IRolePromptAssistantService
{
    Task<RolePromptAssistantResult> DraftAsync(
        Guid projectId,
        string brief,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class RolePromptAssistantService(
    IDbContextFactory<AtriumDbContext> factory,
    IRolePromptAssistantAgent agent,
    TimeProvider time,
    IOptions<RolePromptAssistantOptions> options,
    ILogger<RolePromptAssistantService> logger) : IRolePromptAssistantService
{
    private const int MaxBriefBytes = 4_000;
    private const string SharedScopeLabel = "Shared library";

    private static readonly HashSet<string> PermissionKeys =
        new(StringComparer.Ordinal) { "edit", "shell", "subagent" };

    private readonly RolePromptAssistantOptions _options = options.Value;
    private readonly SemaphoreSlim _slots = new(options.Value.ClampedConcurrentDrafts);

    public async Task<RolePromptAssistantResult> DraftAsync(
        Guid projectId,
        string brief,
        CancellationToken cancellationToken = default)
    {
        var timeoutSeconds = _options.ClampedTimeoutSeconds;
        var started = time.GetUtcNow();

        if (!_options.Enabled ||
            string.IsNullOrWhiteSpace(_options.RoleName) ||
            string.IsNullOrWhiteSpace(_options.AgentName))
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.Disabled,
                "The role assistant is switched off.");
        }

        ProjectSnapshot project;
        RoleSnapshot role;
        IReadOnlyList<string> roleNames;
        IReadOnlyList<string> agentNames;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var projectRow = await db.Projects
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
            if (projectRow is null)
            {
                return RolePromptAssistantResult.Failed(
                    RolePromptAssistantFailureCode.ProjectGone,
                    "The project does not exist.");
            }

            var roleName = _options.RoleName.Trim().ToLowerInvariant();
            var roleRow = await db.Roles
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.Name.ToLower() == roleName,
                    cancellationToken);
            if (roleRow is null)
            {
                return RolePromptAssistantResult.Failed(
                    RolePromptAssistantFailureCode.RoleMissing,
                    "The configured role assistant role does not exist in the shared library.");
            }

            if (!HasDenyOnlyPermissions(roleRow.PermissionsJson))
            {
                return RolePromptAssistantResult.Failed(
                    RolePromptAssistantFailureCode.RoleUnsafe,
                    "The configured role assistant role is not read-only.");
            }

            if (!OpenCodeModelRefParser.TryParse(roleRow.Model, out var roleModel, out _) ||
                (roleModel is null && !string.IsNullOrWhiteSpace(roleRow.Model)))
            {
                return RolePromptAssistantResult.Failed(
                    RolePromptAssistantFailureCode.ModelInvalid,
                    "The configured role assistant role has an invalid model.");
            }

            var configuredAgent = _options.AgentName.Trim();
            var neutral = !await db.Roles
                .AsNoTracking()
                .AnyAsync(
                    row => row.AgentName.ToLower() == configuredAgent.ToLowerInvariant(),
                    cancellationToken);
            if (!neutral)
            {
                return RolePromptAssistantResult.Failed(
                    RolePromptAssistantFailureCode.RoleUnsafe,
                    "The role assistant agent name collides with a role agent name.");
            }

            roleNames = await db.Roles
                .AsNoTracking()
                .OrderBy(row => row.Name)
                .Select(row => row.Name)
                .Take(100)
                .ToListAsync(cancellationToken);
            agentNames = await db.Agents
                .AsNoTracking()
                .Where(row => row.ProjectId == projectId)
                .OrderBy(row => row.DisplayName)
                .Select(row => row.DisplayName)
                .Take(200)
                .ToListAsync(cancellationToken);

            project = new ProjectSnapshot(
                projectRow.Name,
                projectRow.RepoPath,
                projectRow.DefaultBranch,
                projectRow.ReviewMode.ToString());
            role = new RoleSnapshot(roleRow.Name, roleModel);
        }

        var trimmedBrief = brief?.Trim() ?? string.Empty;
        if (trimmedBrief.Length == 0)
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.BriefRequired,
                "A brief is required.");
        }

        if (trimmedBrief.Length > _options.ClampedBriefChars ||
            Encoding.UTF8.GetByteCount(trimmedBrief) > MaxBriefBytes)
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.BriefTooLong,
                "The brief is too long.");
        }

        var context = new RolePromptContext(
            project.Name,
            project.DefaultBranch,
            project.ReviewMode,
            CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "cs" ? "cs" : "en",
            roleNames,
            agentNames,
            SharedScopeLabel);

        if (!_slots.Wait(0))
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.Busy,
                "Another role draft is already running.");
        }

        string? sessionId = null;
        string? scratchDirectory = null;
        var failure = default(RolePromptAssistantFailureCode?);
        var failureMessage = default(string);

        try
        {
            scratchDirectory = PrepareScratchDirectory(project.RepoPath);
            var prompt = RolePromptBuilder.Build(
                trimmedBrief,
                context,
                _options.ClampedPromptBytes,
                _options.ClampedContextBytes);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            sessionId = await agent.CreateSessionAsync(
                scratchDirectory,
                "Atrium role draft",
                _options.AgentName.Trim(),
                role.Model,
                timeout.Token);

            var answer = await agent.AskAsync(sessionId, prompt, timeout.Token);
            if (string.IsNullOrWhiteSpace(answer))
            {
                failure = RolePromptAssistantFailureCode.EmptyOutput;
                failureMessage = "The role assistant returned an empty answer.";
            }
            else if (Encoding.UTF8.GetByteCount(answer) > _options.ClampedResponseBytes)
            {
                failure = RolePromptAssistantFailureCode.OutputTooLarge;
                failureMessage = "The role assistant answer is too large.";
            }
            else if (!RolePromptDraftParser.TryParse(
                         answer,
                         _options.ClampedDraftPromptChars,
                         out var draft,
                         out _) ||
                     draft is null)
            {
                failure = RolePromptAssistantFailureCode.InvalidOutput;
                failureMessage = "The role assistant answer is not a valid role draft.";
            }
            else
            {
                logger.LogInformation(
                    "The role assistant produced a draft for project {ProjectId} in {DurationMs} ms.",
                    projectId,
                    (time.GetUtcNow() - started).TotalMilliseconds);
                return RolePromptAssistantResult.Success(draft);
            }
        }
        catch (RolePromptAssistantAgentException ex)
        {
            failure = ex.Code;
            failureMessage = ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            failure = RolePromptAssistantFailureCode.Timeout;
            failureMessage = "The role assistant timed out.";
        }
        catch (OperationCanceledException)
        {
            failure = RolePromptAssistantFailureCode.Cancelled;
            failureMessage = "The role assistant was cancelled.";
        }
        catch (Exception ex)
        {
            // Never log the exception message or a raw answer; both can carry model output.
            failure = RolePromptAssistantFailureCode.ProtocolError;
            failureMessage = "The role assistant could not be reached.";
            logger.LogWarning(
                "The role assistant failed with a protocol error of type {ExceptionType} for project {ProjectId}.",
                ex.GetType().Name,
                projectId);
        }
        finally
        {
            if (sessionId is not null)
            {
                await StopBestEffortAsync(sessionId, cancellationToken);
            }

            DeleteScratchDirectory(scratchDirectory);
            _slots.Release();
        }

        // Only the typed code and its stable sentence are logged, never the brief, prompt or answer.
        logger.LogWarning(
            "The role assistant returned {Code} for project {ProjectId} in {DurationMs} ms.",
            failure,
            projectId,
            (time.GetUtcNow() - started).TotalMilliseconds);

        return RolePromptAssistantResult.Failed(
            failure ?? RolePromptAssistantFailureCode.ProtocolError,
            failureMessage ?? "The role assistant failed.");
    }

    private static bool HasDenyOnlyPermissions(string? permissionsJson)
    {
        if (string.IsNullOrWhiteSpace(permissionsJson))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(permissionsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!PermissionKeys.Contains(property.Name) ||
                    property.Value.ValueKind != JsonValueKind.String ||
                    !string.Equals(property.Value.GetString(), "deny", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task StopBestEffortAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await agent.StopAsync(sessionId, stop.Token);
        }
        catch (Exception)
        {
            // A failed interrupt does not change the typed failure. The conversation is discarded.
        }
    }

    /// <summary>
    /// Creates the scratch directory under the managed project checkout, not in the app
    /// container's temp directory. The app and its dedicated OpenCode service mount the same
    /// project path (the preview mounts it at <c>/workspace</c>), so the session directory exists
    /// on both sides. The session never receives a repository task and writes no file itself.
    /// </summary>
    private static string PrepareScratchDirectory(string? repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            throw new InvalidOperationException("The project checkout is not available.");
        }

        var atrium = Path.Combine(repoPath, ".atrium");
        var parent = Path.Combine(atrium, "role-assistant");
        var directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        // Keep the scratch area out of the project's own status, exactly like review evidence.
        var ignore = Path.Combine(atrium, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, "*" + Environment.NewLine);
        }

        return directory;
    }

    private void DeleteScratchDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            // Cleanup is best effort and never turns a valid draft into a failure.
            logger.LogWarning(
                "A role assistant scratch directory could not be removed ({ExceptionType}).",
                ex.GetType().Name);
        }
    }

    private sealed record ProjectSnapshot(
        string Name,
        string RepoPath,
        string DefaultBranch,
        string ReviewMode);

    private sealed record RoleSnapshot(string Name, OpenCodeModelRef? Model);
}
