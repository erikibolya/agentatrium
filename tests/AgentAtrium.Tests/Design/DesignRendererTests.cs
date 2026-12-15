using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Processes;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Design;

/// <summary>
/// The renderer slice of the Design Studio: a real two-variant Razor fixture is built and rendered
/// by the separate renderer process, the allowed-path and security rules reject a malicious
/// variant, and the renderer process is proven to have no production dependencies.
/// </summary>
[Collection(DesignRendererProcessCollection.Name)]
public sealed class DesignRendererTests
{
    private static readonly Regex HexHash = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    [Fact]
    public async Task DS07_TwoVariantFixtureRendersValidHtmlAndCssThroughTheRealRenderer()
    {
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        var adapter = CreateAdapter(options);
        var context = fixture.Context();

        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());

        var outputRoot = DesignRenderFixture.NewOutputRoot("ds07");
        var render = await adapter.RenderAsync(new DesignRenderContext(context, outputRoot));

        Assert.True(render.Succeeded, render.Describe());
        Assert.Equal(2, render.Variants.Count);
        Assert.Contains(render.Variants, variant => variant.Id == "a");
        Assert.Contains(render.Variants, variant => variant.Id == "b");

        var store = new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance);
        var hashes = new List<string>();

        foreach (var variant in render.Variants)
        {
            var variantId = Guid.NewGuid();
            var stored = await store.SaveAsync(
                context.ProjectId,
                context.StudyId,
                context.Round,
                variantId,
                variant);

            Assert.Matches(HexHash, stored.ContentHash);
            Assert.Equal(
                DesignStudioLayout.VariantRenderPath(context.ProjectId, context.StudyId, context.Round, variantId),
                stored.RenderPath);
            Assert.Equal(
                DesignStudioLayout.VariantCssPath(context.ProjectId, context.StudyId, context.Round, variantId),
                stored.CssPath);

            var htmlFile = await store.OpenAsync(
                context.ProjectId,
                context.StudyId,
                context.Round,
                variantId,
                "index.html");
            Assert.NotNull(htmlFile);
            Assert.Equal("text/html; charset=utf-8", htmlFile!.ContentType);
            var html = await File.ReadAllTextAsync(htmlFile.Path);
            Assert.Contains($"data-design-variant=\"{variant.Id}\"", html);
            Assert.Contains(
                variant.Id == "a" ? "Compact rail" : "Wide studio",
                html,
                StringComparison.Ordinal);
            Assert.Contains("href=\"assets/app.css\"", html);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);

            var cssFile = await store.OpenAsync(
                context.ProjectId,
                context.StudyId,
                context.Round,
                variantId,
                "app.css");
            Assert.NotNull(cssFile);
            Assert.Equal("text/css; charset=utf-8", cssFile!.ContentType);
            var css = await File.ReadAllTextAsync(cssFile.Path);
            Assert.Contains("color-scheme: light", css);
            Assert.True(css.Length > 20, "The real project stylesheet must be copied next to the variant.");

            var componentFile = Path.Combine(
                stored.VariantDirectory,
                "component",
                Path.GetFileName(variant.ComponentPath!));
            Assert.True(File.Exists(componentFile), "The component source snapshot must be stored.");
            Assert.Contains("variant-", await File.ReadAllTextAsync(componentFile));

            var manifestFile = Path.Combine(stored.VariantDirectory, "manifest.json");
            Assert.True(File.Exists(manifestFile), "Every stored variant carries a hash manifest.");
            var manifest = await File.ReadAllTextAsync(manifestFile);
            Assert.Contains(stored.ContentHash, manifest);

            hashes.Add(stored.ContentHash);
        }

        Assert.Equal(2, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task DS07_FixtureActuallyRendersInsideTheDockerSandbox()
    {
        // Unlike the process-isolation fixture below, this test runs the untrusted Razor build
        // inside the real boundary used in production: no network, a read-only source mount, a
        // read-only root, a non-root user and CPU/memory/pid limits.
        var rendererDll = RendererDllPath();
        Assert.True(File.Exists(rendererDll), $"The renderer must be built at {rendererDll}.");

        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        options.AllowUnsandboxedRenderer = false;
        options.Isolation = "docker";
        options.RendererDllPath = rendererDll;
        options.RendererImage = Environment.GetEnvironmentVariable("ATRIUM_DESIGN_RENDERER_IMAGE")
            ?? "mcr.microsoft.com/dotnet/sdk:10.0";
        options.RenderTimeoutSeconds = 300;
        options.BuildTimeoutSeconds = 240;

        var adapter = CreateAdapter(options);
        var context = fixture.Context();
        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());

        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds07-docker")));

        Assert.True(render.Succeeded, render.Describe());
        Assert.Equal(2, render.Variants.Count);
        Assert.All(render.Variants, variant =>
        {
            Assert.Contains($"data-design-variant=\"{variant.Id}\"", variant.Html);
            Assert.DoesNotContain("<script", variant.Html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("color-scheme: light", variant.Css);
        });
    }

    [Fact]
    public async Task DS07_TailwindIsRebuiltFromTheRealSourceInsteadOfCopyingTheCommittedStylesheet()
    {
        using var fixture = DesignRenderFixture.Create();
        fixture.AddTailwindSource();
        fixture.AddStaleCommittedStylesheet();
        var cli = fixture.AddFakeTailwindCli();

        var options = DesignRenderFixture.Options();
        options.TailwindCliPath = cli;
        var adapter = CreateAdapter(options);
        var context = fixture.Context();

        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());

        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds07-tailwind")));

        Assert.True(render.Succeeded, render.Describe());
        var css = string.Join("\n", render.Variants.Select(variant => variant.Css));
        Assert.Contains(".generated-from-design-source", css);
        Assert.DoesNotContain("STALE-COMMITTED-STYLESHEET", css);
    }

    [Fact]
    public async Task DS07_ProcessTailwindResolutionHonorsConfiguredTailwindRootWithRealSourcePresent()
    {
        using var fixture = DesignRenderFixture.Create();
        fixture.AddTailwindSource();
        fixture.AddStaleCommittedStylesheet();
        var tailwindRoot = Path.Combine(fixture.Root, "tailwind");
        fixture.AddFakeTailwindInstall(tailwindRoot);

        var options = DesignRenderFixture.Options();
        Assert.Equal("process", options.Isolation);
        options.TailwindRoot = tailwindRoot;
        options.TailwindCliPath = null;
        var adapter = CreateAdapter(options);
        var context = fixture.Context();

        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());
        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds07-tailwind-root")));

        Assert.True(render.Succeeded, render.Describe());
        var css = string.Join("\n", render.Variants.Select(variant => variant.Css));
        Assert.Contains(".generated-from-design-source", css);
        Assert.DoesNotContain("STALE-COMMITTED-STYLESHEET", css);
    }

    [Fact]
    public async Task DS07_ProcessTailwindResolutionDetectsHostCheckoutInstallWithRealSourcePresent()
    {
        var hostCheckout = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-host-checkout",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hostCheckout);
        var hostBase = Path.Combine(
            hostCheckout,
            "src",
            "AgentAtrium.Worker",
            "bin",
            "Debug",
            "net10.0");
        Directory.CreateDirectory(hostBase);
        await File.WriteAllTextAsync(Path.Combine(hostCheckout, "AgentAtrium.slnx"), "<Solution />");

        try
        {
            using var fixture = DesignRenderFixture.Create();
            fixture.AddTailwindSource();
            fixture.AddStaleCommittedStylesheet();
            fixture.AddFakeTailwindInstall(Path.Combine(hostCheckout, "web"));

            var options = DesignRenderFixture.Options();
            options.TailwindRoot = Path.Combine(fixture.Root, "missing-tailwind-root");
            options.TailwindCliPath = null;
            var sandbox = new DesignRendererSandbox(Options.Create(options), hostBase);
            var adapter = new BlazorStaticDesignAdapter(
                new ProcessCommandRunner(),
                Options.Create(options),
                NullLogger<BlazorStaticDesignAdapter>.Instance,
                sandbox);
            var context = fixture.Context();

            var validation = await adapter.ValidateAsync(context);
            Assert.True(validation.Succeeded, validation.Describe());
            var render = await adapter.RenderAsync(
                new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds07-host-tailwind")));

            Assert.True(render.Succeeded, render.Describe());
            var css = string.Join("\n", render.Variants.Select(variant => variant.Css));
            Assert.Contains(".generated-from-design-source", css);
            Assert.DoesNotContain("STALE-COMMITTED-STYLESHEET", css);
        }
        finally
        {
            try
            {
                Directory.Delete(hostCheckout, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leaked temp folder must not fail the assertion.
            }
        }
    }

    [Fact]
    public void DS10_ProcessPlanPreservesTheHostNuGetPackageCache()
    {
        using var fixture = DesignRenderFixture.Create();
        var cache = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-nuget",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cache);
        try
        {
            var options = DesignRenderFixture.Options();
            options.NuGetCachePath = cache;
            var sandbox = new DesignRendererSandbox(Options.Create(options));
            var plan = sandbox.CreatePlan(
                fixture.Root,
                DesignRenderFixture.NewOutputRoot("ds10-nuget"),
                rendererDll: null,
                rendererProject: options.RendererProjectPath,
                fixture.Variants());

            Assert.True(plan.Succeeded, plan.Error);
            Assert.NotNull(plan.Environment);
            Assert.Equal(
                Path.GetFullPath(cache),
                plan.Environment!["NUGET_PACKAGES"]);

            // Without an explicit override the host profile NuGet cache (or NUGET_PACKAGES) is
            // still preserved instead of falling into the isolated temporary profile.
            var defaultOptions = DesignRenderFixture.Options();
            defaultOptions.NuGetCachePath = null;
            var defaultPlan = new DesignRendererSandbox(Options.Create(defaultOptions)).CreatePlan(
                fixture.Root,
                DesignRenderFixture.NewOutputRoot("ds10-nuget-default"),
                rendererDll: null,
                rendererProject: defaultOptions.RendererProjectPath,
                fixture.Variants());
            Assert.True(defaultPlan.Succeeded, defaultPlan.Error);
            Assert.True(defaultPlan.Environment!.TryGetValue("NUGET_PACKAGES", out var hostCache));
            Assert.False(string.IsNullOrWhiteSpace(hostCache));
        }
        finally
        {
            try
            {
                Directory.Delete(cache, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task DS08_AComponentOutsideTheStudyFolderFailsValidationWithAnActionableMessage()
    {
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        var adapter = CreateAdapter(options);
        var context = fixture.Context();

        var manifest = $$"""
            {
              "study": "{{fixture.StudyId:N}}",
              "kind": "blazor-static",
              "variants": [
                {
                  "id": "a",
                  "name": "Production page",
                  "rationale": "Not a variant.",
                  "component": "Components/Dashboard/Dashboard.razor"
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(fixture.ManifestPath, manifest);

        var validation = await adapter.ValidateAsync(context);

        Assert.False(validation.Succeeded);
        Assert.Contains(validation.Issues, issue => issue.Code == "path_not_allowed");
        Assert.Contains(
            "outside the allowed folder",
            validation.Describe(),
            StringComparison.OrdinalIgnoreCase);

        // A changed production file is rejected even when the manifest itself is well formed.
        var changed = fixture.Context(
            [DesignStudioLayout.ManifestPath(fixture.StudyId), "src/AgentAtrium.Web/Program.cs"]);
        var changedValidation = await adapter.ValidateAsync(changed);
        Assert.False(changedValidation.Succeeded);
        Assert.Contains(changedValidation.Issues, issue => issue.Code == "path_not_allowed");
        Assert.Contains("src/AgentAtrium.Web/Program.cs", changedValidation.Describe());
    }

    [Fact]
    public async Task DS09_ScriptExternalResourceFormAndOversizedOutputAreRejected()
    {
        var html = """
            <div>
              <script>alert('x')</script>
              <iframe src="https://evil.example"></iframe>
              <form action="https://evil.example"><button>Send</button></form>
              <img src="https://evil.example/pixel.png">
              <button onclick="alert(1)">Click</button>
              <a href="javascript:alert(1)">Go</a>
              <a href="/tasks">Production route</a>
              <a href="~/admin">Razor production route</a>
              <object data="x"></object>
              <embed src="x">
              <meta http-equiv="refresh" content="0;url=https://evil.example">
            </div>
            """;

        var issues = DesignSecurityValidator.ValidateHtml(html, 1024 * 1024);
        Assert.Contains(issues, issue => issue.Code == "script");
        Assert.Contains(issues, issue => issue.Code == "iframe");
        Assert.Contains(issues, issue => issue.Code == "form");
        Assert.Contains(issues, issue => issue.Code == "external_resource");
        Assert.Contains(issues, issue => issue.Code == "event_handler");
        Assert.Contains(issues, issue => issue.Code == "javascript_url");
        Assert.Contains(issues, issue => issue.Code == "production_route");
        Assert.Contains(issues, issue => issue.Code == "object");
        Assert.Contains(issues, issue => issue.Code == "embed");
        Assert.Contains(issues, issue => issue.Code == "meta_refresh");
        Assert.DoesNotContain(
            DesignSecurityValidator.ValidateHtml("<a href=\"assets/app.css\">Local asset</a>", 1024 * 1024),
            issue => issue.Code == "production_route");

        var cssIssues = DesignSecurityValidator.ValidateCss(
            "@import url(https://evil.example/app.css); .x { background: url('//evil.example/x.png'); }",
            1024 * 1024);
        Assert.Contains(cssIssues, issue => issue.Code == "external_import");
        Assert.Contains(cssIssues, issue => issue.Code == "external_resource");

        var cssRouteIssues = DesignSecurityValidator.ValidateCss(
            ".route { background: url('/tasks'); }",
            1024 * 1024);
        Assert.Contains(cssRouteIssues, issue => issue.Code == "production_route");

        // Inline CSS cannot smuggle what an external stylesheet is not allowed to contain.
        var styledHtml = """
            <div style="background: url('//evil.example/x.png')">
              <style>@import url(https://evil.example/app.css);</style>
            </div>
            """;
        var styledIssues = DesignSecurityValidator.ValidateHtml(styledHtml, 1024 * 1024);
        Assert.Contains(
            styledIssues,
            issue => issue.Code == "external_import"
                && issue.Message.Contains("inline stylesheet", StringComparison.Ordinal));
        Assert.Contains(
            styledIssues,
            issue => issue.Code == "external_resource"
                && issue.Message.Contains("inline style attribute", StringComparison.Ordinal));

        var sizeIssues = DesignSecurityValidator.ValidateHtml("<p>ok</p>", 4);
        Assert.Contains(sizeIssues, issue => issue.Code == "size_cap");

        // The static fallback adapter surfaces the same validation before anything is stored.
        using var fixture = DesignRenderFixture.Create();
        var studyFolder = fixture.StudyFolder;
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, studyFolder.Replace('/', Path.DirectorySeparatorChar), "Bad.html"),
            "<div><script>alert(1)</script></div>");
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, studyFolder.Replace('/', Path.DirectorySeparatorChar), "bad.css"),
            ".bad { color: red; }");
        await File.WriteAllTextAsync(fixture.ManifestPath, $$"""
            {
              "study": "{{fixture.StudyId:N}}",
              "kind": "static-html",
              "variants": [
                {
                  "id": "bad",
                  "name": "Bad variant",
                  "rationale": "Malicious.",
                  "html": "{{studyFolder}}/Bad.html",
                  "css": "{{studyFolder}}/bad.css"
                }
              ]
            }
            """);

        var options = DesignRenderFixture.Options();
        var staticAdapter = new StaticHtmlDesignAdapter(Options.Create(options));
        var validation = await staticAdapter.ValidateAsync(fixture.Context());
        Assert.False(validation.Succeeded);
        Assert.Contains(validation.Issues, issue => issue.Code == "script");
        Assert.Contains("remove it", validation.Describe(), StringComparison.OrdinalIgnoreCase);

        // The store refuses a traversal asset name even for otherwise safe content.
        var store = new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance);
        var exception = await Assert.ThrowsAsync<DesignArtifactStoreException>(() =>
            store.SaveAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                new DesignRenderedVariant(
                    "a",
                    "Valid",
                    "Valid",
                    null,
                    "<div>ok</div>",
                    ".x { color: red; }",
                    "<div>ok</div>",
                    [new DesignArtifactAsset("../evil.png", [1, 2, 3], "image/png")])));
        Assert.Contains("relative path", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DS09_StaticCompleteDocumentLinksTheStoredStylesheetAndCarriesTheVariantMarker()
    {
        using var fixture = DesignRenderFixture.Create();
        var studyFolder = fixture.StudyFolder;
        var studyDirectory = Path.Combine(fixture.Root, studyFolder.Replace('/', Path.DirectorySeparatorChar));
        await File.WriteAllTextAsync(
            Path.Combine(studyDirectory, "Complete.html"),
            """
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <link rel="stylesheet" href="app.css">
            </head>
            <body>
              <h1>Complete document</h1>
            </body>
            </html>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(studyDirectory, "complete.css"),
            "html { color-scheme: light; } .complete { color: rgb(17 24 39); }");
        await File.WriteAllTextAsync(fixture.ManifestPath, $$"""
            {
              "study": "{{fixture.StudyId:N}}",
              "kind": "static-html",
              "variants": [
                {
                  "id": "complete",
                  "name": "Complete document",
                  "rationale": "A hand-written complete document.",
                  "html": "{{studyFolder}}/Complete.html",
                  "css": "{{studyFolder}}/complete.css"
                }
              ]
            }
            """);

        var options = DesignRenderFixture.Options();
        var staticAdapter = new StaticHtmlDesignAdapter(Options.Create(options));
        var context = fixture.Context();
        var validation = await staticAdapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());
        var render = await staticAdapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds09-static")));

        Assert.True(render.Succeeded, render.Describe());
        var variant = Assert.Single(render.Variants);
        Assert.Contains("data-design-variant=\"complete\"", variant.Html);
        Assert.Contains("href=\"assets/app.css\"", variant.Html);
        Assert.DoesNotContain("href=\"app.css\"", variant.Html);
        Assert.Contains("color-scheme: light", variant.Css);
    }

    [Fact]
    public async Task DS10_MisconfiguredRendererFailsWithActionableInfrastructureErrorAndNoVariants()
    {
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        options.Isolation = "process";
        options.AllowUnsandboxedRenderer = false;
        var adapter = CreateAdapter(options);
        var engine = new DesignRenderEngine(
            new DesignAdapterRegistry([adapter], options),
            Options.Create(options));

        var result = await engine.RenderAsync(new DesignEngineRequest(
            fixture.Root,
            Guid.NewGuid(),
            fixture.StudyId,
            1,
            2,
            DesignStudioOptions.BlazorStaticAdapterKey,
            fixture.ChangedPaths()));

        Assert.False(result.Succeeded);
        Assert.Equal(DesignEngineFailureKind.Render, result.FailureKind);
        Assert.True(result.Infrastructure);
        Assert.Contains("AllowUnsandboxedRenderer", result.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unsandboxed", result.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.Variants);
    }

    [Fact]
    public async Task DS10_RendererHasNoProductionReferencesAndItsSandboxDeniesNetworkSecretsAndWrites()
    {
        var rendererDll = RendererDllPath();
        Assert.True(File.Exists(rendererDll), $"The renderer must be built at {rendererDll}.");

        // Load from bytes so the renderer DLL is not locked while a later test runs
        // `dotnet run --project` and rebuilds it.
        var assembly = Assembly.Load(await File.ReadAllBytesAsync(rendererDll));
        var references = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .ToArray();
        Assert.Contains("AgentAtrium.Core", references);
        Assert.DoesNotContain("AgentAtrium.Infrastructure", references);
        Assert.DoesNotContain("AgentAtrium.Web", references);
        Assert.DoesNotContain("Npgsql", references);
        Assert.DoesNotContain("Microsoft.EntityFrameworkCore", references);

        // The sandbox plan carries the real isolation boundary: no network, a read-only root and
        // source, non-root, dropped capabilities, and CPU/memory/pid limits.
        using var fixture = DesignRenderFixture.Create();
        var dockerOptions = DesignRenderFixture.Options();
        dockerOptions.Isolation = "docker";
        dockerOptions.RendererDllPath = rendererDll;
        dockerOptions.RendererImage = "mcr.microsoft.com/dotnet/aspnet:10.0";
        var sandbox = new DesignRendererSandbox(Options.Create(dockerOptions));
        var plan = sandbox.CreatePlan(
            fixture.Root,
            DesignRenderFixture.NewOutputRoot("ds10-plan"),
            rendererDll,
            rendererProject: null,
            fixture.Variants());
        Assert.True(plan.Succeeded, plan.Error);
        var command = plan.CommandLine;
        Assert.Contains("\"--network\" \"none\"", command);
        Assert.Contains("\"--read-only\"", command);
        Assert.Contains("\"--cap-drop\" \"ALL\"", command);
        Assert.Contains("no-new-privileges", command);
        Assert.Contains("\"--memory\"", command);
        Assert.Contains("\"--cpus\"", command);
        Assert.Contains("\"--pids-limit\"", command);
        Assert.Contains("\"--user\"", command);
        Assert.Contains("readonly", command);
        Assert.DoesNotContain("ConnectionStrings", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OPENCODE", command, StringComparison.OrdinalIgnoreCase);

        // A plain child process is never an accepted production boundary: without the explicit
        // development switch the adapter refuses to start untrusted design C#.
        var refusedOptions = DesignRenderFixture.Options();
        refusedOptions.Isolation = "process";
        refusedOptions.AllowUnsandboxedRenderer = false;
        var refused = await CreateAdapter(refusedOptions).RenderAsync(
            new DesignRenderContext(fixture.Context(), DesignRenderFixture.NewOutputRoot("ds10-refused")));
        Assert.False(refused.Succeeded);
        Assert.Contains("unsandboxed", refused.Describe(), StringComparison.OrdinalIgnoreCase);

        // The adapter passes only sandbox/renderer-safe variables; the host connection string and
        // OpenCode secrets are not part of the child environment.
        var capturing = new CapturingCommandRunner();
        var adapter = new BlazorStaticDesignAdapter(
            capturing,
            Options.Create(DesignRenderFixture.Options()),
            NullLogger<BlazorStaticDesignAdapter>.Instance);

        var result = await adapter.RenderAsync(
            new DesignRenderContext(fixture.Context(), DesignRenderFixture.NewOutputRoot("ds10-adapter")));

        Assert.False(result.Succeeded);
        Assert.NotNull(capturing.Environment);
        Assert.Contains("--request", capturing.CommandLine);
        Assert.DoesNotContain(
            capturing.Environment!.Keys,
            key => key.Contains("ConnectionStrings", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            capturing.Environment.Keys,
            key => key.Contains("OPENCODE", StringComparison.OrdinalIgnoreCase)
                || key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                || key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
                || key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase));

        // Actively prove the denials inside the real boundary. Docker is the CI/local sandbox that
        // matches the deployment option; without it the test fails rather than silently passing.
        await AssertSandboxProbeAsync(rendererDll);

        // A real renderer process that ignores the wall clock is killed together with its tree.
        var runner = new ProcessCommandRunner();
        var timeout = await runner.RunAsync(
            $"dotnet \"{rendererDll}\" --containment-selftest 30",
            RepositoryRoot.Path,
            TimeSpan.FromSeconds(1),
            environment: null,
            CancellationToken.None);

        Assert.True(timeout.TimedOut, "The renderer containment timeout must kill the process.");
        Assert.False(timeout.Succeeded);
        Assert.True(
            timeout.Duration < TimeSpan.FromSeconds(20),
            $"The renderer was not killed promptly: {timeout.Duration}.");
    }

    [Fact]
    public async Task DS10_SandboxMountsASanitizedSourceSnapshotWithoutSecretsOrGitMetadata()
    {
        var rendererDll = RendererDllPath();
        Assert.True(File.Exists(rendererDll), $"The renderer must be built at {rendererDll}.");

        using var fixture = DesignRenderFixture.Create();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, ".env"), "ATRIUM_SECRET_TOKEN=host-only\n");
        var gitDirectory = Path.Combine(fixture.Root, ".git");
        Directory.CreateDirectory(gitDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(gitDirectory, "config"),
            "[remote \"origin\"]\n\turl = https://token@example.test/repo.git\n");
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "src", "AgentAtrium.Web", "appsettings.Production.json"),
            "{\"ConnectionStrings\":{\"Atrium\":\"Host=production\"}}");

        var options = DesignRenderFixture.Options();
        options.Isolation = "docker";
        options.RendererDllPath = rendererDll;
        options.RendererImage = "mcr.microsoft.com/dotnet/sdk:10.0";
        var sandbox = new DesignRendererSandbox(Options.Create(options));
        var plan = sandbox.CreatePlan(
            fixture.Root,
            DesignRenderFixture.NewOutputRoot("ds10-snapshot"),
            rendererDll,
            rendererProject: null,
            fixture.Variants());

        try
        {
            Assert.True(plan.Succeeded, plan.Error);
            Assert.NotNull(plan.SourceSnapshotPath);
            Assert.NotEqual(Path.GetFullPath(fixture.Root), Path.GetFullPath(plan.SourceSnapshotPath!));

            // The untrusted component can only read this sanitized tree. Nothing secret travels
            // with it, but the real Design Lab source does.
            Assert.False(File.Exists(Path.Combine(plan.SourceSnapshotPath!, ".env")));
            Assert.False(Directory.Exists(Path.Combine(plan.SourceSnapshotPath!, ".git")));
            Assert.False(File.Exists(Path.Combine(
                plan.SourceSnapshotPath!,
                "src",
                "AgentAtrium.Web",
                "appsettings.Production.json")));
            Assert.True(File.Exists(Path.Combine(
                plan.SourceSnapshotPath!,
                fixture.StudyFolder.Replace('/', Path.DirectorySeparatorChar),
                "VariantA.razor")));
            Assert.Contains(
                plan.SourceSnapshotPath!.Replace('\\', '/'),
                plan.CommandLine,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "source=" + fixture.Root.Replace('\\', '/'),
                plan.CommandLine,
                StringComparison.Ordinal);
        }
        finally
        {
            DesignRendererSandbox.DiscardSnapshot(plan);
        }
    }

    [Fact]
    public void DS10_BubblewrapPlanHasNamespacesReadOnlyMountsAndResourceLimits()
    {
        if (!OperatingSystem.IsLinux())
        {
            // The production app image is Linux. This assertion runs on Linux CI; the Docker probe
            // above proves the same denials on every platform with a daemon.
            return;
        }

        var rendererDll = RendererDllPath();
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        options.Isolation = "bubblewrap";
        options.RendererDllPath = rendererDll;
        var sandbox = new DesignRendererSandbox(Options.Create(options));
        var plan = sandbox.CreatePlan(
            fixture.Root,
            DesignRenderFixture.NewOutputRoot("ds10-bwrap"),
            rendererDll,
            rendererProject: null,
            fixture.Variants());

        Assert.True(plan.Succeeded, plan.Error);
        Assert.Contains("--unshare-all", plan.CommandLine);
        Assert.Contains("--clearenv", plan.CommandLine);
        Assert.Contains("--ro-bind", plan.CommandLine);
        Assert.Contains("/source", plan.CommandLine);
        Assert.Contains("/output", plan.CommandLine);
        Assert.Contains("--tmpfs", plan.CommandLine);
        Assert.Contains("--as=", plan.CommandLine);
        Assert.Contains("--cpu=", plan.CommandLine);
        Assert.Equal(DesignRendererIsolation.Bubblewrap, plan.Isolation);
    }

    [Fact]
    public void DS10_BubblewrapPlanUsesTheResolvedDotnetHostWithoutLoweringProcessLimit()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var rendererDll = RendererDllPath();
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        options.Isolation = "bubblewrap";
        options.RendererDllPath = rendererDll;
        var sandbox = new DesignRendererSandbox(Options.Create(options));
        var plan = sandbox.CreatePlan(
            fixture.Root,
            DesignRenderFixture.NewOutputRoot("ds10-bwrap-dotnet"),
            rendererDll,
            rendererProject: null,
            fixture.Variants());

        Assert.True(plan.Succeeded, plan.Error);
        Assert.DoesNotContain("--nproc=", plan.CommandLine);
        Assert.Contains("--as=", plan.CommandLine);
        var dotnetHost = ResolveDotnetHostForTest();
        Assert.NotNull(dotnetHost);
        Assert.Contains(dotnetHost!, plan.CommandLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DS10_BubblewrapFixtureActuallyRendersWhenBubblewrapIsAvailable()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
        {
            return;
        }

        var probeInfo = new ProcessStartInfo("/usr/bin/bwrap")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        };
        probeInfo.ArgumentList.Add("--unshare-all");
        probeInfo.ArgumentList.Add("--ro-bind");
        probeInfo.ArgumentList.Add("/");
        probeInfo.ArgumentList.Add("/");
        probeInfo.ArgumentList.Add("--");
        probeInfo.ArgumentList.Add("/bin/true");
        using (var probe = Process.Start(probeInfo))
        {
            if (probe is null)
            {
                return;
            }

            await probe.WaitForExitAsync();
            if (probe.ExitCode != 0)
            {
                return;
            }
        }

        var rendererDll = RendererDllPath();
        Assert.True(File.Exists(rendererDll), $"The renderer must be built at {rendererDll}.");
        using var fixture = DesignRenderFixture.Create();
        fixture.AddTailwindSource();
        fixture.AddStaleCommittedStylesheet();
        var tailwindRoot = Path.Combine(fixture.Root, "tailwind");
        fixture.AddFakeTailwindInstall(tailwindRoot);

        var options = DesignRenderFixture.Options();
        options.Isolation = "bubblewrap";
        options.AllowUnsandboxedRenderer = false;
        options.RendererDllPath = rendererDll;
        options.TailwindRoot = tailwindRoot;
        options.TailwindCliPath = null;
        options.RenderTimeoutSeconds = 300;
        options.BuildTimeoutSeconds = 240;

        var adapter = CreateAdapter(options);
        var context = fixture.Context();
        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());
        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("ds10-bwrap-render")));

        Assert.True(render.Succeeded, render.Describe());
        Assert.Equal(2, render.Variants.Count);
        var css = string.Join("\n", render.Variants.Select(variant => variant.Css));
        Assert.Contains(".generated-from-design-source", css);
        Assert.DoesNotContain("STALE-COMMITTED-STYLESHEET", css);
        Assert.All(render.Variants, variant =>
            Assert.Contains($"data-design-variant=\"{variant.Id}\"", variant.Html));
    }

    [Fact]
    public async Task DS10_RendererProcessFailureWithoutResponseIsClassifiedAsInfrastructure()
    {
        using var fixture = DesignRenderFixture.Create();
        var options = DesignRenderFixture.Options();
        options.RendererDllPath = RendererDllPath();
        options.AllowUnsandboxedRenderer = true;
        var runner = new StubCommandRunner(new CommandResult(
            1,
            string.Empty,
            "bwrap: Creating new namespace failed: Resource temporarily unavailable",
            TimeSpan.Zero,
            TimedOut: false,
            Truncated: false,
            InfrastructureFailure: false));
        var adapter = new BlazorStaticDesignAdapter(
            runner,
            Options.Create(options),
            NullLogger<BlazorStaticDesignAdapter>.Instance);
        var engine = new DesignRenderEngine(
            new DesignAdapterRegistry([adapter], options),
            Options.Create(options));
        var result = await engine.RenderAsync(new DesignEngineRequest(
            fixture.Root,
            Guid.NewGuid(),
            fixture.StudyId,
            1,
            2,
            DesignStudioOptions.BlazorStaticAdapterKey,
            fixture.ChangedPaths()));

        Assert.False(result.Succeeded);
        Assert.True(result.Infrastructure);
        Assert.Contains(result.Issues, issue => issue.Code == "renderer_unavailable");
    }

    private static string? ResolveDotnetHostForTest()
    {
        var candidates = new List<string?> { Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") };
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            candidates.Add(Path.Combine(dotnetRoot.Trim(), "dotnet"));
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(directory, "dotnet"));
        }

        candidates.AddRange(["/usr/bin/dotnet", "/usr/local/bin/dotnet", "/usr/share/dotnet/dotnet"]);
        return candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .Select(candidate => Path.GetFullPath(candidate!))
            .FirstOrDefault(File.Exists);
    }

    [Fact]
    public void DS10_SandboxOutputRootIsWritableByAnUnrelatedSandboxUid()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows bind mounts do not expose POSIX modes; the Docker probe covers that case.
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-mode",
            Guid.NewGuid().ToString("N"));

        // Regression fence: the container runs as 65534:65534, so the output mount must be
        // world-writable or the probe (and a real render) cannot write its result on Linux.
        DesignRendererSandbox.EnsureSandboxWritable(root);
        var mode = File.GetUnixFileMode(root);
        Assert.True(mode.HasFlag(UnixFileMode.OtherWrite), $"The sandbox output root is not world-writable: {mode}.");
        Assert.True(mode.HasFlag(UnixFileMode.OtherExecute), $"The sandbox output root is not traversable: {mode}.");
    }

    private static async Task AssertSandboxProbeAsync(string rendererDll)
    {
        var runner = new ProcessCommandRunner();
        var available = await runner.RunAsync(
            "docker version --format \"{{.Server.Version}}\"",
            RepositoryRoot.Path,
            TimeSpan.FromSeconds(20),
            environment: DockerEnvironment(),
            CancellationToken.None);
        Assert.True(
            available.Succeeded,
            "DS-10 needs a working Docker daemon to prove the renderer isolation: " + available.Stderr);

        var rendererDirectory = Path.GetDirectoryName(rendererDll)!;
        var output = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-probe",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);

        // The container runs as an unrelated unprivileged uid, so the bind-mounted output
        // directory must be opened exactly like the production sandbox opens it. Without this the
        // probe cannot write its result on Linux CI (the runner's temp dir is 0755) even though
        // the production path is writable.
        DesignRendererSandbox.EnsureSandboxWritable(output);

        var resultPath = Path.Combine(output, "containment-probe.json");

        var command = string.Join(' ', new[]
        {
            "docker run --rm --network none --read-only",
            "--memory 512m --memory-swap 512m --cpus 0.5 --pids-limit 128",
            "--cap-drop ALL --security-opt no-new-privileges --user 65534:65534",
            "--tmpfs /tmp:rw,nosuid,nodev,noexec,size=32m",
            $"--mount \"type=bind,source={rendererDirectory.Replace('\\', '/')},target=/renderer,readonly\"",
            $"--mount \"type=bind,source={output.Replace('\\', '/')},target=/output\"",
            "-e HOME=/tmp -e DOTNET_CLI_HOME=/tmp",
            "mcr.microsoft.com/dotnet/aspnet:10.0",
            "dotnet /renderer/AgentAtrium.DesignRenderer.dll --containment-probe",
            "--source-root /renderer --host-sentinel /host-secret.txt",
            "--result /output/containment-probe.json"
        });

        var probe = await runner.RunAsync(
            command,
            RepositoryRoot.Path,
            TimeSpan.FromSeconds(90),
            DockerEnvironment(),
            CancellationToken.None);

        Assert.True(
            probe.Succeeded,
            "The containment probe did not run: " + probe.Stderr + " " + probe.Stdout);
        var result = JsonSerializer.Deserialize<DesignContainmentProbeResult>(
            await File.ReadAllTextAsync(resultPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true });
        Assert.NotNull(result);
        Assert.True(result!.NetworkBlocked, "The sandbox allowed outbound network access.");
        Assert.True(result.SourceReadOnly, "The sandbox allowed a write to the source tree.");
        Assert.True(result.HostPathBlocked, "The sandbox exposed a host file.");
        Assert.True(result.WorkRootWritable, "The sandbox did not allow the output write.");
        Assert.True(result.EnvironmentClean, "The sandbox leaked secret environment keys.");
        Assert.True(result.NonRoot, "The renderer sandbox ran as root.");
    }

    private static string RendererDllPath()
    {
        var release = AppContext.BaseDirectory.Contains(
            Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        var configurations = release ? new[] { "Release", "Debug" } : new[] { "Debug", "Release" };
        foreach (var configuration in configurations)
        {
            var candidate = RepositoryRoot.Combine(
                "src",
                "AgentAtrium.DesignRenderer",
                "bin",
                configuration,
                "net10.0",
                "AgentAtrium.DesignRenderer.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return RepositoryRoot.Combine(
            "src",
            "AgentAtrium.DesignRenderer",
            "bin",
            "Debug",
            "net10.0",
            "AgentAtrium.DesignRenderer.dll");
    }

    private static Dictionary<string, string> DockerEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "PATH", "SystemRoot", "windir", "COMSPEC", "PATHEXT", "HOME", "USERPROFILE", "DOCKER_HOST", "DOCKER_CONFIG", "DOCKER_CONTEXT" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    private static BlazorStaticDesignAdapter CreateAdapter(DesignStudioOptions options) =>
        new(
            new ProcessCommandRunner(),
            Options.Create(options),
            NullLogger<BlazorStaticDesignAdapter>.Instance);

    private sealed class StubCommandRunner(CommandResult result) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class CapturingCommandRunner : ICommandRunner
    {
        public string? CommandLine { get; private set; }

        public IReadOnlyDictionary<string, string>? Environment { get; private set; }

        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            CommandLine = commandLine;
            Environment = environment;
            return Task.FromResult(new CommandResult(
                -1,
                string.Empty,
                "The renderer was not started by the test.",
                TimeSpan.Zero,
                TimedOut: false,
                Truncated: false,
                InfrastructureFailure: true));
        }
    }
}
