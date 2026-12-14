using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentAtrium.Supervisor;

/// <summary>
/// One durable <c>RunEvents</c> row considered as merge/verify auto-repair evidence. The policy
/// never reads the database or git; the coordinator loads the rows and passes them here so the
/// signature and the limit decision stay pure and unit-testable.
/// </summary>
public sealed record AutoRepairEvidenceEvent(
    string Type,
    string PayloadJson,
    DateTimeOffset CreatedAt);

/// <summary>
/// The deterministic identity of one automatic merge/verify failure: a SHA-256 prefix over the
/// error code, the default-branch head and name, the verify exit code, the normalized verify error
/// lines and the conflict file set. A repaired default branch, a new conflict or a different verify
/// error produces a different key; the exact same failure after a repair keeps the same key.
/// </summary>
public sealed record AutoRepairSignature(
    string Key,
    string ErrorCode,
    string? DefaultBranch,
    string? DefaultBranchHead,
    int? VerifyExitCode,
    IReadOnlyList<string> ConflictFiles,
    IReadOnlyList<string> VerifyErrors,
    string Summary,
    string? Strategy = null,
    string? AttemptKey = null);

/// <summary>
/// Whether one more automatic repair is allowed. <see cref="SameKeyCount"/> and
/// <see cref="GlobalCount"/> are the prior <c>review.auto_repair</c> events; the attempt numbers are
/// one-based and are written into the new event.
/// </summary>
public sealed record AutoRepairDecision(
    bool Repair,
    string Reason,
    int SameKeyCount,
    int SameKeyLimit,
    int GlobalCount,
    int GlobalLimit)
{
    /// <summary>The one-based attempt this decision represents for the current signature.</summary>
    public int SameKeyAttempt => SameKeyCount + 1;

    /// <summary>The one-based attempt this decision represents across every signature.</summary>
    public int GlobalAttempt => GlobalCount + 1;
}

/// <summary>
/// The deterministic supervisor auto-repair policy for automatic review merge and verify failures.
/// A reviewed branch that cannot be merged because it conflicts with the default branch, or whose
/// integration verify fails, is returned to the builder with precise repair guidance instead of
/// blocking for a human. A human is reached only when the same failure signature repeats beyond
/// <see cref="AutoRepairDecision.SameKeyLimit"/>, when the per-task backstop is reached, or when the
/// failure is not code-repairable at all.
/// </summary>
public static class AutoRepairPolicy
{
    /// <summary>The durable event type of one applied automatic repair.</summary>
    public const string EventType = "review.auto_repair";

    /// <summary>The literal prefix of the guidance section appended to the task description.</summary>
    public const string GuidanceMarker = "Supervisor auto-repair guidance:";

    /// <summary>Default number of repairs allowed for the exact same failure signature.</summary>
    public const int DefaultSameFailureLimit = 2;

    /// <summary>Default hard per-task backstop across every failure signature.</summary>
    public const int DefaultMaxAttempts = 8;

    /// <summary>How many recent auto-repair events are read when counting attempts.</summary>
    public const int EventLookbackLimit = 64;

    /// <summary>Upper bound in characters of the guidance section appended to the description.</summary>
    public const int GuidanceMaxChars = 1000;

    /// <summary>The generic automatic merge/verify failure code (conflict recovery exhausted).</summary>
    public const string AutoMergeFailedErrorCode = "AutoMergeFailed";

    /// <summary>The repeated stale-merge guard code.</summary>
    public const string RepeatedMergeFailureErrorCode = "RepeatedMergeFailure";

    /// <summary>Hex characters of the SHA-256 digest kept as the durable repair key.</summary>
    public const int SignatureHexLength = 32;

    private const int ErrorLineCapChars = 300;
    private const int ErrorLineLimit = 6;

    private static readonly string[] MergeFailureEventTypes =
    [
        "review.merge_failed",
        "review.auto_merge_failed"
    ];

    private static readonly string[] ErrorLineMarkers =
    [
        "error",
        "failed",
        "failure",
        "exception",
        "fatal",
        "cannot",
        "unable",
        "undefined",
        "not found"
    ];

    private static readonly Regex TimestampPattern = new(
        @"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TimeOnlyPattern = new(
        @"\b\d{2}:\d{2}:\d{2}(?:\.\d+)?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GuidPattern = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WindowsAbsolutePathPattern = new(
        @"(?<![A-Za-z0-9])[A-Za-z]:/[^\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnixAbsolutePathPattern = new(
        @"(?<![A-Za-z0-9_.-])/(?:home|tmp|mnt|var|usr|opt|srv|root|workspace|build|data|runner|github|agentatrium)/[^\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WhitespacePattern = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ConflictInPattern = new(
        @"Merge conflict in\s+(?<path>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ConflictHeaderPattern = new(
        @"CONFLICT \([^)]*\):\s*(?<rest>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ConflictDeletedMarkers =
    [
        " deleted in ",
        " modified in ",
        " renamed in ",
        " added in "
    ];

    /// <summary>
    /// Only a merge conflict / verify exhaustion (or the repeated stale-base guard) is repairable
    /// by returning the task to the builder. Checkout preflight, configuration, protected-branch and
    /// infrastructure failures need a human or an external repair.
    /// </summary>
    public static bool IsRepairableErrorCode(string? errorCode) =>
        errorCode is AutoMergeFailedErrorCode or RepeatedMergeFailureErrorCode;

    /// <summary>
    /// Builds the deterministic signature from the latest durable merge/verify evidence. Conflict
    /// paths come from <c>gitStderr</c>; verify evidence comes from the latest
    /// <c>review.integration_attempt</c>. When no event evidence exists the passed error string is
    /// the fallback line. <paramref name="pathPrefixes"/> (the run worktree and repository root) are
    /// redacted to <c>&lt;worktree&gt;</c> before hashing or display.
    /// </summary>
    public static AutoRepairSignature ComputeSignature(
        string errorCode,
        string? defaultBranch,
        string? defaultBranchHead,
        string? fallbackError,
        IEnumerable<AutoRepairEvidenceEvent>? events,
        IEnumerable<string?>? pathPrefixes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);

        var prefixes = NormalizePrefixes(pathPrefixes);
        var ordered = (events ?? [])
            .OrderByDescending(row => row.CreatedAt)
            .ToList();

        var mergeEvents = ordered
            .Where(row => MergeFailureEventTypes.Contains(row.Type, StringComparer.Ordinal))
            .ToList();
        var integration = ordered
            .FirstOrDefault(row =>
                row.Type == "review.integration_attempt" &&
                TryGetInt(row.PayloadJson, "verifyExitCode") is not null)
            ?? ordered.FirstOrDefault(row => row.Type == "review.integration_attempt");

        var conflictFiles = new List<string>();
        foreach (var mergeEvent in mergeEvents)
        {
            // Git reports merge conflicts on stdout in the captured runner; stderr is empty on
            // many git versions. Both streams are normalized evidence, in a stable order.
            var stderr = TryGetString(mergeEvent.PayloadJson, "gitStderr");
            var stdout = TryGetString(mergeEvent.PayloadJson, "gitStdout");
            conflictFiles.AddRange(ExtractConflictFiles(stderr, prefixes));
            conflictFiles.AddRange(ExtractConflictFiles(stdout, prefixes));
            if (conflictFiles.Count > 0)
            {
                break;
            }
        }

        if (conflictFiles.Count == 0 && !string.IsNullOrWhiteSpace(fallbackError))
        {
            conflictFiles.AddRange(ExtractConflictFiles(fallbackError, prefixes));
        }

        var verifyExitCode = integration is null
            ? null
            : TryGetInt(integration.PayloadJson, "verifyExitCode");
        var strategy = integration is null
            ? null
            : TryGetString(integration.PayloadJson, "strategy");
        var attemptKey = integration is null
            ? null
            : TryGetString(integration.PayloadJson, "attemptKey");
        var verifyErrors = integration is null
            ? []
            : ExtractVerifyErrorLines(
                TryGetString(integration.PayloadJson, "verifyStdout"),
                TryGetString(integration.PayloadJson, "verifyStderr"),
                prefixes);

        if (verifyErrors.Count == 0)
        {
            var fallbackLine = FirstNonEmpty(
                integration is null ? null : TryGetString(integration.PayloadJson, "detail"),
                fallbackError,
                mergeEvents.Select(row => TryGetString(row.PayloadJson, "error")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));
            if (!string.IsNullOrWhiteSpace(fallbackLine))
            {
                verifyErrors = [CapChars(NormalizeText(fallbackLine, prefixes), ErrorLineCapChars)];
            }
        }

        var normalizedConflicts = conflictFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        var normalizedErrors = verifyErrors
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var branch = TrimToNull(defaultBranch);
        var head = TrimToNull(defaultBranchHead)?.ToLowerInvariant();
        var summary = BuildSummary(errorCode, verifyExitCode, normalizedConflicts, normalizedErrors, fallbackError, prefixes);

        var canonical = string.Join(
            '\n',
            "v1",
            errorCode.Trim(),
            branch ?? string.Empty,
            head ?? string.Empty,
            verifyExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            string.Join('\n', normalizedConflicts.OrderBy(path => path, StringComparer.Ordinal)),
            string.Join('\n', normalizedErrors.OrderBy(line => line, StringComparer.Ordinal)));

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var key = Convert.ToHexString(digest).ToLowerInvariant()[..SignatureHexLength];

        return new AutoRepairSignature(
            key,
            errorCode.Trim(),
            branch,
            head,
            verifyExitCode,
            normalizedConflicts,
            normalizedErrors,
            summary,
            TrimToNull(strategy),
            TrimToNull(attemptKey));
    }

    /// <summary>
    /// Applies the two limits. A non-positive limit disables auto-repair entirely (the current
    /// block-immediately behaviour); otherwise the same-signature limit is checked before the
    /// per-task backstop.
    /// </summary>
    public static AutoRepairDecision Decide(
        int sameKeyCount,
        int globalCount,
        int sameKeyLimit,
        int globalLimit)
    {
        var same = Math.Max(0, sameKeyCount);
        var global = Math.Max(0, globalCount);

        if (sameKeyLimit <= 0 || globalLimit <= 0)
        {
            return new AutoRepairDecision(
                false,
                "Automatic repair is disabled because Supervisor:AutoRepairSameFailureLimit or Supervisor:AutoRepairMaxAttempts is zero.",
                same,
                sameKeyLimit,
                global,
                globalLimit);
        }

        if (same >= sameKeyLimit)
        {
            return new AutoRepairDecision(
                false,
                $"Automatic repair stopped because the same failure repeated {same} time(s) and the limit of {sameKeyLimit} repair(s) for this exact signature was reached.",
                same,
                sameKeyLimit,
                global,
                globalLimit);
        }

        if (global >= globalLimit)
        {
            return new AutoRepairDecision(
                false,
                $"Automatic repair stopped because the repair backstop was reached ({global} of {globalLimit} automatic repairs already used for this task).",
                same,
                sameKeyLimit,
                global,
                globalLimit);
        }

        return new AutoRepairDecision(
            true,
            $"Automatic repair {same + 1} of {sameKeyLimit} for this failure signature and {global + 1} of {globalLimit} for this task.",
            same,
            sameKeyLimit,
            global,
            globalLimit);
    }

    /// <summary>
    /// The bounded builder guidance appended to <see cref="AgentAtrium.Core.Domain.TaskItem.Description"/>.
    /// It names the repair steps, the normalized conflict files and the first verify errors, and
    /// never contains an absolute worktree path.
    /// </summary>
    public static string BuildGuidance(AutoRepairSignature signature, AutoRepairDecision decision)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(decision);

        var branch = string.IsNullOrWhiteSpace(signature.DefaultBranch)
            ? "the default branch"
            : $"the default branch '{signature.DefaultBranch}'";
        var head = string.IsNullOrWhiteSpace(signature.DefaultBranchHead)
            ? string.Empty
            : $" at head {ShortSha(signature.DefaultBranchHead)}";

        var guidance = new StringBuilder(GuidanceMarker);
        guidance.Append(' ');
        guidance.Append("the automatic review could not merge this branch into ");
        guidance.Append(branch);
        guidance.Append(head);
        guidance.Append(": ");
        guidance.Append(signature.Summary);
        guidance.Append(
            ". Merge the current default branch into this worktree, keep both the task changes and the " +
            "default-branch changes, resolve every conflict, run the project verify command, and commit " +
            "the merge. Do not discard either side.");

        if (signature.ConflictFiles.Count > 0)
        {
            guidance.Append(" Conflict files: ");
            guidance.Append(string.Join(", ", signature.ConflictFiles.Take(8)));
            guidance.Append('.');
        }

        if (signature.VerifyErrors.Count > 0)
        {
            guidance.Append(" First verify errors: ");
            guidance.Append(string.Join(" | ", signature.VerifyErrors.Take(3)));
            guidance.Append('.');
        }

        guidance.Append(' ');
        guidance.Append(decision.Reason);

        return CapChars(guidance.ToString(), GuidanceMaxChars);
    }

    /// <summary>
    /// Parses the <c>repairKey</c> of a durable <c>review.auto_repair</c> payload. A malformed or
    /// unrelated payload never counts toward a limit.
    /// </summary>
    public static bool PayloadHasRepairKey(string payloadJson, string repairKey)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || string.IsNullOrWhiteSpace(repairKey))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var value = GetString(document.RootElement, "repairKey");
            return string.Equals(value, repairKey, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Normalizes one line for hashing and display: forward slashes, redacted known prefixes and
    /// other absolute paths, normalized timestamps/GUIDs and collapsed whitespace.
    /// </summary>
    public static string NormalizeText(string? value, IEnumerable<string?>? pathPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = value.Replace('\\', '/');
        foreach (var prefix in NormalizePrefixes(pathPrefixes))
        {
            text = text.Replace(prefix, "<worktree>", StringComparison.OrdinalIgnoreCase);
        }

        text = WindowsAbsolutePathPattern.Replace(text, "<path>");
        text = UnixAbsolutePathPattern.Replace(text, "<path>");
        text = TimestampPattern.Replace(text, "<ts>");
        text = TimeOnlyPattern.Replace(text, "<ts>");
        text = GuidPattern.Replace(text, "<guid>");
        text = WhitespacePattern.Replace(text, " ");
        return text.Trim();
    }

    private static List<string> NormalizePrefixes(IEnumerable<string?>? pathPrefixes)
    {
        if (pathPrefixes is null)
        {
            return [];
        }

        return pathPrefixes
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(prefix => prefix!.Replace('\\', '/').TrimEnd('/'))
            .Where(prefix => prefix.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(prefix => prefix.Length)
            .ToList();
    }

    private static List<string> ExtractConflictFiles(string? gitOutput, List<string> prefixes)
    {
        var files = new List<string>();
        if (string.IsNullOrWhiteSpace(gitOutput))
        {
            return files;
        }

        foreach (var rawLine in gitOutput.Replace("\\", "/").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var path = ReadConflictPath(line);
            if (!string.IsNullOrWhiteSpace(path))
            {
                files.Add(CapChars(NormalizeText(path.Trim().Trim('"', '\''), prefixes), ErrorLineCapChars));
            }
        }

        return files;
    }

    private static string? ReadConflictPath(string line)
    {
        var inMatch = ConflictInPattern.Match(line);
        if (inMatch.Success)
        {
            return inMatch.Groups["path"].Value.Trim();
        }

        var header = ConflictHeaderPattern.Match(line);
        if (!header.Success)
        {
            return null;
        }

        var rest = header.Groups["rest"].Value.Trim();
        foreach (var marker in ConflictDeletedMarkers)
        {
            var index = rest.IndexOf(marker, StringComparison.Ordinal);
            if (index > 0)
            {
                return rest[..index].Trim();
            }
        }

        return rest;
    }

    private static List<string> ExtractVerifyErrorLines(
        string? stdout,
        string? stderr,
        List<string> prefixes)
    {
        var matching = new List<string>();
        var first = new List<string>();

        foreach (var rawLine in ReadLines(stderr).Concat(ReadLines(stdout)))
        {
            var line = CapChars(NormalizeText(rawLine, prefixes), ErrorLineCapChars);
            if (line.Length == 0)
            {
                continue;
            }

            if (first.Count < 3)
            {
                first.Add(line);
            }

            if (ErrorLineMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase)) &&
                matching.Count < ErrorLineLimit)
            {
                matching.Add(line);
            }
        }

        var lines = matching.Count > 0 ? matching : first;
        return lines
            .Distinct(StringComparer.Ordinal)
            .Take(ErrorLineLimit)
            .ToList();
    }

    private static IEnumerable<string> ReadLines(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Replace("\\", "/").Split('\n');

    private static string BuildSummary(
        string errorCode,
        int? verifyExitCode,
        IReadOnlyList<string> conflictFiles,
        IReadOnlyList<string> verifyErrors,
        string? fallbackError,
        List<string> prefixes)
    {
        var parts = new List<string>();
        if (conflictFiles.Count > 0)
        {
            parts.Add($"merge conflicts in {string.Join(", ", conflictFiles.Take(5))}");
        }

        if (verifyExitCode is { } exitCode)
        {
            parts.Add($"the verify command exited with code {exitCode}");
        }

        if (verifyErrors.Count > 0)
        {
            parts.Add($"verify errors: {string.Join(" | ", verifyErrors.Take(2))}");
        }

        if (parts.Count == 0)
        {
            var fallback = CapChars(NormalizeText(fallbackError, prefixes), ErrorLineCapChars);
            parts.Add(fallback.Length == 0 ? errorCode : fallback);
        }

        return string.Join("; ", parts);
    }

    private static string? TryGetString(string payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return GetString(document.RootElement, propertyName);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? TryGetInt(string payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var element = GetProperty(document.RootElement, propertyName);
            if (element is not { } number || number.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            return number.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement root, string propertyName)
    {
        var element = GetProperty(root, propertyName);
        return element is { } value && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static JsonElement? GetProperty(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty(propertyName, out var exact))
        {
            return exact;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ShortSha(string sha) =>
        sha.Length <= 12 ? sha : sha[..12];

    private static string CapChars(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value ?? string.Empty;
        }

        var marker = "…";
        return value[..(maxChars - marker.Length)] + marker;
    }
}
