using System.Text.Json;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// The first-heartbeat handshake between a restarted worker and the detached applier. The applier
/// starts the new worker with <see cref="EnvironmentVariable"/> set; the worker writes its reported
/// build commit only after the server accepted a heartbeat. The applier keeps the previous build
/// until that file proves the new process is not merely started but connected.
/// </summary>
public static class WorkerUpdateConfirmation
{
    public const string EnvironmentVariable = "AGENTATRIUM_UPDATE_CONFIRMATION";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The confirmation path the applier asked this process to write, or null.</summary>
    public static string? PathFromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    /// <summary>Writes the confirmation atomically. A failure is diagnostics, not a worker failure.</summary>
    public static void TryWrite(string? path, string? commit, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(new Entry(commit, at), JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The applier will time out and restore the old build; never take the worker down for it.
        }
    }

    /// <summary>Reads the commit from a confirmation file, or null when it is absent or malformed.</summary>
    public static string? ReadCommit(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("commit", out var commit) &&
                   commit.ValueKind == JsonValueKind.String
                ? commit.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>True when the file exists and reports the expected commit (or any commit when none is expected).</summary>
    public static bool IsConfirmed(string path, string? expectedCommit)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var expected = string.IsNullOrWhiteSpace(expectedCommit) ? null : expectedCommit.Trim();
        var reported = ReadCommit(path);
        if (expected is null)
        {
            return true;
        }

        return reported is not null &&
               string.Equals(expected, reported.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public sealed record Entry(string? Commit, DateTimeOffset At);
}
