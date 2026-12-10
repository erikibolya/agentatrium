namespace AgentAtrium.Core.Design;

/// <summary>Inputs a design adapter validates before it renders anything.</summary>
/// <param name="WorktreePath">The absolute run worktree.</param>
/// <param name="ProjectId">The project that owns the study.</param>
/// <param name="StudyId">The study; it also names the Design Lab folder.</param>
/// <param name="Round">The round being rendered.</param>
/// <param name="ChangedPaths">
/// Repository-relative paths the run changed. Every path must stay inside the study folder; an
/// empty list means the caller did not supply diff evidence and only the manifest is checked.
/// </param>
public sealed record DesignValidationContext(
    string WorktreePath,
    Guid ProjectId,
    Guid StudyId,
    int Round,
    IReadOnlyList<string> ChangedPaths);

/// <summary>Inputs for one render pass. The output root is a temporary folder the adapter owns.</summary>
public sealed record DesignRenderContext(DesignValidationContext Validation, string OutputRoot);

/// <summary>Result of manifest and path validation.</summary>
public sealed record DesignValidationResult(bool Succeeded, IReadOnlyList<DesignValidationIssue> Issues)
{
    public static DesignValidationResult Ok() => new(true, []);

    public static DesignValidationResult Failed(params DesignValidationIssue[] issues) =>
        new(false, issues);

    public static DesignValidationResult Failed(IEnumerable<DesignValidationIssue> issues) =>
        new(false, issues.ToArray());

    public string Describe() => Issues.Count == 0
        ? "No validation issues."
        : string.Join(" ", Issues.Select(issue => issue.Message));
}

/// <summary>Result of a render pass. A failed variant fails the whole pass.</summary>
public sealed record DesignRenderResult(
    bool Succeeded,
    IReadOnlyList<DesignRenderedVariant> Variants,
    IReadOnlyList<DesignValidationIssue> Issues)
{
    public static DesignRenderResult Ok(IReadOnlyList<DesignRenderedVariant> variants) =>
        new(true, variants, []);

    public static DesignRenderResult Failed(IEnumerable<DesignValidationIssue> issues) =>
        new(false, [], issues.ToArray());

    public string Describe() => Issues.Count == 0
        ? "No render issues."
        : string.Join(" ", Issues.Select(issue => issue.Message));
}

/// <summary>Live preview is an optional phase-2 capability; this slice reports it unsupported.</summary>
public sealed record DesignLivePreviewContext(DesignValidationContext Validation, Guid VariantId);

public sealed record DesignLivePreviewResult(bool Supported, string? Url, string? Message)
{
    public static DesignLivePreviewResult NotSupported() =>
        new(false, null, "Live preview is not implemented for this design adapter.");
}

/// <summary>
/// Renders project-native design variants. The Blazor adapter compiles the project and renders
/// Razor components; the static HTML adapter validates hand-written files.
/// </summary>
public interface IProjectDesignAdapter
{
    /// <summary>Stable key stored on the study, for example <c>blazor-static</c>.</summary>
    string Key { get; }

    /// <summary>Checks the manifest, the allowed paths and that every referenced file is safe.</summary>
    Task<DesignValidationResult> ValidateAsync(
        DesignValidationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Builds and renders every variant, then validates the produced HTML and CSS.</summary>
    Task<DesignRenderResult> RenderAsync(
        DesignRenderContext context,
        CancellationToken cancellationToken = default);

    Task<DesignLivePreviewResult> StartLivePreviewAsync(
        DesignLivePreviewContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DesignLivePreviewResult.NotSupported());

    Task StopLivePreviewAsync(
        DesignLivePreviewContext context,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>Resolves the adapter a study names, falling back to the configured default.</summary>
public sealed class DesignAdapterRegistry
{
    private readonly IReadOnlyList<IProjectDesignAdapter> _adapters;
    private readonly DesignStudioOptions _options;

    public DesignAdapterRegistry(
        IEnumerable<IProjectDesignAdapter> adapters,
        DesignStudioOptions? options = null)
    {
        _adapters = adapters.ToArray();
        _options = options ?? new DesignStudioOptions();
    }

    public IReadOnlyList<string> Keys => _adapters.Select(adapter => adapter.Key).ToArray();

    public IProjectDesignAdapter? Resolve(string? key)
    {
        var wanted = string.IsNullOrWhiteSpace(key) ? _options.Adapter : key.Trim();
        return _adapters.FirstOrDefault(
            adapter => string.Equals(adapter.Key, wanted, StringComparison.OrdinalIgnoreCase));
    }
}
