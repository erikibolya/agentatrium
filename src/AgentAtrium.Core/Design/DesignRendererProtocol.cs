namespace AgentAtrium.Core.Design;

/// <summary>
/// The JSON contract between the design adapter and the separate renderer process. Only paths and
/// variant metadata cross the boundary: no connection string, token, database or network endpoint
/// is part of the request.
/// </summary>
public sealed class DesignRendererRequest
{
    /// <summary>
    /// Absolute path of the read-only source tree as the renderer sees it. In the sandbox this is
    /// a read-only bind mount; the renderer copies it into <see cref="WorkRoot"/> before building.
    /// </summary>
    public string SourceRoot { get; set; } = string.Empty;

    /// <summary>
    /// Absolute writable build root as the renderer sees it. The source tree is copied here and the
    /// project is built here, so the read-only source mount is never modified.
    /// </summary>
    public string WorkRoot { get; set; } = string.Empty;

    /// <summary>Project file relative to the written build copy.</summary>
    public string ProjectFile { get; set; } = DesignStudioLayout.WebProjectFile;

    /// <summary>Absolute temporary output folder owned by the adapter.</summary>
    public string OutputRoot { get; set; } = string.Empty;

    /// <summary>
    /// Tailwind input relative to the build copy, for example <c>web/src/app.css</c>. The renderer
    /// rebuilds the stylesheet from the real source tree for every render; it never copies the
    /// committed <c>wwwroot/app.css</c>.
    /// </summary>
    public string? TailwindInput { get; set; } = DesignStudioLayout.WebStylesheetSource;

    /// <summary>Absolute Tailwind CLI path inside the sandbox, if the deployment provides one.</summary>
    public string? TailwindCli { get; set; }

    public int BuildTimeoutSeconds { get; set; } = 240;
    public int VariantTimeoutSeconds { get; set; } = 120;
    public int TailwindTimeoutSeconds { get; set; } = 120;

    public List<DesignRendererVariantRequest> Variants { get; set; } = [];
}

/// <summary>One component to render.</summary>
public sealed class DesignRendererVariantRequest
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Repository-relative .razor path.</summary>
    public string Component { get; set; } = string.Empty;

    /// <summary>Optional design-only stylesheet appended to the project stylesheet.</summary>
    public string? Css { get; set; }
}

/// <summary>The renderer's result. Paths are relative to <see cref="DesignRendererRequest.OutputRoot"/>.</summary>
public sealed class DesignRendererResponse
{
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
    public string? AssemblyPath { get; set; }
    public string? BuildOutput { get; set; }
    public List<DesignRendererVariantResult> Variants { get; set; } = [];
}

public sealed class DesignRendererVariantResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = "invalid";
    public string? HtmlPath { get; set; }
    public string? CssPath { get; set; }
    public string? Error { get; set; }

    public List<DesignValidationIssue> Issues { get; set; } = [];
}

/// <summary>
/// The result of the renderer containment probe. It is written by the renderer running inside the
/// sandbox; every flag must be true for the boundary to count as proven.
/// </summary>
public sealed class DesignContainmentProbeResult
{
    public bool Succeeded { get; set; }
    public bool NetworkBlocked { get; set; }
    public bool SourceReadOnly { get; set; }
    public bool HostPathBlocked { get; set; }
    public bool WorkRootWritable { get; set; }
    public bool EnvironmentClean { get; set; }
    public bool NonRoot { get; set; }
    public string? User { get; set; }
    public string? NetworkError { get; set; }
    public string? HostPathError { get; set; }
    public string? SourceWriteError { get; set; }
    public string? WorkWriteError { get; set; }
    public List<string> LeakedEnvironmentKeys { get; set; } = [];
}
