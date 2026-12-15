using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Tests.Design;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Worker.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The worker-side design render: the server path is mapped through the worker's path mappings,
/// the worker runs the shared engine against its local worktree, and a missing or invalid manifest
/// comes back with the exact actionable issue. No database or artifact store is needed here.
/// </summary>
[Collection(DesignRendererProcessCollection.Name)]
public sealed class WorkerDesignExecutorTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DesignRender_MapsTheServerPathAndReturnsTheRenderedVariantWithHash()
    {
        using var repo = new ToyRepoFixture();
        var studyId = Guid.NewGuid();
        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        repo.WriteFile(
            studyFolder + "/VariantA.html",
            "<section class=\"compact\"><h1>Compact rail</h1></section>");
        repo.WriteFile(
            studyFolder + "/variant.css",
            ".compact { color: rgb(17 24 39); }");
        repo.WriteFile(
            studyFolder + "/manifest.json",
            $$"""
            {
              "study": "{{studyId:N}}",
              "kind": "static-html",
              "variants": [
                {
                  "id": "a",
                  "name": "Compact rail",
                  "rationale": "Keeps the queue visible.",
                  "html": "{{studyFolder}}/VariantA.html",
                  "css": "{{studyFolder}}/variant.css"
                }
              ]
            }
            """);
        Assert.True(repo.Commit("design: add the variant").Succeeded);
        var commitSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        // The server path does not exist on this machine; only the mapping makes the render work.
        const string serverWorktree = "/srv/atrium/worktrees/design-toy";
        var executor = CreateExecutor(repo.Path, serverWorktree);
        var payload = new WorkerDesignRenderPayload(
            Guid.NewGuid(),
            studyId,
            serverWorktree,
            DesignStudioOptions.StaticHtmlAdapterKey,
            Round: 1,
            VariantCount: 2,
            baseSha,
            commitSha,
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid());

        var resultJson = await executor.ExecuteAsync(
            WorkerCommandKinds.DesignRender,
            JsonSerializer.Serialize(payload, JsonOptions));

        var result = JsonSerializer.Deserialize<WorkerDesignRenderResult>(resultJson, JsonOptions);
        Assert.NotNull(result);
        Assert.True(result!.Succeeded, result.Error);
        Assert.Equal(WorkerDesignRenderStages.Completed, result.Stage);
        Assert.False(result.InfrastructureFailure);
        Assert.NotNull(result.Manifest);
        Assert.Equal("static-html", result.AdapterKey);

        var variant = Assert.Single(result.Variants);
        Assert.Equal("a", variant.Id);
        Assert.Equal("Compact rail", variant.Name);
        Assert.Equal("Keeps the queue visible.", variant.Rationale);
        Assert.Null(variant.ComponentPath);
        Assert.Contains("Compact rail", variant.Html, StringComparison.Ordinal);
        Assert.Contains("color: rgb(17 24 39)", variant.Css, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(variant.Html), variant.HtmlBytes);
        Assert.Equal(Encoding.UTF8.GetByteCount(variant.Css), variant.CssBytes);
        Assert.Matches("^[0-9a-f]{64}$", variant.ContentHash);
        Assert.Equal(
            DesignContentHash.Compute(variant.Html, variant.Css, variant.ComponentSource),
            variant.ContentHash);
    }

    [Fact]
    public async Task DesignRender_AMissingManifestReturnsTheExactValidationIssue()
    {
        using var repo = new ToyRepoFixture();
        var studyId = Guid.NewGuid();
        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        repo.WriteFile(
            studyFolder + "/VariantA.html",
            "<section><h1>No manifest</h1></section>");
        Assert.True(repo.Commit("design: add a variant without a manifest").Succeeded);
        var commitSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var result = await ExecuteAsync(repo.Path, studyId, baseSha, commitSha);

        Assert.False(result.Succeeded);
        Assert.Equal(WorkerDesignRenderStages.Validation, result.Stage);
        Assert.Equal(
            $"The design variant failed validation: The study folder '{studyFolder}' has no manifest.json. Add a manifest that lists the variants.",
            result.Error);
        Assert.Contains(result.Issues, issue => issue.Code == "manifest_missing");
    }

    [Fact]
    public async Task DesignRender_AnInvalidManifestReturnsTheExactValidationIssue()
    {
        using var repo = new ToyRepoFixture();
        var studyId = Guid.NewGuid();
        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        repo.WriteFile(studyFolder + "/manifest.json", "{ this is not json");
        Assert.True(repo.Commit("design: add an invalid manifest").Succeeded);
        var commitSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var result = await ExecuteAsync(repo.Path, studyId, baseSha, commitSha);

        Assert.False(result.Succeeded);
        Assert.Equal(WorkerDesignRenderStages.Validation, result.Stage);
        Assert.StartsWith("The design variant failed validation: The manifest is not valid JSON:", result.Error);
        Assert.Contains(result.Issues, issue => issue.Code == "manifest_invalid");
    }

    [Fact]
    public void DesignRenderKindUsesItsOwnLaneAndABoundedDeadline()
    {
        Assert.Equal(
            WorkerCommandLane.DesignRender,
            WorkerCommandLanes.Resolve(WorkerCommandKinds.DesignRender));
        Assert.Equal(
            WorkerCommandTimeouts.DesignRender,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.DesignRender, "{}"));
        Assert.True(WorkerCommandTimeouts.DesignRender >= TimeSpan.FromMinutes(10));
        Assert.True(WorkerCommandTimeouts.DesignRender <= TimeSpan.FromMinutes(15));
        Assert.True(WorkerCommandTimeouts.DesignRenderWaiter > WorkerCommandTimeouts.DesignRender);
        Assert.True(WorkerCommandRuntimeOptions.Default.DesignRenderConcurrency >= 1);
    }

    [Fact]
    public void DesignRenderPayloadAndResult_RoundTripAsJson()
    {
        var payload = new WorkerDesignRenderPayload(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "/srv/worktree",
            "blazor-static",
            2,
            3,
            "refs/heads/dev",
            new string('a', 40),
            Guid.NewGuid(),
            Guid.NewGuid());

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var parsed = JsonSerializer.Deserialize<WorkerDesignRenderPayload>(json, JsonOptions);

        Assert.Equal(payload, parsed);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("connection", json, StringComparison.OrdinalIgnoreCase);

        var result = WorkerDesignRenderResult.Ok(
            "static-html",
            new DesignManifest { Study = payload.StudyId.ToString("N"), Kind = "static-html" },
            [
                new WorkerDesignRenderedVariant(
                    "a",
                    "Name",
                    "Rationale",
                    "src/.../VariantA.html",
                    "<div>ok</div>",
                    ".ok { color: red; }",
                    "<div>ok</div>",
                    14,
                    20,
                    new string('b', 64))
            ]);

        var resultJson = JsonSerializer.Serialize(result, JsonOptions);
        var parsedResult = JsonSerializer.Deserialize<WorkerDesignRenderResult>(resultJson, JsonOptions);

        Assert.NotNull(parsedResult);
        Assert.True(parsedResult!.Succeeded);
        Assert.Equal("a", Assert.Single(parsedResult.Variants).Id);
        Assert.Equal(new string('b', 64), parsedResult.Variants[0].ContentHash);
        Assert.NotNull(parsedResult.Manifest);
        Assert.DoesNotContain("token", resultJson, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<WorkerDesignRenderResult> ExecuteAsync(
        string localWorktree,
        Guid studyId,
        string baseRef,
        string commitSha)
    {
        const string serverWorktree = "/srv/atrium/worktrees/design-toy";
        var executor = CreateExecutor(localWorktree, serverWorktree);
        var payload = new WorkerDesignRenderPayload(
            Guid.NewGuid(),
            studyId,
            serverWorktree,
            DesignStudioOptions.StaticHtmlAdapterKey,
            1,
            2,
            baseRef,
            commitSha);

        var resultJson = await executor.ExecuteAsync(
            WorkerCommandKinds.DesignRender,
            JsonSerializer.Serialize(payload, JsonOptions));
        return JsonSerializer.Deserialize<WorkerDesignRenderResult>(resultJson, JsonOptions)
            ?? throw new InvalidOperationException("The worker executor returned no result.");
    }

    private static WorkerDesignExecutor CreateExecutor(string localWorktree, string serverWorktree) =>
        new(
            new WorkerConfig
            {
                RepoRoot = Path.GetDirectoryName(localWorktree) ?? localWorktree,
                PathMappings = [new WorkerPathMapping(serverWorktree, localWorktree)]
            },
            designOptions: new DesignStudioOptions
            {
                Isolation = "process",
                AllowUnsandboxedRenderer = true
            });

    [Fact]
    public void CreateDefaultOptions_SelectsARunnableRendererAndHonorsExplicitIsolation()
    {
        var automatic = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = "/home/worker/AgentAtrium"
        });
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("process", automatic.Isolation);
            Assert.False(automatic.AllowUnsandboxedRenderer);
        }
        else
        {
            // A worker without a pre-built renderer DLL cannot use the bubblewrap sandbox.
            Assert.Equal("process", automatic.Isolation);
            Assert.False(automatic.AllowUnsandboxedRenderer);
        }

        // Automatic process selection still needs the explicit unsandboxed opt-in.
        var optedIn = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = "/home/worker/AgentAtrium",
            DesignAllowUnsandboxedRenderer = true
        });
        Assert.Equal("process", optedIn.Isolation);
        Assert.True(optedIn.AllowUnsandboxedRenderer);

        var sandboxed = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = "/home/worker/AgentAtrium",
            DesignRendererDllPath = "/opt/renderer/AgentAtrium.DesignRenderer.dll",
            DesignRendererProjectPath = "/opt/renderer-project/AgentAtrium.DesignRenderer.csproj",
            DesignTailwindRoot = "/opt/tailwind"
        });
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("process", sandboxed.Isolation);
            Assert.False(sandboxed.AllowUnsandboxedRenderer);
        }
        else
        {
            Assert.Equal("bubblewrap", sandboxed.Isolation);
            Assert.False(sandboxed.AllowUnsandboxedRenderer);
        }
        Assert.Equal("/opt/renderer/AgentAtrium.DesignRenderer.dll", sandboxed.RendererDllPath);
        Assert.Equal(
            "/opt/renderer-project/AgentAtrium.DesignRenderer.csproj",
            sandboxed.RendererProjectPath);

        var configured = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = "/home/worker/AgentAtrium",
            DesignIsolation = "docker",
            DesignRendererDllPath = "/opt/renderer/AgentAtrium.DesignRenderer.dll",
            DesignRendererImage = "agentatrium-design-renderer:test",
            DesignTailwindRoot = "/opt/tailwind",
            DesignTailwindCliPath = "/opt/tailwind/node_modules/.bin/tailwindcss",
            DesignNuGetCachePath = "/opt/nuget"
        });
        Assert.Equal("docker", configured.Isolation);
        Assert.False(configured.AllowUnsandboxedRenderer);
        Assert.Equal("/opt/renderer/AgentAtrium.DesignRenderer.dll", configured.RendererDllPath);
        Assert.Equal("agentatrium-design-renderer:test", configured.RendererImage);
        Assert.Equal("/opt/tailwind", configured.TailwindRoot);
        Assert.Equal("/opt/tailwind/node_modules/.bin/tailwindcss", configured.TailwindCliPath);
        Assert.Equal("/opt/nuget", configured.NuGetCachePath);

        // Pinned process isolation still refuses an unsandboxed renderer unless explicitly opted in.
        var refused = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = "/home/worker/AgentAtrium",
            DesignIsolation = "process",
            DesignAllowUnsandboxedRenderer = false
        });
        Assert.Equal("process", refused.Isolation);
        Assert.False(refused.AllowUnsandboxedRenderer);
    }

    [Fact]
    public async Task DefaultWorkerOptions_RenderRealComponentMarkupAndStyles()
    {
        using var fixture = DesignRenderFixture.Create();
        fixture.AddTailwindSource();
        fixture.AddStaleCommittedStylesheet();
        fixture.AddFakeTailwindInstall(Path.Combine(fixture.Root, "web"));
        var options = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = fixture.Root,
            DesignRendererProjectPath = DesignRenderFixture.Options().RendererProjectPath,
            DesignTailwindRoot = Path.Combine(fixture.Root, "missing-tailwind-root"),
            DesignAllowUnsandboxedRenderer = true
        });
        Assert.Equal("process", options.Isolation);
        Assert.True(options.AllowUnsandboxedRenderer);

        var adapter = new BlazorStaticDesignAdapter(
            new ProcessCommandRunner(),
            Options.Create(options),
            NullLogger<BlazorStaticDesignAdapter>.Instance);
        var context = fixture.Context();
        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());

        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("worker-default")));

        Assert.True(render.Succeeded, render.Describe());
        var variant = Assert.Single(render.Variants, item => item.Id == "a");
        Assert.Contains("data-design-variant=\"a\"", variant.Html);
        Assert.Contains("Compact rail", variant.Html);
        Assert.Contains("The queue stays visible", variant.Html);
        Assert.Contains(".variant-a", variant.Css);
        Assert.Contains(".generated-from-design-source", variant.Css);
        Assert.DoesNotContain("STALE-COMMITTED-STYLESHEET", variant.Css);
        Assert.DoesNotContain("reconstructed", variant.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkerDefaultOptions_RefuseAutomaticProcessIsolationWithoutExplicitOptIn()
    {
        using var fixture = DesignRenderFixture.Create();
        var options = WorkerDesignExecutor.CreateDefaultOptions(new WorkerConfig
        {
            RepoRoot = fixture.Root,
            DesignRendererProjectPath = DesignRenderFixture.Options().RendererProjectPath,
            DesignAllowUnsandboxedRenderer = false
        });
        Assert.Equal("process", options.Isolation);
        Assert.False(options.AllowUnsandboxedRenderer);

        var adapter = new BlazorStaticDesignAdapter(
            new ProcessCommandRunner(),
            Options.Create(options),
            NullLogger<BlazorStaticDesignAdapter>.Instance);
        var context = fixture.Context();
        var validation = await adapter.ValidateAsync(context);
        Assert.True(validation.Succeeded, validation.Describe());

        var render = await adapter.RenderAsync(
            new DesignRenderContext(context, DesignRenderFixture.NewOutputRoot("worker-refused")));

        Assert.False(render.Succeeded);
        Assert.Empty(render.Variants);
        Assert.Contains(render.Issues, issue => issue.Code == "renderer_unavailable");
        Assert.Contains("AllowUnsandboxedRenderer", render.Describe(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unsandboxed", render.Describe(), StringComparison.OrdinalIgnoreCase);
    }
}
