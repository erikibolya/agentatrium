using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Processes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>
/// The project-native adapter: the Designer writes Razor components inside the study's Design Lab
/// folder, this adapter runs the separate renderer process to build the project and render every
/// component through <see cref="Microsoft.AspNetCore.Components.Web.HtmlRenderer"/>, validates the
/// produced HTML/CSS, and returns the artifacts for the store.
/// </summary>
public sealed class BlazorStaticDesignAdapter(
    ICommandRunner commands,
    IOptions<DesignStudioOptions> options,
    ILogger<BlazorStaticDesignAdapter> logger,
    DesignRendererSandbox? sandbox = null) : IProjectDesignAdapter
{
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxDiagnosticLength = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly DesignStudioOptions _options = options.Value;
    private readonly DesignRendererSandbox _sandbox = sandbox ?? new DesignRendererSandbox(options);

    public string Key => DesignStudioOptions.BlazorStaticAdapterKey;

    public Task<DesignValidationResult> ValidateAsync(
        DesignValidationContext context,
        CancellationToken cancellationToken = default)
    {
        var (load, issues) = Load(context);
        if (!load.Succeeded)
        {
            return Task.FromResult(DesignValidationResult.Failed(issues));
        }

        var manifestKind = load.Manifest!.Kind?.Trim();
        if (!string.IsNullOrWhiteSpace(manifestKind)
            && !string.Equals(manifestKind, Key, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new DesignValidationIssue(
                "adapter_mismatch",
                $"The manifest names adapter '{manifestKind}', but this study uses '{Key}'."));
        }

        return Task.FromResult(issues.Count == 0
            ? DesignValidationResult.Ok()
            : DesignValidationResult.Failed(issues));
    }

    public async Task<DesignRenderResult> RenderAsync(
        DesignRenderContext context,
        CancellationToken cancellationToken = default)
    {
        var validation = context.Validation;
        var (load, issues) = Load(validation);
        if (!load.Succeeded)
        {
            return DesignRenderResult.Failed(issues);
        }

        var outputRoot = string.IsNullOrWhiteSpace(context.OutputRoot)
            ? Path.Combine(Path.GetTempPath(), "atrium-design-render", Guid.NewGuid().ToString("N"))
            : Path.GetFullPath(context.OutputRoot);
        Directory.CreateDirectory(outputRoot);

        var rendererDll = ResolveRendererDll(validation.WorktreePath);
        var rendererProject = ResolveRendererProject(validation.WorktreePath);

        var plan = _sandbox.CreatePlan(
            validation.WorktreePath,
            outputRoot,
            rendererDll,
            rendererProject,
            load.Entries.Select(entry => new DesignRendererVariantRequest
            {
                Id = entry.Id,
                Component = entry.ComponentPath ?? string.Empty,
                Css = entry.CssPath
            }).ToList());

        if (!plan.Succeeded || plan.Request is null)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_unavailable",
                    plan.Error ?? "The design renderer sandbox could not be prepared.")
            ]);
        }

        try
        {
        var request = plan.Request;
        await File.WriteAllTextAsync(
            plan.RequestPath,
            JsonSerializer.Serialize(request, JsonOptions),
            cancellationToken);

        var responsePath = plan.ResponsePath;
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.RenderTimeoutSeconds));

        CommandResult result;
        try
        {
            result = await commands.RunAsync(
                plan.CommandLine,
                plan.WorkingDirectory,
                timeout,
                plan.Environment,
                cancellationToken);
        }
        catch (CommandExecutionException ex)
        {
            await TryCleanupAsync(plan);
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_unavailable",
                    $"The design renderer could not start: {ex.Message}")
            ]);
        }
        catch (OperationCanceledException)
        {
            // A killed docker client leaves the container behind; remove it before propagating.
            await TryCleanupAsync(plan);
            throw;
        }

        if (result.InfrastructureFailure)
        {
            await TryCleanupAsync(plan);
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_unavailable",
                    "The design renderer could not run through the worker lane: " + Cap(result.Stderr, MaxDiagnosticLength))
            ]);
        }

        if (result.TimedOut)
        {
            await TryCleanupAsync(plan);
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_timeout",
                    $"The design renderer did not finish within {timeout.TotalSeconds:0} seconds and was killed. A blocking component or a very large build is the usual cause.")
            ]);
        }

        if (!File.Exists(responsePath))
        {
            var infrastructure = LooksLikeRendererInfrastructureFailure(result);
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    infrastructure ? "renderer_unavailable" : "render_failed",
                    $"The design renderer exited with code {result.ExitCode} without a response. {Diagnostics(result)}")
            ]);
        }

        var responseBytes = new FileInfo(responsePath).Length;
        if (responseBytes > MaxResponseBytes)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "size_cap",
                    $"The renderer response is {responseBytes} bytes; the limit is {MaxResponseBytes} bytes.")
            ]);
        }

        DesignRendererResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<DesignRendererResponse>(
                await File.ReadAllTextAsync(responsePath, Encoding.UTF8),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "render_failed",
                    "The renderer response could not be parsed: " + ex.Message)
            ]);
        }

        if (response is null)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue("render_failed", "The renderer returned an empty response.")
            ]);
        }

        if (!response.Succeeded || result.ExitCode != 0)
        {
            issues.AddRange(ReadVariantIssues(response));
            var error = string.IsNullOrWhiteSpace(response.Error)
                ? $"The design renderer exited with code {result.ExitCode}. {Diagnostics(result)}"
                : Cap(response.Error, MaxDiagnosticLength);
            var infrastructure = LooksLikeRendererInfrastructureMessage(response.Error);
            issues.Add(new DesignValidationIssue(
                infrastructure ? "renderer_unavailable" : "render_failed",
                error));
            return DesignRenderResult.Failed(Distinct(issues));
        }

        var rendered = new List<DesignRenderedVariant>();
        foreach (var entry in load.Entries)
        {
            var variant = response.Variants.FirstOrDefault(
                item => string.Equals(item.Id, entry.Id, StringComparison.Ordinal));
            if (variant is null || !string.Equals(variant.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_missing",
                    $"The renderer did not produce variant '{entry.Id}'."));
                continue;
            }

            var html = await ReadRenderedFileAsync(
                plan.HostOutputRoot,
                variant.HtmlPath,
                _options.MaxHtmlBytes,
                entry.Id,
                "HTML",
                issues,
                cancellationToken);
            var css = await ReadRenderedFileAsync(
                plan.HostOutputRoot,
                variant.CssPath,
                _options.MaxCssBytes,
                entry.Id,
                "stylesheet",
                issues,
                cancellationToken);

            if (html is null || css is null)
            {
                continue;
            }

            if (!DesignRenderOutputGuard.HasVariantMarker(html, entry.Id))
            {
                issues.Add(new DesignValidationIssue(
                    "render_output_invalid",
                    $"Variant '{entry.Id}' renderer output has no data-design-variant marker; it is not a rendered variant document."));
                continue;
            }

            var renderedVariant = new DesignRenderedVariant(
                entry.Id,
                entry.Name,
                entry.Rationale,
                entry.ComponentPath,
                html,
                css,
                entry.ComponentSource,
                []);
            var integrity = DesignRenderOutputGuard.Validate(renderedVariant);
            if (integrity.Count > 0)
            {
                issues.AddRange(integrity.Select(issue => new DesignValidationIssue(
                    issue.Code,
                    $"Variant '{entry.Id}': {issue.Message}")));
                continue;
            }

            var security = DesignSecurityValidator.ValidateHtml(html, _options.MaxHtmlBytes)
                .Concat(DesignSecurityValidator.ValidateCss(css, _options.MaxCssBytes))
                .ToArray();
            if (security.Length > 0)
            {
                issues.AddRange(security.Select(issue => new DesignValidationIssue(
                    issue.Code,
                    $"Variant '{entry.Id}': {issue.Message}")));
                continue;
            }

            rendered.Add(renderedVariant);
        }

        logger.LogInformation(
            "Design render for study {StudyId} round {Round} produced {Rendered} of {Expected} variants through {Renderer}.",
            validation.StudyId,
            validation.Round,
            rendered.Count,
            load.Entries.Count,
            plan.Isolation);

        return issues.Count == 0 && rendered.Count == load.Entries.Count
            ? DesignRenderResult.Ok(rendered)
            : DesignRenderResult.Failed(Distinct(issues));
        }
        finally
        {
            DesignSourceSnapshot.Delete(plan.SourceSnapshotPath);
        }
    }

    private (DesignManifestLoadResult Load, List<DesignValidationIssue> Issues) Load(
        DesignValidationContext context)
    {
        var load = DesignManifestLoader.Load(context, _options, requireManifestStudy: true, Key);
        return (load, load.Issues.ToList());
    }

    private async Task<string?> ReadRenderedFileAsync(
        string outputRoot,
        string? relativePath,
        int maxBytes,
        string variantId,
        string kind,
        List<DesignValidationIssue> issues,
        CancellationToken cancellationToken)
    {
        if (!DesignPathPolicy.TryResolveUnderRoot(outputRoot, relativePath, out var fullPath)
            || !File.Exists(fullPath)
            || DesignPathPolicy.HasReparsePointOnPath(outputRoot, fullPath))
        {
            issues.Add(new DesignValidationIssue(
                "render_output_missing",
                $"Variant '{variantId}' has no readable {kind} output: '{relativePath}'."));
            return null;
        }

        var size = new FileInfo(fullPath).Length;
        if (size > maxBytes)
        {
            issues.Add(new DesignValidationIssue(
                "size_cap",
                $"Variant '{variantId}' {kind} is {size} bytes; the limit is {maxBytes} bytes."));
            return null;
        }

        return await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken);
    }

    private static bool LooksLikeRendererInfrastructureMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        string[] markers =
        [
            "out of memory",
            "system.outofmemoryexception",
            "outofmemoryexception",
            "You must install .NET",
            "installed .NET runtime"
        ];
        return markers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeRendererInfrastructureFailure(CommandResult result)
    {
        if (result.ExitCode < 0 || result.ExitCode == 137)
        {
            return true;
        }

        var stderr = result.Stderr ?? string.Empty;
        if (string.IsNullOrWhiteSpace(stderr))
        {
            // A renderer that produced no response and no diagnostics did not get far enough to
            // validate or render the component; treat it as an environment failure, not feedback
            // the Designer could act on.
            return result.ExitCode != 0;
        }

        string[] markers =
        [
            "bwrap:",
            "bubblewrap",
            "creating new namespace failed",
            "resource temporarily unavailable",
            "operation not permitted",
            "prlimit:",
            "permission denied",
            "no such file or directory",
            "cannot open shared object",
            "failed to create",
            "you must install .net",
            "installed .net runtime",
            "exec "
        ];
        return markers.Any(marker => stderr.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private async Task TryCleanupAsync(DesignRendererLaunchPlan plan)
    {
        DesignSourceSnapshot.Delete(plan.SourceSnapshotPath);
        if (string.IsNullOrWhiteSpace(plan.CleanupCommandLine))
        {
            return;
        }

        try
        {
            await commands.RunAsync(
                plan.CleanupCommandLine,
                plan.WorkingDirectory,
                TimeSpan.FromSeconds(15),
                plan.Environment,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is CommandExecutionException or OperationCanceledException)
        {
            logger.LogWarning(ex, "The design renderer sandbox cleanup command did not run.");
        }
    }

    private string? ResolveRendererDll(string worktreePath)
    {
        if (!string.IsNullOrWhiteSpace(_options.RendererDllPath))
        {
            var configured = Path.IsPathRooted(_options.RendererDllPath)
                ? Path.GetFullPath(_options.RendererDllPath)
                : Path.GetFullPath(Path.Combine(worktreePath, _options.RendererDllPath));
            if (File.Exists(configured))
            {
                return configured;
            }
        }

        // A local development/worker checkout often has the renderer built under its own bin
        // folder. Prefer an explicit DesignStudio:RendererDllPath, then fall back to the
        // conventional build output before refusing the sandbox plan.
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var candidate = Path.Combine(
                worktreePath,
                "src",
                "AgentAtrium.DesignRenderer",
                "bin",
                configuration,
                "net10.0",
                "AgentAtrium.DesignRenderer.dll");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private string? ResolveRendererProject(string worktreePath)
    {
        var project = _options.ResolveRendererProject(worktreePath);
        if (File.Exists(project))
        {
            return project;
        }

        // A toy/partial worktree may not carry the platform renderer source. Fall back to the
        // renderer project beside the running host repository when one is available.
        if (string.IsNullOrWhiteSpace(_options.RendererProjectPath)
            || !Path.IsPathRooted(_options.RendererProjectPath))
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                var solution = Path.Combine(directory.FullName, "AgentAtrium.slnx");
                var candidate = Path.Combine(
                    directory.FullName,
                    "src",
                    "AgentAtrium.DesignRenderer",
                    "AgentAtrium.DesignRenderer.csproj");
                if (File.Exists(solution) || File.Exists(candidate))
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    private static IEnumerable<DesignValidationIssue> ReadVariantIssues(DesignRendererResponse response)
    {
        foreach (var variant in response.Variants)
        {
            if (string.Equals(variant.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return new DesignValidationIssue(
                "variant_invalid",
                $"Variant '{variant.Id}' was rejected: {Cap(variant.Error ?? "unknown error", MaxDiagnosticLength)}");
        }
    }

    private static IReadOnlyList<DesignValidationIssue> Distinct(List<DesignValidationIssue> issues) =>
        issues
            .GroupBy(issue => issue.Code + "\u0000" + issue.Message, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();

    private static string Diagnostics(CommandResult result)
    {
        var stderr = Cap(result.Stderr?.Trim() ?? string.Empty, 1200);
        var stdout = Cap(result.Stdout?.Trim() ?? string.Empty, 600);
        return string.IsNullOrWhiteSpace(stderr) && string.IsNullOrWhiteSpace(stdout)
            ? string.Empty
            : "stderr: " + stderr + " stdout: " + stdout;
    }

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…[truncated]";
}
