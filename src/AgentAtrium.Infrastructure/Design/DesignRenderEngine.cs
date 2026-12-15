using System.Diagnostics;
using AgentAtrium.Core.Design;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>Where a shared design render stopped.</summary>
public enum DesignEngineFailureKind
{
    None,
    AdapterMissing,
    Validation,
    Render
}

/// <summary>
/// The platform-independent design render inputs. The worktree path is valid on the machine that
/// calls the engine: the server passes its local path, a worker passes the path it mapped.
/// </summary>
public sealed record DesignEngineRequest(
    string WorktreePath,
    Guid ProjectId,
    Guid StudyId,
    int Round,
    int VariantCount,
    string AdapterKey,
    IReadOnlyList<string> ChangedPaths);

/// <summary>
/// One shared validate-and-render pass. <see cref="Failure"/> is the exact feedback the design run
/// uses; <see cref="Variants"/> is populated only on success. The caller still owns persistence:
/// the server stores the variants through <see cref="IDesignArtifactStore"/> and the worker returns
/// them over its command result.
/// </summary>
public sealed record DesignEngineResult(
    bool Succeeded,
    DesignEngineFailureKind FailureKind,
    string? Failure,
    bool Infrastructure,
    string AdapterKey,
    DesignManifest? Manifest,
    IReadOnlyList<DesignValidationIssue> Issues,
    IReadOnlyList<DesignRenderedVariant> Variants)
{
    public static DesignEngineResult Failed(
        DesignEngineFailureKind kind,
        string failure,
        string adapterKey,
        IReadOnlyList<DesignValidationIssue> issues,
        bool infrastructure = false) =>
        new(false, kind, failure, infrastructure, adapterKey, null, issues, []);
}

/// <summary>
/// The one design validate-and-render flow used by both the server-local Design Studio path and
/// the worker executor. It resolves the adapter, runs the adapter's validation, renders into a
/// temporary folder, catches an unexpected renderer exception into the existing actionable issue,
/// and returns the exact failure text. Design rules stay in the adapters and the manifest loader;
/// this engine only orchestrates them so the worker cannot drift from the server.
/// </summary>
public sealed class DesignRenderEngine(
    DesignAdapterRegistry adapters,
    IOptions<DesignStudioOptions> options,
    ILogger<DesignRenderEngine>? logger = null)
{
    private readonly DesignStudioOptions _options = options.Value;
    private readonly ILogger<DesignRenderEngine> _logger =
        logger ?? NullLogger<DesignRenderEngine>.Instance;

    public async Task<DesignEngineResult> RenderAsync(
        DesignEngineRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorktreePath);

        var adapter = adapters.Resolve(request.AdapterKey);
        if (adapter is null)
        {
            return DesignEngineResult.Failed(
                DesignEngineFailureKind.AdapterMissing,
                $"No design adapter named '{request.AdapterKey}' is registered. Available adapters: {string.Join(", ", adapters.Keys)}.",
                request.AdapterKey,
                []);
        }

        var validation = new DesignValidationContext(
            request.WorktreePath,
            request.ProjectId,
            request.StudyId,
            request.Round,
            request.ChangedPaths);

        var validationResult = await adapter.ValidateAsync(validation, cancellationToken);
        if (!validationResult.Succeeded)
        {
            return DesignEngineResult.Failed(
                DesignEngineFailureKind.Validation,
                "The design variant failed validation: " + validationResult.Describe(),
                adapter.Key,
                validationResult.Issues);
        }

        var outputRoot = Path.Combine(
            Path.GetTempPath(),
            "atrium-design",
            Guid.NewGuid().ToString("N"));

        var stopwatch = Stopwatch.StartNew();
        DesignRenderResult render;
        try
        {
            render = await adapter.RenderAsync(
                new DesignRenderContext(validation, outputRoot),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Design adapter {Adapter} threw while rendering study {StudyId} round {Round}.",
                adapter.Key,
                request.StudyId,
                request.Round);
            render = DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "render_failed",
                    "The design renderer failed unexpectedly: " + ex.GetType().Name + ": " + ex.Message)
            ]);
        }
        finally
        {
            TryDelete(outputRoot);
        }

        stopwatch.Stop();

        if (!render.Succeeded)
        {
            return DesignEngineResult.Failed(
                DesignEngineFailureKind.Render,
                "The design variant failed to render: " + render.Describe(),
                adapter.Key,
                render.Issues,
                infrastructure: IsRendererInfrastructureFailure(render.Issues));
        }

        // The adapter has already validated and rendered. Refuse placeholder/reconstructed output
        // before it can be returned to the worker or saved into the artifact store.
        var outputIssues = render.Variants
            .SelectMany(variant => DesignRenderOutputGuard.Validate(variant))
            .ToArray();
        if (outputIssues.Length > 0)
        {
            var describe = string.Join(" ", outputIssues.Select(issue => issue.Message));
            return DesignEngineResult.Failed(
                DesignEngineFailureKind.Render,
                "The design variant failed to render: " + describe,
                adapter.Key,
                outputIssues);
        }

        // Re-read the manifest only to return the
        // parsed shape in the worker result; a successful render cannot depend on this second read
        // and a race must not turn it into a failure.
        DesignManifest? manifest = null;
        try
        {
            manifest = DesignManifestLoader
                .Load(validation, _options, requireManifestStudy: true, adapter.Key)
                .Manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "The design manifest for study {StudyId} could not be re-read after a successful render.",
                request.StudyId);
        }

        _logger.LogInformation(
            "Design render for study {StudyId} round {Round} produced {Count} variants through {Adapter} in {DurationMs} ms.",
            request.StudyId,
            request.Round,
            render.Variants.Count,
            adapter.Key,
            stopwatch.ElapsedMilliseconds);

        return new DesignEngineResult(
            true,
            DesignEngineFailureKind.None,
            null,
            false,
            adapter.Key,
            manifest,
            [],
            render.Variants);
    }

    private static bool IsRendererInfrastructureFailure(IReadOnlyList<DesignValidationIssue> issues) =>
        issues.Any(issue => issue.Code is "renderer_unavailable" or "renderer_timeout");

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed temp cleanup must not hide the render result.
        }
    }
}
