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
    ILogger<BlazorStaticDesignAdapter> logger) : IProjectDesignAdapter
{
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxDiagnosticLength = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly DesignStudioOptions _options = options.Value;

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

        var request = new DesignRendererRequest
        {
            ProjectPath = Path.GetFullPath(validation.WorktreePath),
            ProjectFile = DesignStudioLayout.WebProjectFile,
            OutputRoot = Path.Combine(outputRoot, "out"),
            CssFile = DesignStudioLayout.WebStylesheet,
            BuildTimeoutSeconds = Math.Max(1, _options.BuildTimeoutSeconds),
            VariantTimeoutSeconds = Math.Max(
                1,
                _options.RenderTimeoutSeconds > _options.BuildTimeoutSeconds
                    ? _options.RenderTimeoutSeconds - _options.BuildTimeoutSeconds
                    : _options.RenderTimeoutSeconds / 2),
            Variants = load.Entries.Select(entry => new DesignRendererVariantRequest
            {
                Id = entry.Id,
                Component = entry.ComponentPath ?? string.Empty,
                Css = entry.CssPath
            }).ToList()
        };

        var requestPath = Path.Combine(outputRoot, "render-request.json");
        var responsePath = Path.Combine(outputRoot, "render-response.json");
        await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request, JsonOptions), cancellationToken);

        var commandLine = ResolveRendererCommand(validation.WorktreePath, requestPath, responsePath);
        if (commandLine is null)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_missing",
                    "The design renderer was not found. Configure DesignStudio:RendererProjectPath or DesignStudio:RendererDllPath, or make src/AgentAtrium.DesignRenderer available in the worktree.")
            ]);
        }

        var environment = RendererEnvironment(outputRoot);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.RenderTimeoutSeconds));

        CommandResult result;
        try
        {
            result = await commands.RunAsync(
                commandLine,
                validation.WorktreePath,
                timeout,
                environment,
                cancellationToken);
        }
        catch (CommandExecutionException ex)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_unavailable",
                    $"The design renderer could not start: {ex.Message}")
            ]);
        }

        if (result.InfrastructureFailure)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_unavailable",
                    "The design renderer could not run through the worker lane: " + Cap(result.Stderr, MaxDiagnosticLength))
            ]);
        }

        if (result.TimedOut)
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "renderer_timeout",
                    $"The design renderer did not finish within {timeout.TotalSeconds:0} seconds and was killed. A blocking component or a very large build is the usual cause.")
            ]);
        }

        if (!File.Exists(responsePath))
        {
            return DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "render_failed",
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
            issues.Add(new DesignValidationIssue(
                "render_failed",
                string.IsNullOrWhiteSpace(response.Error)
                    ? $"The design renderer exited with code {result.ExitCode}. {Diagnostics(result)}"
                    : Cap(response.Error, MaxDiagnosticLength)));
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
                request.OutputRoot,
                variant.HtmlPath,
                _options.MaxHtmlBytes,
                entry.Id,
                "HTML",
                issues,
                cancellationToken);
            var css = await ReadRenderedFileAsync(
                request.OutputRoot,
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

            rendered.Add(new DesignRenderedVariant(
                entry.Id,
                entry.Name,
                entry.Rationale,
                entry.ComponentPath,
                html,
                css,
                entry.ComponentSource,
                []));
        }

        logger.LogInformation(
            "Design render for study {StudyId} round {Round} produced {Rendered} of {Expected} variants through {Renderer}.",
            validation.StudyId,
            validation.Round,
            rendered.Count,
            load.Entries.Count,
            commandLine);

        return issues.Count == 0 && rendered.Count == load.Entries.Count
            ? DesignRenderResult.Ok(rendered)
            : DesignRenderResult.Failed(Distinct(issues));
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

    private string? ResolveRendererCommand(string worktreePath, string requestPath, string responsePath)
    {
        var quote = (string value) => "\"" + value + "\"";

        if (!string.IsNullOrWhiteSpace(_options.RendererDllPath))
        {
            var dll = Path.IsPathRooted(_options.RendererDllPath)
                ? Path.GetFullPath(_options.RendererDllPath)
                : Path.GetFullPath(Path.Combine(worktreePath, _options.RendererDllPath));
            if (!File.Exists(dll))
            {
                return null;
            }

            return $"dotnet {quote(dll)} --request {quote(requestPath)} --response {quote(responsePath)}";
        }

        var project = _options.ResolveRendererProject(worktreePath);
        if (!File.Exists(project))
        {
            return null;
        }

        return $"dotnet run --project {quote(project)} --configuration Debug --no-launch-profile -- "
            + $"--request {quote(requestPath)} --response {quote(responsePath)}";
    }

    private static Dictionary<string, string> RendererEnvironment(string outputRoot)
    {
        var temp = Path.Combine(outputRoot, "tmp");
        var home = Path.Combine(outputRoot, "dotnet-home");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(home);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_HOME"] = home,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["TMPDIR"] = temp
        };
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
