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

    /// <summary>Maximum bytes of one saved variant (HTML + CSS + component + assets).</summary>
    public int MaxArtifactBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Maximum bytes of one rendered HTML document.</summary>
    public int MaxHtmlBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Maximum bytes of one rendered stylesheet.</summary>
    public int MaxCssBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Maximum files in one saved variant.</summary>
    public int MaxFiles { get; set; } = 100;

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

    /// <summary>Reserved for the phase-2 hybrid live preview; not implemented in this slice.</summary>
    public bool LivePreviewEnabled { get; set; }

    /// <summary>Reserved for the phase-2 live preview TTL.</summary>
    public int PreviewRetentionHours { get; set; } = 24;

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
