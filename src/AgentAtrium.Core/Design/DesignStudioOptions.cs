namespace AgentAtrium.Core.Design;

/// <summary>
/// Limits and locations for the Design Studio render phase. The renderer is a separate process
/// with a bounded wall clock and bounded output; the deployment container adds the CPU, memory and
/// network boundary.
/// </summary>
public sealed class DesignStudioOptions
{
    public const string SectionName = "DesignStudio";

    /// <summary>Default renderer adapter key; <c>static-html</c> is the fallback.</summary>
    public const string BlazorStaticAdapterKey = "blazor-static";
    public const string StaticHtmlAdapterKey = "static-html";

    /// <summary>When false, a design run refuses to render until a human enables the studio.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The adapter used when a study has no explicit key.</summary>
    public string Adapter { get; set; } = BlazorStaticAdapterKey;

    /// <summary>Maximum variants per round.</summary>
    public int VariantCount { get; set; } = 3;

    /// <summary>Maximum rounds per study.</summary>
    public int MaxRounds { get; set; } = 3;

    /// <summary>Wall-clock limit for the whole renderer process, including the project build.</summary>
    public int RenderTimeoutSeconds { get; set; } = 300;

    /// <summary>Wall-clock limit the renderer gives the project build itself.</summary>
    public int BuildTimeoutSeconds { get; set; } = 240;

    /// <summary>Wall-clock limit the renderer gives the Tailwind rebuild.</summary>
    public int TailwindTimeoutSeconds { get; set; } = 120;

    /// <summary>Maximum bytes of one saved variant (HTML + CSS + component + assets).</summary>
    public int MaxArtifactBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Maximum bytes of one rendered HTML document.</summary>
    public int MaxHtmlBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Maximum bytes of one rendered stylesheet.</summary>
    public int MaxCssBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Maximum files in one saved variant.</summary>
    public int MaxFiles { get; set; } = 100;

    /// <summary>
    /// How long an approved design branch is retained when its implementation task never reaches a
    /// terminal state. Default 30 days. The branch is deleted after the implementation task is
    /// Done or Cancelled, or after this window.
    /// </summary>
    public int BranchRetentionDays { get; set; } = 30;

    /// <summary>
    /// Durable design artifact root. When empty, the store uses a writable
    /// <c>AgentAtrium/designs</c> folder in the user profile. Point it at a mounted volume in a
    /// container deployment so the review copy survives a container recreate.
    /// </summary>
    public string? ArtifactRoot { get; set; }

    /// <summary>
    /// Renderer entry point. When <see cref="RendererDllPath"/> is empty the adapter runs
    /// <c>dotnet run --project &lt;RendererProjectPath&gt;</c>; a relative project path is resolved
    /// from the run worktree so the renderer travels with the design branch.
    /// </summary>
    public string? RendererProjectPath { get; set; }

    /// <summary>Pre-built renderer DLL. Takes precedence over <see cref="RendererProjectPath"/>.</summary>
    public string? RendererDllPath { get; set; }

    /// <summary>
    /// The isolation used for the renderer process. <c>bubblewrap</c> (the default) runs it in
    /// Linux user/mount/network/pid namespaces with a read-only source mount and only the output
    /// and a temp work tree writable. <c>docker</c> uses a sibling container with no network,
    /// read-only root, CPU/memory/pids limits. <c>process</c> is a development-only escape hatch
    /// and requires <see cref="AllowUnsandboxedRenderer"/>.
    /// </summary>
    public string Isolation { get; set; } = "bubblewrap";

    /// <summary>
    /// Must be explicitly true before the renderer may run as an ordinary child process. It is
    /// never enabled by the deployment defaults; unit tests and local development set it.
    /// </summary>
    public bool AllowUnsandboxedRenderer { get; set; }

    /// <summary>Docker image used by <c>Isolation=docker</c>.</summary>
    public string RendererImage { get; set; } = "agentatrium-design-renderer:dev";

    /// <summary>User the sandboxed renderer runs as. Non-root by default.</summary>
    public string SandboxUser { get; set; } = "65534:65534";

    /// <summary>Container memory limit for the renderer (Docker isolation).</summary>
    public string MemoryLimit { get; set; } = "2g";

    /// <summary>Container CPU limit for the renderer (Docker isolation).</summary>
    public string CpuLimit { get; set; } = "1";

    /// <summary>Container pid limit for the renderer (Docker isolation).</summary>
    public int PidsLimit { get; set; } = 256;

    /// <summary>Size of the writable <c>/work</c> tmpfs in megabytes (Docker isolation).</summary>
    public int WorkTmpfsMegabytes { get; set; } = 1024;

    /// <summary>
    /// Address-space limit for bubblewrap isolation, in megabytes. A .NET SDK build reserves
    /// several gigabytes of virtual address space even for a small Razor project; the previous
    /// 4 GB limit made MSBuild fail with "Out of memory" before the fixture could compile. The
    /// managed heap is still capped through <c>DOTNET_GCHeapHardLimit</c> and the worker cgroup
    /// caps physical memory, so this virtual-space ceiling stays generous.
    /// </summary>
    public int MemoryLimitMegabytes { get; set; } = 16384;

    /// <summary>Tailwind CLI path inside the sandbox (or on the host for process isolation).</summary>
    public string? TailwindCliPath { get; set; }

    /// <summary>Directory that holds the Tailwind CLI node_modules, mounted read-only in bubblewrap.</summary>
    public string TailwindRoot { get; set; } = "/opt/atrium/tailwind";

    /// <summary>Read-only NuGet package cache mounted into the sandbox, if it exists.</summary>
    public string? NuGetCachePath { get; set; }

    /// <summary>Bubblewrap executable; empty means <c>bwrap</c> on PATH.</summary>
    public string BubblewrapPath { get; set; } = "bwrap";

    /// <summary>Docker CLI executable.</summary>
    public string DockerPath { get; set; } = "docker";

    /// <summary>
    /// Enables the on-demand live preview host. The static snapshot stays the default and the
    /// fallback; a live session is only offered when the host is fully configured.
    /// </summary>
    public bool LivePreviewEnabled { get; set; }

    /// <summary>Live preview TTL in hours. Clamped to 1..24 by the preview service.</summary>
    public int PreviewRetentionHours { get; set; } = 24;

    /// <summary>Image the preview host starts. It must be a preview-only image, not production.</summary>
    public string PreviewImage { get; set; } = "agentatrium-design-preview:dev";

    /// <summary>
    /// Docker network used by the preview container. The host creates it with <c>--internal</c>,
    /// so the container has no outbound (egress) network. Ingress is loopback-only.
    /// </summary>
    public string PreviewNetwork { get; set; } = "atrium-design-preview";

    /// <summary>
    /// Preview-only PostgreSQL connection template with a <c>{database}</c> placeholder. It is
    /// handed to the isolated instance and must never be the production connection string; the
    /// host refuses a template equal to <c>ConnectionStrings:Atrium</c>.
    /// </summary>
    public string? PreviewDatabaseConnection { get; set; }

    /// <summary>
    /// HMAC key used to sign the short-lived preview URL. It is a platform secret; when it is empty
    /// the live preview is unavailable and the studio keeps the static snapshot.
    /// </summary>
    public string? PreviewSigningKey { get; set; }

    /// <summary>
    /// Public base address the browser reaches, for example <c>https://atrium.example</c>. When
    /// empty the signed URL is relative, which still works behind the same origin.
    /// </summary>
    public string? PreviewPublicBaseUrl { get; set; }

    /// <summary>Loopback bind address for the published preview port.</summary>
    public string PreviewBindAddress { get; set; } = "127.0.0.1";

    /// <summary>Container memory limit for one preview instance.</summary>
    public string PreviewMemoryLimit { get; set; } = "512m";

    /// <summary>Container CPU limit for one preview instance.</summary>
    public string PreviewCpuLimit { get; set; } = "1";

    /// <summary>Container pid limit for one preview instance.</summary>
    public int PreviewPidsLimit { get; set; } = 128;

    /// <summary>Docker CLI executable used by the preview host.</summary>
    public string PreviewDockerPath { get; set; } = "docker";

    /// <summary>
    /// Wall-clock budget for one container start. The launch uses a server-owned token with this
    /// timeout, so a browser abort cannot cancel the launch after the container was created.
    /// </summary>
    public int PreviewLaunchTimeoutSeconds { get; set; } = 120;

    /// <summary>Effective TTL, bounded so a typo cannot keep a preview alive indefinitely.</summary>
    public TimeSpan ResolvePreviewRetention() =>
        TimeSpan.FromHours(Math.Clamp(PreviewRetentionHours, 1, 24));

    /// <summary>Effective start budget, bounded so a bad value cannot hang a request thread.</summary>
    public TimeSpan ResolvePreviewLaunchTimeout() =>
        TimeSpan.FromSeconds(Math.Clamp(PreviewLaunchTimeoutSeconds, 10, 600));

    /// <summary>True only when every preview prerequisite is configured.</summary>
    public bool IsLivePreviewConfigured =>
        LivePreviewEnabled
        && !string.IsNullOrWhiteSpace(PreviewSigningKey)
        && PreviewSigningKey.Trim().Length >= 32
        && !string.IsNullOrWhiteSpace(PreviewDatabaseConnection)
        && !string.IsNullOrWhiteSpace(PreviewImage);

    public string ResolveArtifactRoot()
    {
        if (!string.IsNullOrWhiteSpace(ArtifactRoot))
        {
            return Path.GetFullPath(ArtifactRoot);
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            local = Path.GetTempPath();
        }

        return Path.GetFullPath(Path.Combine(local, "AgentAtrium", "designs"));
    }

    /// <summary>
    /// Resolves the read-only NuGet cache mounted into the sandbox. The package cache is not a
    /// secret; without it a real Web project cannot build offline.
    /// </summary>
    public string? ResolveNuGetCache()
    {
        var configured = string.IsNullOrWhiteSpace(NuGetCachePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget",
                "packages")
            : NuGetCachePath;

        return !string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)
            ? Path.GetFullPath(configured)
            : null;
    }

    /// <summary>One-line renderer diagnosis used in startup logs and configuration failures.</summary>
    public string DescribeRendererConfiguration() =>
        $"DesignStudio renderer: Isolation='{Isolation}', AllowUnsandboxedRenderer={AllowUnsandboxedRenderer}, "
        + $"RendererDllPath='{(string.IsNullOrWhiteSpace(RendererDllPath) ? "(auto)" : RendererDllPath)}', "
        + $"RendererProjectPath='{(string.IsNullOrWhiteSpace(RendererProjectPath) ? "(default worktree renderer project)" : RendererProjectPath)}', "
        + $"TailwindRoot='{TailwindRoot}', TailwindCliPath='{(string.IsNullOrWhiteSpace(TailwindCliPath) ? "(auto)" : TailwindCliPath)}'.";

    /// <summary>
    /// Resolves the renderer project. An absolute configured path is used as is; a relative one is
    /// resolved from the run worktree. The default travels with the repository under design.
    /// </summary>
    public string ResolveRendererProject(string worktreePath)
    {
        var configured = string.IsNullOrWhiteSpace(RendererProjectPath)
            ? Path.Combine("src", "AgentAtrium.DesignRenderer", "AgentAtrium.DesignRenderer.csproj")
            : RendererProjectPath;

        return Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(worktreePath, configured));
    }
}
