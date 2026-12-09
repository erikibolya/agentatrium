namespace AgentAtrium.Core.Design;

/// <summary>
/// The JSON contract between the design adapter and the separate renderer process. Only paths and
/// variant metadata cross the boundary: no connection string, token, database or network endpoint
/// is part of the request.
/// </summary>
public sealed class DesignRendererRequest
{
    /// <summary>Absolute path of the run worktree.</summary>
    public string ProjectPath { get; set; } = string.Empty;

    /// <summary>Project file relative to <see cref="ProjectPath"/>.</summary>
    public string ProjectFile { get; set; } = DesignStudioLayout.WebProjectFile;

    /// <summary>Absolute temporary output folder owned by the adapter.</summary>
    public string OutputRoot { get; set; } = string.Empty;

    /// <summary>Stylesheet copied next to every variant; defaults to the real Tailwind output.</summary>
    public string CssFile { get; set; } = DesignStudioLayout.WebStylesheet;

    public int BuildTimeoutSeconds { get; set; } = 240;
    public int VariantTimeoutSeconds { get; set; } = 120;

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
