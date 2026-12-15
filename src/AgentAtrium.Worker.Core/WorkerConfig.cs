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

    /// <summary>
    /// The folder a self-update replaces. Empty means the directory the running worker was started
    /// from (<see cref="AppContext.BaseDirectory"/>). Set it when the tray runs from a copy and the
    /// deployed build lives elsewhere.
    /// </summary>
    public string UpdateInstallDirectory { get; set; } = string.Empty;

    /// <summary>
    /// The AgentAtrium source checkout a self-update publishes. Empty means the worker walks up
    /// from the install directory looking for <c>src/AgentAtrium.Worker/AgentAtrium.Worker.csproj</c>.
    /// This is never a project repository: the worker rebuilds its own platform source.
    /// </summary>
    public string UpdateSourcePath { get; set; } = string.Empty;

    /// <summary>The dotnet executable used by a self-update publish.</summary>
    public string UpdateDotnetPath { get; set; } = "dotnet";

    /// <summary>The build configuration used by a self-update publish.</summary>
    public string UpdateBuildConfiguration { get; set; } = "Release";

    /// <summary>
    /// Renderer isolation on this worker. Empty selects the worker-safe automatic default:
    /// <c>bubblewrap</c> only when Linux and a pre-built <see cref="DesignRendererDllPath"/> is
    /// configured, otherwise process isolation (a Windows worker cannot use bubblewrap). Every
    /// process-isolation path, automatic or pinned, requires
    /// <see cref="DesignAllowUnsandboxedRenderer"/> to be explicitly true; without the opt-in the
    /// render fails with an actionable configuration error. Set <c>bubblewrap</c>, <c>docker</c>
    /// or <c>process</c> to pin the choice.
    /// </summary>
    public string DesignIsolation { get; set; } = string.Empty;

    /// <summary>Pre-built renderer DLL for sandboxed design renders.</summary>
    public string DesignRendererDllPath { get; set; } = string.Empty;

    /// <summary>
    /// Optional renderer project path used by process isolation when no pre-built renderer DLL is
    /// configured. Empty uses the project renderer that travels with the run worktree.
    /// </summary>
    public string DesignRendererProjectPath { get; set; } = string.Empty;

    /// <summary>Docker image used when <see cref="DesignIsolation"/> is <c>docker</c>.</summary>
    public string DesignRendererImage { get; set; } = "agentatrium-design-renderer:dev";

    /// <summary>Tailwind CLI root mounted read-only into the renderer sandbox.</summary>
    public string DesignTailwindRoot { get; set; } = "/opt/atrium/tailwind";

    /// <summary>Tailwind CLI path inside the sandbox (or on the host for process isolation).</summary>
    public string DesignTailwindCliPath { get; set; } = string.Empty;

    /// <summary>Optional read-only NuGet cache mounted into the sandbox.</summary>
    public string DesignNuGetCachePath { get; set; } = string.Empty;

    /// <summary>Explicit escape hatch for unsandboxed renderer runs; false by default.</summary>
    public bool DesignAllowUnsandboxedRenderer { get; set; }

    /// <summary>
    /// The folder a self-update replaces. It is also where source resolution starts when
    /// <see cref="UpdateSourcePath"/> is empty.
    /// </summary>
    public string ResolveInstallDirectory() =>
        string.IsNullOrWhiteSpace(UpdateInstallDirectory)
            ? Path.GetFullPath(AppContext.BaseDirectory)
            : Path.GetFullPath(UpdateInstallDirectory.Trim());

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
        UpdateInstallDirectory = UpdateInstallDirectory,
        UpdateSourcePath = UpdateSourcePath,
        UpdateDotnetPath = UpdateDotnetPath,
        UpdateBuildConfiguration = UpdateBuildConfiguration,
        DesignIsolation = DesignIsolation,
        DesignRendererDllPath = DesignRendererDllPath,
        DesignRendererProjectPath = DesignRendererProjectPath,
        DesignRendererImage = DesignRendererImage,
        DesignTailwindRoot = DesignTailwindRoot,
        DesignTailwindCliPath = DesignTailwindCliPath,
        DesignNuGetCachePath = DesignNuGetCachePath,
        DesignAllowUnsandboxedRenderer = DesignAllowUnsandboxedRenderer,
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
        EnsurePrivateDirectory();
        File.WriteAllText(Path, JsonSerializer.Serialize(config, JsonOptions));
        RestrictToCurrentUser();
    }

    public async Task SaveAsync(WorkerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        EnsurePrivateDirectory();
        await File.WriteAllTextAsync(
            Path,
            JsonSerializer.Serialize(config, JsonOptions),
            cancellationToken);
        RestrictToCurrentUser();
    }

    private void EnsurePrivateDirectory()
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // The config still works on filesystems without POSIX modes; never fail saving a worker.
            }
        }
    }

    private void RestrictToCurrentUser()
    {
        if (OperatingSystem.IsWindows() || !File.Exists(Path))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // A config file on a filesystem without POSIX modes keeps the platform defaults.
        }
    }
}
