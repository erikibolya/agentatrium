using System.Text;
using AgentAtrium.Core.Design;

namespace AgentAtrium.Tests.Design;

/// <summary>
/// A throwaway project tree shaped like the real AgentAtrium Web project: a Razor project with two
/// Design Lab variants, a real stylesheet and the study manifest. The renderer builds it exactly
/// like the application project, so the fixture proves the real build/render path.
/// </summary>
internal sealed class DesignRenderFixture : IDisposable
{
    private DesignRenderFixture(string root, Guid studyId)
    {
        Root = root;
        StudyId = studyId;
    }

    public string Root { get; }

    public Guid StudyId { get; }

    public string StudyFolder => DesignStudioLayout.StudyFolder(StudyId);

    public string ManifestPath => Path.Combine(Root, ToOsPath(DesignStudioLayout.ManifestPath(StudyId)));

    public static DesignRenderFixture Create(string? maliciousHtml = null)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-fixture",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var studyId = Guid.NewGuid();
        var fixture = new DesignRenderFixture(root, studyId);
        Write(root, "src/AgentAtrium.Web/AgentAtrium.Web.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RootNamespace>AgentAtrium.Web</RootNamespace>
                <AssemblyName>AgentAtrium.Web</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
              </ItemGroup>
            </Project>
            """);

        Write(root, "src/AgentAtrium.Web/wwwroot/app.css", """
            :root { color-scheme: light; }
            .variant-a { color: rgb(17 24 39); }
            .variant-b { color: rgb(79 70 229); }
            """);

        Write(root, $"{fixture.StudyFolder}/VariantA.razor", """
            <section class="variant-a generated-from-design-source">
              <h1>Compact rail</h1>
              <p>The queue stays visible while the office keeps the room.</p>
            </section>
            """);

        Write(root, $"{fixture.StudyFolder}/VariantB.razor", maliciousHtml ?? """
            <section class="variant-b">
              <h1>Wide studio</h1>
              <p>More canvas for the office, a narrow queue column.</p>
            </section>
            """);

        Write(root, $"{fixture.StudyFolder}/design.css", """
            :root { color-scheme: light; }
            .variant-a { padding: 1rem; }
            .variant-b { padding: 1.5rem; }
            """);

        Write(root, DesignStudioLayout.ManifestPath(studyId), $$"""
            {
              "study": "{{studyId:N}}",
              "kind": "blazor-static",
              "variants": [
                {
                  "id": "a",
                  "name": "Compact rail",
                  "rationale": "Keeps the queue visible while giving the office more room.",
                  "component": "Components/DesignLab/{{DesignStudioLayout.StudyFolderSegment(studyId)}}/VariantA.razor",
                  "css": "{{fixture.StudyFolder}}/design.css",
                  "viewports": ["desktop", "mobile"]
                },
                {
                  "id": "b",
                  "name": "Wide studio",
                  "rationale": "More canvas for the office.",
                  "component": "Components/DesignLab/{{DesignStudioLayout.StudyFolderSegment(studyId)}}/VariantB.razor",
                  "css": "{{fixture.StudyFolder}}/design.css",
                  "viewports": ["desktop"]
                }
              ]
            }
            """);

        return fixture;
    }

    public IReadOnlyList<string> ChangedPaths() =>
    [
        DesignStudioLayout.ManifestPath(StudyId),
        StudyFolder + "/VariantA.razor",
        StudyFolder + "/VariantB.razor",
        StudyFolder + "/design.css"
    ];

    public void AddTailwindSource() =>
        Write(
            Root,
            "web/src/app.css",
            "@import \"tailwindcss\";\n@source \"../../src/AgentAtrium.Web/**/*.razor\";\n");

    public void AddStaleCommittedStylesheet() =>
        Write(
            Root,
            "src/AgentAtrium.Web/wwwroot/app.css",
            ":root { --stale: STALE-COMMITTED-STYLESHEET; }\n");

    public string AddFakeTailwindCli()
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(Root, "tools", "fake-tailwind.cmd");
            Write(Root, "tools/fake-tailwind.cmd", """
                @echo off
                setlocal
                set "OUT="
                :parse
                if "%~1"=="" goto done
                if /I "%~1"=="--output" (
                  set "OUT=%~2"
                  shift
                )
                shift
                goto parse
                :done
                > "%OUT%" echo .generated-from-design-source { color: rgb(1 2 3); }
                """);
            return script;
        }

        var unixScript = Path.Combine(Root, "tools", "fake-tailwind.sh");
        Write(Root, "tools/fake-tailwind.sh", """
            #!/bin/sh
            out=""
            while [ $# -gt 0 ]; do
              case "$1" in
                --output) out="$2"; shift 2 ;;
                *) shift ;;
              esac
            done
            printf '.generated-from-design-source { color: rgb(1 2 3); }\n' > "$out"
            """);
        File.SetUnixFileMode(
            unixScript,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return unixScript;
    }

    /// <summary>
    /// Installs the fake Tailwind CLI under <c>&lt;installationRoot&gt;/node_modules/.bin</c>, the
    /// layout used by <c>node_modules</c> installs, a configured <c>TailwindRoot</c>, and the host
    /// checkout's <c>web/node_modules</c>.
    /// </summary>
    public string AddFakeTailwindInstall(string installationRoot)
    {
        var source = AddFakeTailwindCli();
        var destination = Path.Combine(
            installationRoot,
            "node_modules",
            ".bin",
            OperatingSystem.IsWindows() ? "tailwindcss.cmd" : "tailwindcss");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                destination,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return destination;
    }

    public DesignValidationContext Context(IReadOnlyList<string>? changedPaths = null) =>
        new(Root, Guid.NewGuid(), StudyId, 1, changedPaths ?? ChangedPaths());

    public IReadOnlyList<DesignRendererVariantRequest> Variants() =>
    [
        new()
        {
            Id = "a",
            Component = StudyFolder + "/VariantA.razor",
            Css = StudyFolder + "/design.css"
        },
        new()
        {
            Id = "b",
            Component = StudyFolder + "/VariantB.razor",
            Css = StudyFolder + "/design.css"
        }
    ];

    public static DesignStudioOptions Options(string? artifactRoot = null) => new()
    {
        RendererProjectPath = RepositoryRoot.Combine(
            "src",
            "AgentAtrium.DesignRenderer",
            "AgentAtrium.DesignRenderer.csproj"),
        // The unit fixture exercises build and render logic on the test host. The sandbox itself
        // is proven separately by DS-10; production defaults to bubblewrap/docker and refuses this
        // mode unless the explicit development switch is true.
        Isolation = "process",
        AllowUnsandboxedRenderer = true,
        ArtifactRoot = artifactRoot
            ?? Path.Combine(Path.GetTempPath(), "atrium-design-artifacts", Guid.NewGuid().ToString("N")),
        RenderTimeoutSeconds = 180,
        BuildTimeoutSeconds = 120
    };

    public static string NewOutputRoot(string name) => Path.Combine(
        Path.GetTempPath(),
        "atrium-design-render-output",
        name + "-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leaked temp folder must not fail the assertion.
        }
    }

    private static void Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, ToOsPath(relativePath));
        var directory = Path.GetDirectoryName(path);
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string ToOsPath(string relativePath) =>
        relativePath.Replace('/', Path.DirectorySeparatorChar);
}

/// <summary>Locates the repository root from the test output directory.</summary>
internal static class RepositoryRoot
{
    public static string Path { get; } = Find();

    public static string Combine(params string[] parts) =>
        System.IO.Path.Combine([Path, .. parts]);

    private static string Find()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "AgentAtrium.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "The repository root could not be located from " + AppContext.BaseDirectory);
    }
}
