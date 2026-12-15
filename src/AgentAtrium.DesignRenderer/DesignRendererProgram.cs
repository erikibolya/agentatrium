using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentAtrium.Core.Design;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.DesignRenderer;

/// <summary>
/// The isolated renderer entry point. It receives a request file, copies the read-only source tree
/// into its writable work root, rebuilds Tailwind from the real source, renders each Razor component
/// through <see cref="HtmlRenderer"/> with a stub-only service provider, validates the produced
/// HTML/CSS and writes a response file. It has no database, no secrets and no application services;
/// the sandbox launcher adds the filesystem and network boundary.
/// </summary>
public static class DesignRendererProgram
{
    private const int MaxOutputBytes = 64 * 1024;
    private const int MaxCssBytes = 4 * 1024 * 1024;
    private const int MaxBuildOutputInResponse = 8 * 1024;
    private const int MaxErrorLength = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly Regex BuildOutputPattern = new(
        @"->\s*(?<path>[^\r\n]+?\.dll)\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static async Task<int> Main(string[] args)
    {
        if (HasFlag(args, "--containment-probe"))
        {
            return await ContainmentProbe.RunAsync(args);
        }

        if (args.Length >= 2 && args[0] == "--containment-selftest")
        {
            // Used by the containment tests: one long sleep proves the parent timeout kills the
            // whole renderer tree. It never touches a project or an artifact.
            var seconds = int.TryParse(args[1], out var parsed) ? Math.Clamp(parsed, 1, 300) : 60;
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            return 0;
        }

        var requestPath = ValueAfter(args, "--request");
        var responsePath = ValueAfter(args, "--response");
        if (string.IsNullOrWhiteSpace(requestPath) || string.IsNullOrWhiteSpace(responsePath))
        {
            Console.Error.WriteLine("usage: AgentAtrium.DesignRenderer --request <file> --response <file>");
            return 4;
        }

        DesignRendererRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DesignRendererRequest>(
                await File.ReadAllTextAsync(requestPath, Encoding.UTF8),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("The render request could not be read: " + ex.Message);
            return 4;
        }

        if (request is null)
        {
            Console.Error.WriteLine("The render request is empty.");
            return 4;
        }

        var response = new DesignRendererResponse();
        var exitCode = 3;

        try
        {
            var buildRoot = PrepareBuildRoot(request);
            var build = await BuildProjectAsync(request, buildRoot);
            response.BuildOutput = Cap(build.Output, MaxBuildOutputInResponse);

            if (!build.Succeeded || build.AssemblyPath is null)
            {
                response.Error = "The project build failed." + DescribeBuildFailure(build);
                return await WriteResponseAsync(responsePath, response, 3);
            }

            response.AssemblyPath = build.AssemblyPath;
            var assembly = LoadAssembly(build.AssemblyPath);

            var tailwind = await TailwindCssBuilder.BuildAsync(
                buildRoot,
                request.OutputRoot,
                request.TailwindInput,
                request.TailwindCli,
                request.TailwindTimeoutSeconds,
                CancellationToken.None);

            if (!tailwind.Succeeded)
            {
                response.Error = tailwind.Error;
                return await WriteResponseAsync(responsePath, response, 2);
            }

            var renderOutcome = await RenderVariantsAsync(
                request,
                buildRoot,
                assembly,
                tailwind.Css,
                response);
            response.Succeeded = renderOutcome.Succeeded;
            response.Error = renderOutcome.Error;
            exitCode = renderOutcome.Succeeded ? 0 : 2;
        }
        catch (Exception ex)
        {
            response.Succeeded = false;
            response.Error = "The renderer failed unexpectedly: " + Cap(ex.GetType().Name + ": " + ex.Message, MaxErrorLength);
            exitCode = 4;
        }

        return await WriteResponseAsync(responsePath, response, exitCode);
    }

    private static string PrepareBuildRoot(DesignRendererRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SourceRoot) || string.IsNullOrWhiteSpace(request.WorkRoot))
        {
            throw new InvalidOperationException("The render request must supply a source root and a work root.");
        }

        var source = Path.GetFullPath(request.SourceRoot);
        var work = Path.GetFullPath(request.WorkRoot);
        SourceTreeCopier.Copy(source, work);
        return work;
    }

    private static async Task<RenderOutcome> RenderVariantsAsync(
        DesignRendererRequest request,
        string buildRoot,
        Assembly assembly,
        string? projectCss,
        DesignRendererResponse response)
    {
        var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(
            Path.Combine(buildRoot, request.ProjectFile)))!;

        var services = CreateStubServices();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        foreach (var variant in request.Variants)
        {
            var result = new DesignRendererVariantResult { Id = variant.Id };
            response.Variants.Add(result);

            try
            {
                var componentType = FindComponentType(
                    assembly,
                    buildRoot,
                    projectDirectory,
                    variant.Component);
                if (componentType is null)
                {
                    result.Error = $"The component '{variant.Component}' was not compiled into the project assembly. Check the .razor path and its namespace.";
                    continue;
                }

                using var timeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(Math.Max(1, request.VariantTimeoutSeconds)));

                string? html = null;
                var renderTask = renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var rendered = await renderer.RenderComponentAsync(componentType, ParameterView.Empty);
                    html = rendered.ToHtmlString();
                    return html;
                });

                var completed = await Task.WhenAny(renderTask, Task.Delay(Timeout.Infinite, timeout.Token));
                if (completed != renderTask)
                {
                    result.Error = $"The component did not render within {request.VariantTimeoutSeconds} seconds. Remove the blocking work from the component.";
                    return new RenderOutcome(false, result.Error);
                }

                await renderTask;
                html ??= string.Empty;

                var css = projectCss ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(variant.Css))
                {
                    if (!DesignPathPolicy.TryResolveUnderRoot(buildRoot, variant.Css, out var extraCssPath)
                        || !File.Exists(extraCssPath)
                        || DesignPathPolicy.HasReparsePointOnPath(buildRoot, extraCssPath))
                    {
                        result.Error = $"The design stylesheet '{variant.Css}' is missing, unsafe or a symlink.";
                        continue;
                    }

                    var extra = await File.ReadAllTextAsync(extraCssPath, Encoding.UTF8);
                    css = string.IsNullOrWhiteSpace(css) ? extra : css + "\n" + extra;
                }

                if (string.IsNullOrWhiteSpace(css))
                {
                    result.Error = "The variant has no stylesheet. Add web/src/app.css for a Tailwind build or a design-only stylesheet next to the component.";
                    continue;
                }

                var issues = DesignSecurityValidator.ValidateHtml(html, MaxCssBytes)
                    .Concat(DesignSecurityValidator.ValidateCss(css, MaxCssBytes))
                    .ToList();

                if (issues.Count > 0)
                {
                    result.Issues = issues;
                    result.Error = string.Join(" ", issues.Select(issue => issue.Message));
                    continue;
                }

                var document = BuildDocument(variant.Id, html);
                var variantDirectory = Path.Combine(request.OutputRoot, variant.Id);
                Directory.CreateDirectory(variantDirectory);
                await File.WriteAllTextAsync(Path.Combine(variantDirectory, "index.html"), document, Encoding.UTF8);
                await File.WriteAllTextAsync(Path.Combine(variantDirectory, "app.css"), css, Encoding.UTF8);

                result.Status = "ok";
                result.HtmlPath = variant.Id + "/index.html";
                result.CssPath = variant.Id + "/app.css";
            }
            catch (Exception ex)
            {
                result.Error = Cap(ex.GetType().Name + ": " + ex.Message, MaxErrorLength);
            }
        }

        var failed = response.Variants.Where(variant => variant.Status != "ok").ToArray();
        return failed.Length == 0
            ? new RenderOutcome(true, null)
            : new RenderOutcome(
                false,
                "One or more variants failed: " + string.Join(" | ", failed.Select(variant =>
                    variant.Id + ": " + (variant.Error ?? "unknown error"))));
    }

    private static ServiceProvider CreateStubServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime, ThrowingJsRuntime>();
        return services.BuildServiceProvider();
    }

    private static string BuildDocument(string variantId, string body) =>
        "<!DOCTYPE html>\n"
        + "<html lang=\"en\">\n"
        + "<head>\n"
        + "<meta charset=\"utf-8\">\n"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
        + "<title>Design variant " + variantId + "</title>\n"
        + "<link rel=\"stylesheet\" href=\"assets/app.css\">\n"
        + "</head>\n"
        + "<body>\n"
        + "<div data-design-variant=\"" + variantId + "\">" + body + "</div>\n"
        + "</body>\n"
        + "</html>\n";

    private static Assembly LoadAssembly(string assemblyPath)
    {
        var resolver = new AssemblyDependencyResolver(assemblyPath);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = resolver.ResolveAssemblyToPath(name);
            return path is null ? null : context.LoadFromAssemblyPath(path);
        };

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
    }

    private static Type? FindComponentType(
        Assembly assembly,
        string buildRoot,
        string projectDirectory,
        string componentPath)
    {
        var normalized = componentPath.Replace('\\', '/').TrimStart('/');
        var projectRelative = normalized;

        var projectRootPrefix = Path.GetRelativePath(buildRoot, projectDirectory).Replace('\\', '/');
        if (projectRootPrefix is not "." and not ""
            && normalized.StartsWith(projectRootPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            projectRelative = normalized[(projectRootPrefix.Length + 1)..];
        }

        var identifier = "/" + projectRelative;
        foreach (var item in assembly.GetCustomAttributes<RazorCompiledItemAttribute>())
        {
            if (string.Equals(item.Identifier, identifier, StringComparison.OrdinalIgnoreCase))
            {
                return item.Type;
            }
        }

        var rootNamespace = ReadRootNamespace(projectDirectory);
        var relative = projectRelative.Replace('\\', '/');
        const string razorExtension = ".razor";
        if (relative.EndsWith(razorExtension, StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[..^razorExtension.Length];
        }

        var typeName = rootNamespace + "." + string.Join(
            ".",
            relative.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => segment.Replace('-', '_')));

        return assembly.GetType(typeName, throwOnError: false);
    }

    private static string ReadRootNamespace(string projectDirectory)
    {
        var projectFile = Directory.EnumerateFiles(projectDirectory, "*.csproj")
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();

        if (projectFile is not null)
        {
            try
            {
                var document = XDocument.Load(projectFile);
                var configured = document.Descendants()
                    .FirstOrDefault(element => element.Name.LocalName == "RootNamespace")
                    ?.Value.Trim();
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    return configured;
                }

                return Path.GetFileNameWithoutExtension(projectFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                // Fall through to the folder name.
            }
        }

        return Path.GetFileName(projectDirectory);
    }

    private static async Task<BuildResult> BuildProjectAsync(DesignRendererRequest request, string buildRoot)
    {
        var projectFile = Path.GetFullPath(Path.Combine(buildRoot, request.ProjectFile));
        if (!File.Exists(projectFile))
        {
            return new BuildResult(false, null, string.Empty, $"The project file '{request.ProjectFile}' does not exist.");
        }

        var dotnet = ResolveDotnet();
        var startInfo = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = buildRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(projectFile);
        startInfo.ArgumentList.Add("--configuration");
        startInfo.ArgumentList.Add("Debug");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("m");

        ApplyCleanEnvironment(startInfo);

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(Math.Max(1, request.BuildTimeoutSeconds)));

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                return new BuildResult(
                    false,
                    null,
                    Cap(await stdout, MaxOutputBytes),
                    $"The project build did not finish within {request.BuildTimeoutSeconds} seconds and was killed.");
            }

            var text = await stdout;
            var error = await stderr;
            output.Append(text);
            if (!string.IsNullOrWhiteSpace(error))
            {
                output.AppendLine();
                output.Append(error);
            }

            if (process.ExitCode != 0)
            {
                return new BuildResult(false, null, Cap(output.ToString(), MaxOutputBytes), string.Empty);
            }

            var match = BuildOutputPattern.Matches(text)
                .Cast<Match>()
                .LastOrDefault();
            var assemblyPath = match?.Groups["path"].Value.Trim();
            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            {
                assemblyPath = ResolveConventionalAssemblyPath(projectFile);
            }

            return assemblyPath is not null && File.Exists(assemblyPath)
                ? new BuildResult(true, assemblyPath, Cap(output.ToString(), MaxOutputBytes), string.Empty)
                : new BuildResult(
                    false,
                    null,
                    Cap(output.ToString(), MaxOutputBytes),
                    "The build succeeded but its output assembly could not be located.");
        }
        catch (Exception ex)
        {
            return new BuildResult(false, null, Cap(output.ToString(), MaxOutputBytes), ex.Message);
        }
    }

    private static string? ResolveConventionalAssemblyPath(string projectFile)
    {
        var projectDirectory = Path.GetDirectoryName(projectFile)!;
        var assemblyName = Path.GetFileNameWithoutExtension(projectFile);

        foreach (var configurationDirectory in new[] { "Debug", "Release" })
        {
            var bin = Path.Combine(projectDirectory, "bin", configurationDirectory);
            if (!Directory.Exists(bin))
            {
                continue;
            }

            foreach (var candidate in Directory.EnumerateFiles(bin, assemblyName + ".dll", SearchOption.AllDirectories))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string ResolveDotnet()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host))
        {
            return host;
        }

        return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    }

    private static void ApplyCleanEnvironment(ProcessStartInfo startInfo)
    {
        startInfo.Environment.Clear();
        string[] allowed = OperatingSystem.IsWindows()
            ?
            [
                "PATH", "SystemRoot", "windir", "COMSPEC", "PATHEXT", "TEMP", "TMP",
                "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
                "ProgramData", "ProgramFiles", "CommonProgramFiles", "SystemDrive",
                "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES"
            ]
            :
            [
                "PATH", "HOME", "TMPDIR", "LANG", "LC_ALL", "DOTNET_ROOT", "DOTNET_CLI_HOME",
                "NUGET_PACKAGES"
            ];

        foreach (var name in allowed)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                startInfo.Environment[name] = value;
            }
        }

        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        // Never let a renderer-scoped DOTNET_CLI_HOME add its .dotnet\tools path to the user PATH.
        startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        // Concurrent full suites each render fixtures in their own temporary worktrees; never
        // reuse or share MSBuild server nodes across those isolated builds.
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["MSBUILDTERMINALLOGGER"] = "off";
        startInfo.Environment["UseSharedCompilation"] = "false";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process exited in between.
        }
    }

    private static async Task<int> WriteResponseAsync(
        string responsePath,
        DesignRendererResponse response,
        int exitCode)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(responsePath));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(
                responsePath,
                JsonSerializer.Serialize(response, JsonOptions),
                Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("The render response could not be written: " + ex.Message);
            return 4;
        }

        return exitCode;
    }

    private static string DescribeBuildFailure(BuildResult build)
    {
        var detail = string.IsNullOrWhiteSpace(build.Detail) ? string.Empty : " " + build.Detail;
        var tail = Tail(build.Output, 1200);
        return detail + (string.IsNullOrWhiteSpace(tail) ? string.Empty : Environment.NewLine + tail);
    }

    private static string? ValueAfter(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(argument => string.Equals(argument, name, StringComparison.Ordinal));

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…[truncated]";

    private static string Tail(string value, int max) =>
        value.Length <= max ? value : "…" + value[^max..];

    private sealed record BuildResult(bool Succeeded, string? AssemblyPath, string Output, string Detail);

    private sealed record RenderOutcome(bool Succeeded, string? Error);

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://design.local/", "http://design.local/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
            // Design components are static; navigation is not part of a variant.
        }
    }

    private sealed class ThrowingJsRuntime : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException(
                $"The design component called JavaScript ('{identifier}'). Design variants are static and cannot use JS interop.");

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) =>
            throw new InvalidOperationException(
                $"The design component called JavaScript ('{identifier}'). Design variants are static and cannot use JS interop.");
    }
}
