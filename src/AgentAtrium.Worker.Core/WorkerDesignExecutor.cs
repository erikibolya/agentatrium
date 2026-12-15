using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// Executes <c>design.render</c> on the machine that owns the run worktree. It maps the server
/// path through <see cref="WorkerPathMapper"/>, reads the allowed-path diff against that local
/// worktree, then calls the same <see cref="DesignRenderEngine"/> the server-local path uses. The
/// worker never stores artifacts and needs no database or artifact store: the app persists the
/// variants returned here.
/// </summary>
public sealed class WorkerDesignExecutor : IWorkerCommandExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkerPathMapper _paths;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly ICommandRunner _commands;
    private readonly DesignRenderEngine _engine;

    public WorkerDesignExecutor(
        WorkerConfig config,
        ICommandRunner? commands = null,
        DesignStudioOptions? designOptions = null,
        DesignRenderEngine? engine = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        _paths = new WorkerPathMapper(config.PathMappings);
        _allowedRoots = WorkerPathMapper.AllowedLocalRoots(config);
        _commands = commands ?? new ProcessCommandRunner();

        var options = designOptions ?? CreateDefaultOptions(config);
        var optionsWrapper = Options.Create(options);
        var registry = new DesignAdapterRegistry(
        [
            new BlazorStaticDesignAdapter(
                _commands,
                optionsWrapper,
                NullLogger<BlazorStaticDesignAdapter>.Instance),
            new StaticHtmlDesignAdapter(optionsWrapper)
        ], options);

        _engine = engine ?? new DesignRenderEngine(registry, optionsWrapper);
    }

    /// <summary>
    /// The worker's renderer defaults. An explicitly configured isolation is honored as written.
    /// With no explicit isolation the worker selects the only runnable mode: <c>bubblewrap</c> on
    /// Linux when a pre-built renderer DLL is configured, and process isolation with an isolated
    /// temp/home/profile environment otherwise (Windows workers have no bubblewrap namespace, and
    /// a worker without a pre-built renderer DLL cannot start the sandbox). Process isolation always
    /// requires the explicit <see cref="WorkerConfig.DesignAllowUnsandboxedRenderer"/> opt-in; when
    /// it is false the render fails with an actionable configuration error instead of silently
    /// running unsandboxed. The render budget is deliberately long enough for a first Web build on
    /// a PC.
    /// </summary>
    public static DesignStudioOptions CreateDefaultOptions(WorkerConfig? config = null)
    {
        var configuredIsolation = config?.DesignIsolation?.Trim();
        var rendererDll = string.IsNullOrWhiteSpace(config?.DesignRendererDllPath)
            ? null
            : config.DesignRendererDllPath.Trim();
        var rendererProject = string.IsNullOrWhiteSpace(config?.DesignRendererProjectPath)
            ? null
            : config.DesignRendererProjectPath.Trim();
        var autoProcess = !OperatingSystem.IsWindows()
            && string.IsNullOrWhiteSpace(rendererDll);
        var isolation = !string.IsNullOrWhiteSpace(configuredIsolation)
            ? configuredIsolation
            : OperatingSystem.IsWindows() || autoProcess
                ? "process"
                : "bubblewrap";
        var allowUnsandboxed = config?.DesignAllowUnsandboxedRenderer ?? false;

        return new DesignStudioOptions
        {
            Adapter = DesignStudioOptions.BlazorStaticAdapterKey,
            Isolation = isolation,
            AllowUnsandboxedRenderer = allowUnsandboxed,
            RendererDllPath = rendererDll,
            RendererProjectPath = rendererProject,
            RendererImage = string.IsNullOrWhiteSpace(config?.DesignRendererImage)
                ? "agentatrium-design-renderer:dev"
                : config.DesignRendererImage.Trim(),
            TailwindRoot = string.IsNullOrWhiteSpace(config?.DesignTailwindRoot)
                ? (OperatingSystem.IsWindows() ? string.Empty : "/opt/atrium/tailwind")
                : config.DesignTailwindRoot.Trim(),
            TailwindCliPath = string.IsNullOrWhiteSpace(config?.DesignTailwindCliPath)
                ? null
                : config.DesignTailwindCliPath.Trim(),
            NuGetCachePath = string.IsNullOrWhiteSpace(config?.DesignNuGetCachePath)
                ? null
                : config.DesignNuGetCachePath.Trim(),
            RenderTimeoutSeconds = 14 * 60,
            BuildTimeoutSeconds = 10 * 60,
            TailwindTimeoutSeconds = 3 * 60
        };
    }

    public async Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (kind != WorkerCommandKinds.DesignRender)
        {
            throw new InvalidOperationException(
                $"The design executor cannot execute '{kind}'.");
        }

        var payload = JsonSerializer.Deserialize<WorkerDesignRenderPayload>(payloadJson, JsonOptions)
            ?? throw new InvalidOperationException("The design render payload is empty.");

        var worktree = _paths.MapInsideRoots(payload.WorktreePath, _allowedRoots);
        var changedPaths = await DesignChangedPathsReader.ReadAsync(
            _commands,
            worktree,
            payload.BaseRef,
            payload.CommitSha,
            cancellationToken);
        if (changedPaths.Failure is not null)
        {
            return Serialize(WorkerDesignRenderResult.Failed(
                WorkerDesignRenderStages.ChangedPaths,
                changedPaths.Failure,
                payload.AdapterKey,
                infrastructure: changedPaths.Infrastructure));
        }

        var result = await _engine.RenderAsync(
            new DesignEngineRequest(
                worktree,
                payload.ProjectId,
                payload.StudyId,
                payload.Round,
                payload.VariantCount,
                payload.AdapterKey,
                changedPaths.Paths),
            cancellationToken);

        if (!result.Succeeded)
        {
            return Serialize(WorkerDesignRenderResult.Failed(
                StageFor(result.FailureKind),
                result.Failure ?? "The design render failed.",
                result.AdapterKey,
                result.Issues,
                result.Infrastructure));
        }

        return Serialize(WorkerDesignRenderResult.Ok(
            result.AdapterKey,
            result.Manifest,
            result.Variants
                .Select(WorkerDesignRenderedVariant.FromRenderedVariant)
                .ToArray()));
    }

    private static string StageFor(DesignEngineFailureKind kind) => kind switch
    {
        DesignEngineFailureKind.AdapterMissing => WorkerDesignRenderStages.AdapterMissing,
        DesignEngineFailureKind.Validation => WorkerDesignRenderStages.Validation,
        _ => WorkerDesignRenderStages.Render
    };

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);
}
