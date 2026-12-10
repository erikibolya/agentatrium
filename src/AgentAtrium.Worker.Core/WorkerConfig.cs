using System.Text.Json;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>Local settings for one worker machine. The token is a secret; it is never logged.</summary>
public sealed class WorkerConfig
{
    public string ServerUrl { get; set; } = "https://agent-atrium.ibolya.cz";
    public string Token { get; set; } = string.Empty;
    public string RepoRoot { get; set; } = string.Empty;
    public string OpenCodeUrl { get; set; } = "http://127.0.0.1:4096";
    public string OpenCodeUsername { get; set; } = "opencode";
    public string OpenCodePassword { get; set; } = string.Empty;
    public int HeartbeatSeconds { get; set; } = 30;

    /// <summary>
    /// The number of OpenCode run consumers the worker starts with. After each heartbeat the
    /// server's reported agent capacity is authoritative and may widen or narrow the lane; a small
    /// roster or an operator-lowered session cap therefore reduces the width without cancelling an
    /// active command. Raise this only to give an offline/slow-to-heartbeat worker more initial room.
    /// </summary>
    public int OpenCodeConcurrency { get; set; } = 8;

    /// <summary>Server-to-worker path mappings for shared worktrees (e.g. /mnt/user -> Z:\).</summary>
    public List<WorkerPathMapping> PathMappings { get; set; } = [];

    public bool IsConfigured =>
        Uri.TryCreate(ServerUrl, UriKind.Absolute, out _) &&
        Uri.TryCreate(OpenCodeUrl, UriKind.Absolute, out _) &&
        !string.IsNullOrWhiteSpace(Token) &&
        !string.IsNullOrWhiteSpace(RepoRoot);

    public WorkerConfig Clone() => new()
    {
        ServerUrl = ServerUrl,
        Token = Token,
        RepoRoot = RepoRoot,
        OpenCodeUrl = OpenCodeUrl,
        OpenCodeUsername = OpenCodeUsername,
        OpenCodePassword = OpenCodePassword,
        HeartbeatSeconds = HeartbeatSeconds,
        OpenCodeConcurrency = OpenCodeConcurrency,
        PathMappings = PathMappings.Select(mapping => new WorkerPathMapping(
            mapping.ServerPrefix,
            mapping.LocalPrefix)).ToList()
    };
}

/// <summary>JSON persistence for <see cref="WorkerConfig"/> in the current user's profile.</summary>
public sealed class WorkerConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public WorkerConfigStore(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AgentAtrium",
            "worker.json");
    }

    public string Path { get; }

    public WorkerConfig Load()
    {
        if (!File.Exists(Path))
        {
            return new WorkerConfig();
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerConfig>(File.ReadAllText(Path), JsonOptions)
                ?? new WorkerConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new WorkerConfig();
        }
    }

    public void Save(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(Path, JsonSerializer.Serialize(config, JsonOptions));
    }

    public async Task SaveAsync(WorkerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(
            Path,
            JsonSerializer.Serialize(config, JsonOptions),
            cancellationToken);
    }
}
