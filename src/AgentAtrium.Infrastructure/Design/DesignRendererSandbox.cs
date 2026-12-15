using AgentAtrium.Core.Design;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>
/// How the renderer is contained. <see cref="Bubblewrap"/> is the default on Linux: a user,
/// mount, pid and network namespace with a read-only source mount and only the output plus a
/// temporary work tree writable. <see cref="Docker"/> is a sibling container with no network,
/// a read-only root and CPU/memory/pids limits. <see cref="Process"/> is development-only.
/// </summary>
public enum DesignRendererIsolation
{
    Bubblewrap,
    Docker,
    Process
}

/// <summary>The fully resolved launch plan for one render.</summary>
public sealed record DesignRendererLaunchPlan(
    bool Succeeded,
    string? Error,
    DesignRendererRequest? Request,
    string CommandLine,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    string RequestPath,
    string ResponsePath,
    string HostOutputRoot,
    DesignRendererIsolation Isolation,
    string? CleanupCommandLine = null,
    string? SourceSnapshotPath = null)
{
    public static DesignRendererLaunchPlan Failed(string error) => new(
        false,
        error,
        null,
        string.Empty,
        string.Empty,
        new Dictionary<string, string>(),
        string.Empty,
        string.Empty,
        string.Empty,
        DesignRendererIsolation.Process);
}

/// <summary>
/// Builds the sandbox command line and the path mapping for the renderer. The renderer never sees
/// the host paths: it receives only <c>/source</c>, <c>/work</c> and <c>/output</c> mounts. The
/// adapter validates the response and every output file against the host output root afterwards.
/// </summary>
public sealed class DesignRendererSandbox
{
    private readonly DesignStudioOptions _options;
    private readonly string _hostBaseDirectory;

    public DesignRendererSandbox(IOptions<DesignStudioOptions> options)
        : this(options, AppContext.BaseDirectory)
    {
    }

    internal DesignRendererSandbox(IOptions<DesignStudioOptions> options, string hostBaseDirectory)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _hostBaseDirectory = string.IsNullOrWhiteSpace(hostBaseDirectory)
            ? AppContext.BaseDirectory
            : hostBaseDirectory;
    }

    /// <summary>Removes the sanitized source snapshot created for a launch plan.</summary>
    public static void DiscardSnapshot(DesignRendererLaunchPlan plan) =>
        DesignSourceSnapshot.Delete(plan.SourceSnapshotPath);

    public DesignRendererLaunchPlan CreatePlan(
        string worktreePath,
        string outputRoot,
        string? rendererDll,
        string? rendererProject,
        IReadOnlyList<DesignRendererVariantRequest> variants)
    {
        var worktree = Path.GetFullPath(worktreePath);
        var output = Path.GetFullPath(outputRoot);
        var isolation = ParseIsolation(_options.Isolation, out var isolationError);
        if (isolationError is not null)
        {
            return DesignRendererLaunchPlan.Failed(isolationError);
        }

        Directory.CreateDirectory(output);
        var hostOut = Path.Combine(output, "out");
        Directory.CreateDirectory(hostOut);
        var temp = Path.Combine(output, "tmp");
        var home = Path.Combine(output, "dotnet-home");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(home);

        var request = new DesignRendererRequest
        {
            ProjectFile = DesignStudioLayout.WebProjectFile,
            TailwindInput = DesignStudioLayout.WebStylesheetSource,
            BuildTimeoutSeconds = Math.Max(1, _options.BuildTimeoutSeconds),
            VariantTimeoutSeconds = Math.Max(
                1,
                _options.RenderTimeoutSeconds > _options.BuildTimeoutSeconds
                    ? _options.RenderTimeoutSeconds - _options.BuildTimeoutSeconds
                    : _options.RenderTimeoutSeconds / 2),
            TailwindTimeoutSeconds = Math.Max(1, _options.TailwindTimeoutSeconds),
            Variants = variants.ToList()
        };

        if (isolation == DesignRendererIsolation.Process)
        {
            // The development-only escape hatch keeps the real worktree; production never reaches
            // this branch because AllowUnsandboxedRenderer is false by default.
            return CreateProcessPlan(worktree, output, hostOut, rendererDll, rendererProject, request);
        }

        // The sandbox gets a sanitized copy, not the live worktree. Git metadata, .env files,
        // appsettings and signing material are absent even from a read-only mount.
        var snapshot = DesignSourceSnapshot.Create(worktree);
        if (snapshot.Path is null)
        {
            return DesignRendererLaunchPlan.Failed(
                "The renderer source snapshot could not be prepared: " + snapshot.Error);
        }

        var plan = isolation switch
        {
            DesignRendererIsolation.Docker => CreateDockerPlan(
                snapshot.Path, output, hostOut, rendererDll, request, snapshot.Path),
            DesignRendererIsolation.Bubblewrap => CreateBubblewrapPlan(
                snapshot.Path, worktree, output, hostOut, rendererDll, request, snapshot.Path),
            _ => DesignRendererLaunchPlan.Failed("The configured renderer isolation is not supported.")
        };

        if (!plan.Succeeded)
        {
            DesignSourceSnapshot.Delete(snapshot.Path);
        }

        return plan;
    }

    private DesignRendererLaunchPlan CreateDockerPlan(
        string sourceRoot,
        string output,
        string hostOut,
        string? rendererDll,
        DesignRendererRequest request,
        string snapshotPath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows())
        {
            return DesignRendererLaunchPlan.Failed("Docker isolation is not supported on this platform.");
        }

        var docker = ResolveExecutable(_options.DockerPath);
        if (docker is null)
        {
            return DesignRendererLaunchPlan.Failed(
                $"The Docker executable '{_options.DockerPath}' was not found. Install Docker or set DesignStudio:Isolation=process with DesignStudio:AllowUnsandboxedRenderer=true for a local development machine. {_options.DescribeRendererConfiguration()}");
        }

        if (string.IsNullOrWhiteSpace(rendererDll) || !File.Exists(rendererDll))
        {
            return DesignRendererLaunchPlan.Failed(
                "Docker isolation needs a pre-built renderer DLL (DesignStudio:RendererDllPath). The source tree is mounted read-only and is never built in place. "
                + _options.DescribeRendererConfiguration());
        }

        var rendererDirectory = Path.GetDirectoryName(Path.GetFullPath(rendererDll))!;
        var tailwind = string.IsNullOrWhiteSpace(_options.TailwindCliPath)
            ? "/opt/atrium/tailwind/node_modules/.bin/tailwindcss"
            : _options.TailwindCliPath;
        SetSandboxPaths(request, "/source", "/work/build", "/output/out", tailwind);
        var temp = Path.Combine(output, "tmp");
        var home = Path.Combine(output, "dotnet-home");
        EnsureSandboxWritable(output, hostOut, temp, home);

        var requestPath = Path.Combine(output, "render-request.json");
        var responsePath = Path.Combine(output, "render-response.json");
        var containerName = "atrium-design-" + Guid.NewGuid().ToString("N");

        var a = new List<string>
        {
            _options.DockerPath,
            "run",
            "--rm",
            "--init",
            "--name", containerName,
            "--network", "none",
            "--read-only",
            "--memory", _options.MemoryLimit,
            "--memory-swap", _options.MemoryLimit,
            "--cpus", _options.CpuLimit,
            "--pids-limit", Math.Max(16, _options.PidsLimit).ToString(),
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--user", _options.SandboxUser,
            "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,size=256m",
            "--tmpfs", $"/work:rw,nosuid,nodev,size={Math.Max(256, _options.WorkTmpfsMegabytes)}m",
            "--mount", Mount(sourceRoot, "/source", readOnly: true),
            "--mount", Mount(output, "/output", readOnly: false),
            "--mount", Mount(rendererDirectory, "/renderer", readOnly: true),
            "-e", "HOME=/tmp",
            "-e", "DOTNET_CLI_HOME=/tmp/dotnet",
            "-e", "DOTNET_NOLOGO=1",
            "-e", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "-e", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1",
            "-e", "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false",
            "-e", "DOTNET_gcServer=0",
            "-e", "DOTNET_GCHeapHardLimit=0x20000000",
            "-e", "TMPDIR=/tmp",
            "-e", "NUGET_PACKAGES=/tmp/nuget"
        };

        var nuget = _options.ResolveNuGetCache();
        if (nuget is not null)
        {
            a.Add("--mount");
            a.Add(Mount(nuget, "/nuget", readOnly: true));
            a.Add("-e");
            a.Add("NUGET_PACKAGES=/nuget");
        }

        if (tailwind is not null)
        {
            a.Add("-e");
            a.Add("ATRIUM_TAILWIND_CLI=" + tailwind);
        }

        a.Add(_options.RendererImage);
        a.Add("dotnet");
        a.Add("/renderer/" + Path.GetFileName(rendererDll));
        a.Add("--request");
        a.Add("/output/render-request.json");
        a.Add("--response");
        a.Add("/output/render-response.json");

        return new DesignRendererLaunchPlan(
            true,
            null,
            request,
            Compose(a),
            sourceRoot,
            DockerEnvironment(),
            requestPath,
            responsePath,
            hostOut,
            DesignRendererIsolation.Docker,
            CleanupCommandLine: Compose([_options.DockerPath, "rm", "-f", containerName]),
            SourceSnapshotPath: snapshotPath);
    }

    private DesignRendererLaunchPlan CreateBubblewrapPlan(
        string sourceRoot,
        string worktreePath,
        string output,
        string hostOut,
        string? rendererDll,
        DesignRendererRequest request,
        string snapshotPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            return DesignRendererLaunchPlan.Failed(
                "Bubblewrap isolation is only available on Linux. Set DesignStudio:Isolation=docker (with a renderer DLL) or explicitly allow the development-only process isolation. "
                + _options.DescribeRendererConfiguration());
        }

        if (ResolveExecutable(_options.BubblewrapPath) is null)
        {
            return DesignRendererLaunchPlan.Failed(
                $"Bubblewrap executable '{_options.BubblewrapPath}' was not found. Install bubblewrap or set DesignStudio:Isolation=docker, or explicitly allow process isolation for local development. "
                + _options.DescribeRendererConfiguration());
        }

        if (string.IsNullOrWhiteSpace(rendererDll) || !File.Exists(rendererDll))
        {
            return DesignRendererLaunchPlan.Failed(
                "Bubblewrap isolation needs a pre-built renderer DLL (DesignStudio:RendererDllPath). The source tree is mounted read-only and is never built in place. "
                + _options.DescribeRendererConfiguration());
        }

        var tailwindRoot = ResolveBubblewrapTailwindRoot(worktreePath);
        var needsTailwind = File.Exists(Path.Combine(
            worktreePath,
            DesignStudioLayout.WebStylesheetSource.Replace('/', Path.DirectorySeparatorChar)));
        if (needsTailwind && tailwindRoot is null)
        {
            return DesignRendererLaunchPlan.Failed(
                $"The Tailwind CLI is not available for bubblewrap isolation. Install @tailwindcss/cli at DesignStudio:TailwindRoot ('{_options.TailwindRoot}') so node_modules/.bin/tailwindcss exists, or set DesignStudio:TailwindCliPath, or use Docker isolation. The renderer refuses to copy a stale committed stylesheet. "
                + _options.DescribeRendererConfiguration());
        }

        var rendererDirectory = Path.GetDirectoryName(Path.GetFullPath(rendererDll))!;
        var dotnetHost = ResolveDotnetHost();
        if (dotnetHost is null)
        {
            return DesignRendererLaunchPlan.Failed(
                "Bubblewrap isolation needs the .NET host executable (dotnet), but none was found on PATH or in DOTNET_ROOT. "
                + _options.DescribeRendererConfiguration());
        }

        var sandboxDotnet = ResolveSandboxDotnet(dotnetHost, out var dotnetMountSource, out var dotnetMountTarget, out var dotnetRoot);
        const string tailwind = "/tailwind/node_modules/.bin/tailwindcss";
        SetSandboxPaths(request, "/source", "/work/build", "/output/out", tailwind);

        var requestPath = Path.Combine(output, "render-request.json");
        var responsePath = Path.Combine(output, "render-response.json");

        var bwrap = new List<string>
        {
            _options.BubblewrapPath,
            "--unshare-all",
            "--die-with-parent",
            "--new-session",
            "--clearenv"
        };

        foreach (var systemPath in new[] { "/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc" })
        {
            if (Directory.Exists(systemPath) || File.Exists(systemPath))
            {
                bwrap.Add("--ro-bind");
                bwrap.Add(systemPath);
                bwrap.Add(systemPath);
            }
        }

        bwrap.Add("--ro-bind");
        bwrap.Add(rendererDirectory);
        bwrap.Add("/renderer");
        if (dotnetMountSource is not null && dotnetMountTarget is not null)
        {
            bwrap.Add("--ro-bind");
            bwrap.Add(dotnetMountSource);
            bwrap.Add(dotnetMountTarget);
        }

        bwrap.Add("--ro-bind");
        bwrap.Add(sourceRoot);
        bwrap.Add("/source");

        var nuget = _options.ResolveNuGetCache();
        if (nuget is not null)
        {
            bwrap.Add("--ro-bind");
            bwrap.Add(nuget);
            bwrap.Add("/nuget");
        }

        if (!string.IsNullOrWhiteSpace(tailwindRoot) && Directory.Exists(tailwindRoot))
        {
            bwrap.Add("--ro-bind");
            bwrap.Add(tailwindRoot);
            bwrap.Add("/tailwind");
        }

        bwrap.Add("--bind");
        bwrap.Add(output);
        bwrap.Add("/output");
        bwrap.Add("--tmpfs");
        bwrap.Add("/work");
        bwrap.Add("--tmpfs");
        bwrap.Add("/tmp");
        bwrap.Add("--proc");
        bwrap.Add("/proc");
        bwrap.Add("--dev");
        bwrap.Add("/dev");
        bwrap.Add("--chdir");
        bwrap.Add("/work");
        AddSandboxEnvironment(bwrap, tailwind, nuget is not null, sandboxDotnet, dotnetRoot);
        bwrap.Add("--");
        bwrap.Add(sandboxDotnet);
        bwrap.Add("/renderer/" + Path.GetFileName(rendererDll));
        bwrap.Add("--request");
        bwrap.Add("/output/render-request.json");
        bwrap.Add("--response");
        bwrap.Add("/output/render-response.json");

        var command = new List<string>();
        var prlimit = ResolveExecutable("prlimit");
        if (prlimit is not null)
        {
            command.Add(prlimit);
            command.Add("--as=" + (Math.Max(512, _options.MemoryLimitMegabytes) * 1024L * 1024L));
            command.Add("--cpu=" + Math.Max(1, _options.RenderTimeoutSeconds));
            command.Add("--nofile=4096");
            // Do not lower RLIMIT_NPROC here: it is accounted per real UID across the whole host
            // user, so a low fixed value makes bwrap's clone() fail with EAGAIN as soon as the
            // worker/OpenCode user has more threads than the limit (for example 512).
            command.Add("--");
        }

        command.AddRange(bwrap);

        return new DesignRendererLaunchPlan(
            true,
            null,
            request,
            Compose(command),
            sourceRoot,
            UnixEnvironment(),
            requestPath,
            responsePath,
            hostOut,
            DesignRendererIsolation.Bubblewrap,
            SourceSnapshotPath: snapshotPath);
    }

    private DesignRendererLaunchPlan CreateProcessPlan(
        string worktree,
        string output,
        string hostOut,
        string? rendererDll,
        string? rendererProject,
        DesignRendererRequest request)
    {
        if (!_options.AllowUnsandboxedRenderer)
        {
            return DesignRendererLaunchPlan.Failed(
                "The renderer sandbox is not available (DesignStudio:Isolation=process) and DesignStudio:AllowUnsandboxedRenderer is false. A design component executes C#, so an unsandboxed process is refused in every deployment. For local development set DesignStudio:Isolation=process with DesignStudio:AllowUnsandboxedRenderer=true (worker: DesignIsolation=process with DesignAllowUnsandboxedRenderer=true), or configure bubblewrap/docker with a pre-built renderer DLL. "
                + _options.DescribeRendererConfiguration());
        }

        request.SourceRoot = worktree;
        request.WorkRoot = Path.Combine(output, "work");
        request.OutputRoot = hostOut;
        var tailwind = ResolveHostTailwind(worktree);
        var needsTailwind = File.Exists(Path.Combine(
            worktree,
            DesignStudioLayout.WebStylesheetSource.Replace('/', Path.DirectorySeparatorChar)));
        if (needsTailwind && tailwind is null)
        {
            return DesignRendererLaunchPlan.Failed(
                "The Tailwind CLI is not available for process isolation. Install @tailwindcss/cli (npm ci --prefix web) in the worktree or host checkout so web/node_modules/.bin/tailwindcss exists, or set DesignStudio:TailwindRoot so node_modules/.bin/tailwindcss exists under it, or set DesignStudio:TailwindCliPath. The renderer refuses to copy a stale committed stylesheet. "
                + _options.DescribeRendererConfiguration());
        }

        request.TailwindCli = tailwind;

        var requestPath = Path.Combine(output, "render-request.json");
        var responsePath = Path.Combine(output, "render-response.json");

        string commandLine;
        if (!string.IsNullOrWhiteSpace(rendererDll) && File.Exists(rendererDll))
        {
            commandLine = $"dotnet {Quote(Path.GetFullPath(rendererDll))} --request {Quote(requestPath)} --response {Quote(responsePath)}";
        }
        else if (!string.IsNullOrWhiteSpace(rendererProject) && File.Exists(rendererProject))
        {
            commandLine = $"dotnet run --project {Quote(Path.GetFullPath(rendererProject))} --configuration Debug --no-launch-profile -- --request {Quote(requestPath)} --response {Quote(responsePath)}";
        }
        else
        {
            var resolvedProject = _options.ResolveRendererProject(worktree);
            return DesignRendererLaunchPlan.Failed(
                "The design renderer was not found. Configure DesignStudio:RendererDllPath or DesignStudio:RendererProjectPath. "
                + $"Checked renderer project '{resolvedProject}' (exists: {File.Exists(resolvedProject)}); configured renderer DLL '{(string.IsNullOrWhiteSpace(_options.RendererDllPath) ? "(none)" : _options.RendererDllPath)}'. "
                + _options.DescribeRendererConfiguration());
        }

        var environment = ProcessEnvironment(output, ResolveProcessNuGetCache());
        return new DesignRendererLaunchPlan(
            true,
            null,
            request,
            commandLine,
            worktree,
            environment,
            requestPath,
            responsePath,
            hostOut,
            DesignRendererIsolation.Process);
    }

    private static void SetSandboxPaths(
        DesignRendererRequest request,
        string sourceRoot,
        string workRoot,
        string outputRoot,
        string? tailwind)
    {
        request.SourceRoot = sourceRoot;
        request.WorkRoot = workRoot;
        request.OutputRoot = outputRoot;
        request.TailwindCli = tailwind;
    }

    /// <summary>
    /// The container runs as an unprivileged uid that is different from the app user, so the
    /// bind-mounted output directory must be writable by an unrelated uid. Only the temporary
    /// render folder is opened; the source mount stays read-only and no host path outside the
    /// output root is touched.
    /// </summary>
    internal static void EnsureSandboxWritable(params string[] directories)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const UnixFileMode mode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        foreach (var directory in directories)
        {
            Directory.CreateDirectory(directory);
            try
            {
                File.SetUnixFileMode(directory, mode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // The mount may already be writable or the filesystem may not expose POSIX modes.
            }
        }
    }

    private string? ResolveHostTailwind(string worktree)
    {
        var executable = OperatingSystem.IsWindows() ? "tailwindcss.cmd" : "tailwindcss";
        foreach (var candidate in HostTailwindCandidates(worktree, executable))
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore an invalid configured path; the next candidate or the error message wins.
            }
        }

        return null;
    }

    private IEnumerable<string> HostTailwindCandidates(string worktree, string executable)
    {
        if (!string.IsNullOrWhiteSpace(_options.TailwindCliPath))
        {
            var cli = _options.TailwindCliPath.Trim();
            yield return cli;
            if (!Path.IsPathRooted(cli))
            {
                yield return Path.Combine(worktree, cli);
            }

            var cliDirectory = Path.GetDirectoryName(cli);
            if (!string.IsNullOrWhiteSpace(cliDirectory)
                && string.Equals(Path.GetFileName(cliDirectory), "node_modules", StringComparison.Ordinal))
            {
                yield return Path.Combine(cliDirectory, ".bin", executable);
            }
            else if (!string.IsNullOrWhiteSpace(cliDirectory)
                && string.Equals(Path.GetFileName(cliDirectory), ".bin", StringComparison.Ordinal))
            {
                var nodeModules = Path.GetDirectoryName(cliDirectory);
                if (!string.IsNullOrWhiteSpace(nodeModules)
                    && string.Equals(Path.GetFileName(nodeModules), "node_modules", StringComparison.Ordinal))
                {
                    var root = Path.GetDirectoryName(nodeModules);
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        yield return Path.Combine(root, "web", "node_modules", ".bin", executable);
                        yield return Path.Combine(root, "node_modules", ".bin", executable);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_options.TailwindRoot))
        {
            var root = _options.TailwindRoot.Trim();
            yield return Path.Combine(root, "node_modules", ".bin", executable);
            // Also accept a TailwindRoot configured directly as the node_modules directory.
            yield return Path.Combine(root, ".bin", executable);
        }

        foreach (var root in TailwindInstallRoots(worktree))
        {
            yield return Path.Combine(root, "web", "node_modules", ".bin", executable);
            yield return Path.Combine(root, "node_modules", ".bin", executable);
        }
    }

    /// <summary>
    /// Host/worktree checkout roots that may carry an installed Tailwind CLI. A fresh design
    /// worktree rarely has <c>web/node_modules</c>; the worker host checkout (or the main checkout
    /// that contains a nested worktree) usually does after <c>npm ci --prefix web</c>. Only the
    /// worktree itself and ancestors that look like an AgentAtrium checkout are inspected.
    /// </summary>
    private IEnumerable<string> TailwindInstallRoots(string worktree)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var worktreeFull = Path.GetFullPath(worktree);

        foreach (var start in new[] { worktreeFull, _hostBaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            DirectoryInfo? directory;
            try
            {
                var full = Path.GetFullPath(start);
                directory = Directory.Exists(full) ? new DirectoryInfo(full) : new DirectoryInfo(full).Parent;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                continue;
            }

            while (directory is not null)
            {
                var path = directory.FullName;
                if (seen.Add(path))
                {
                    var isWorktree = string.Equals(path, worktreeFull, StringComparison.OrdinalIgnoreCase);
                    if (isWorktree || LooksLikeAgentAtriumCheckout(path))
                    {
                        yield return path;
                    }
                }

                directory = directory.Parent;
            }
        }
    }

    private static bool LooksLikeAgentAtriumCheckout(string directory) =>
        File.Exists(Path.Combine(directory, "AgentAtrium.slnx"))
        || File.Exists(Path.Combine(directory, "web", "package.json"))
        || Directory.Exists(Path.Combine(directory, "web", "node_modules"));

    private string? ResolveProcessNuGetCache()
    {
        string? configured = !string.IsNullOrWhiteSpace(_options.NuGetCachePath)
            ? _options.NuGetCachePath.Trim()
            : Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(configured))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                configured = Path.Combine(profile, ".nuget", "packages");
            }
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = _options.ResolveNuGetCache();
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(configured);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves the host directory whose <c>node_modules/.bin/tailwindcss</c> is mounted at
    /// <c>/tailwind</c> inside bubblewrap. Uses the configured TailwindRoot, then a root derived
    /// from TailwindCliPath, then the worktree's own <c>web/node_modules</c> so a local checked-out
    /// project can render without duplicating the CLI install.
    /// </summary>
    private string? ResolveBubblewrapTailwindRoot(string worktree)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_options.TailwindRoot))
        {
            candidates.Add(_options.TailwindRoot.Trim());
        }

        if (!string.IsNullOrWhiteSpace(_options.TailwindCliPath))
        {
            var cli = _options.TailwindCliPath.Trim();
            var cliDirectory = Path.GetDirectoryName(cli);
            if (!string.IsNullOrWhiteSpace(cliDirectory)
                && string.Equals(Path.GetFileName(cliDirectory), ".bin", StringComparison.Ordinal))
            {
                var nodeModules = Path.GetDirectoryName(cliDirectory);
                if (!string.IsNullOrWhiteSpace(nodeModules)
                    && string.Equals(Path.GetFileName(nodeModules), "node_modules", StringComparison.Ordinal))
                {
                    var root = Path.GetDirectoryName(nodeModules);
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        candidates.Add(root);
                    }
                }
            }
        }

        candidates.Add(Path.Combine(worktree, "web"));

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                var cli = Path.Combine(full, "node_modules", ".bin", "tailwindcss");
                if (File.Exists(cli))
                {
                    return full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore an invalid configured path; the next candidate or the error message wins.
            }
        }

        return null;
    }

    private static void AddSandboxEnvironment(
        List<string> arguments,
        string? tailwind,
        bool hasNuGet,
        string dotnetHost,
        string? dotnetRoot)
    {
        var values = new Dictionary<string, string>
        {
            ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
            ["HOME"] = "/tmp",
            ["DOTNET_CLI_HOME"] = "/tmp/dotnet",
            ["DOTNET_HOST_PATH"] = dotnetHost,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_gcServer"] = "0",
            ["DOTNET_GCHeapHardLimit"] = "0x20000000",
            ["TMPDIR"] = "/tmp"
        };

        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            values["DOTNET_ROOT"] = dotnetRoot;
        }

        if (hasNuGet)
        {
            values["NUGET_PACKAGES"] = "/nuget";
        }

        if (!string.IsNullOrWhiteSpace(tailwind))
        {
            values["ATRIUM_TAILWIND_CLI"] = tailwind;
        }

        foreach (var (key, value) in values)
        {
            arguments.Add("--setenv");
            arguments.Add(key);
            arguments.Add(value);
        }
    }

    private static readonly string[] BubblewrapSystemPaths =
        ["/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc"];

    private static string? ResolveDotnetHost()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
        };
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            candidates.Add(Path.Combine(dotnetRoot.Trim(), "dotnet"));
        }

        candidates.Add(ResolveExecutable("dotnet"));
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(ResolveExecutable("dotnet.exe"));
        }
        else
        {
            candidates.Add("/usr/bin/dotnet");
            candidates.Add("/usr/local/bin/dotnet");
            candidates.Add("/usr/share/dotnet/dotnet");
        }

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(candidate.Trim());
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Try the next candidate.
            }
        }

        return null;
    }

    private static string ResolveSandboxDotnet(
        string hostDotnet,
        out string? mountSource,
        out string? mountTarget,
        out string? dotnetRoot)
    {
        mountSource = null;
        mountTarget = null;
        dotnetRoot = null;

        var finalTarget = ResolveFinalPath(hostDotnet);
        if (IsUnderBubblewrapSystemPath(hostDotnet))
        {
            return hostDotnet;
        }

        if (IsUnderBubblewrapSystemPath(finalTarget))
        {
            return finalTarget;
        }

        var directory = Path.GetDirectoryName(finalTarget);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return hostDotnet;
        }

        mountSource = directory;
        mountTarget = "/dotnet";
        dotnetRoot = "/dotnet";
        return "/dotnet/" + Path.GetFileName(finalTarget);
    }

    private static string ResolveFinalPath(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                {
                    return Path.GetFullPath(resolved.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Fall back to the unresolved path.
        }

        return Path.GetFullPath(path);
    }

    private static bool IsUnderBubblewrapSystemPath(string path) =>
        BubblewrapSystemPaths.Any(root =>
            string.Equals(path, root, StringComparison.Ordinal)
            || path.StartsWith(root + "/", StringComparison.Ordinal));

    private static DesignRendererIsolation ParseIsolation(string? value, out string? error)
    {
        error = null;
        var normalized = string.IsNullOrWhiteSpace(value) ? "bubblewrap" : value.Trim();
        if (Enum.TryParse<DesignRendererIsolation>(normalized, ignoreCase: true, out var isolation))
        {
            return isolation;
        }

        error = $"DesignStudio:Isolation='{value}' is not supported. Use bubblewrap, docker or process.";
        return DesignRendererIsolation.Process;
    }

    private static string Mount(string source, string target, bool readOnly) =>
        // Docker accepts forward slashes on every host; backslashes in a Windows drive path can
        // be read as an escape by the mount parser.
        $"type=bind,source={source.Replace('\\', '/')},target={target}{(readOnly ? ",readonly" : string.Empty)}";

    private static string? ResolveExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static Dictionary<string, string> DockerEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] names =
        [
            "PATH", "SystemRoot", "windir", "COMSPEC", "PATHEXT", "HOME", "USERPROFILE",
            "DOCKER_HOST", "DOCKER_CONFIG", "DOCKER_CERT_PATH", "DOCKER_TLS_VERIFY", "DOCKER_CONTEXT"
        ];

        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    private static Dictionary<string, string> UnixEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "PATH", "HOME", "LANG", "LC_ALL" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    private static Dictionary<string, string> ProcessEnvironment(string outputRoot, string? nugetCache)
    {
        var temp = Path.Combine(outputRoot, "tmp");
        var home = Path.Combine(outputRoot, "dotnet-home");
        var userProfile = Path.Combine(outputRoot, "user-profile");
        var appData = Path.Combine(userProfile, "AppData", "Roaming");
        var localAppData = Path.Combine(userProfile, "AppData", "Local");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(userProfile);
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(localAppData);

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_HOME"] = home,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            // The process-isolated renderer runs `dotnet run` for the renderer project and then
            // builds the fixture project. Concurrent suites must not share MSBuild server nodes.
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["MSBUILDTERMINALLOGGER"] = "off",
            ["UseSharedCompilation"] = "false",
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["TMPDIR"] = temp,
            // Keep dotnet/npm/MSBuild from writing into the host user profile in process mode.
            ["HOME"] = home,
            ["USERPROFILE"] = userProfile,
            ["APPDATA"] = appData,
            ["LOCALAPPDATA"] = localAppData
        };

        // The isolated HOME/profile must not force a fresh NuGet restore on every render: the
        // package cache is not a secret, and an offline project build needs the host cache.
        if (!string.IsNullOrWhiteSpace(nugetCache))
        {
            environment["NUGET_PACKAGES"] = nugetCache;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "SystemRoot", "windir", "COMSPEC", "PATHEXT", "PATH" })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    environment[name] = value;
                }
            }
        }
        else
        {
            foreach (var name in new[] { "PATH", "LANG", "LC_ALL" })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    environment[name] = value;
                }
            }
        }

        return environment;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Builds the shell command line for <see cref="ProcessCommandRunner"/>. The executable must
    /// not be the first quoted token on Windows: <c>cmd.exe /c</c> strips the outer quote pair and
    /// turns <c>"docker" "run"</c> into <c>docker" "run</c>, which is not a command. When the
    /// executable path itself contains a space, <c>call</c> keeps the quoted path intact.
    /// </summary>
    private static string Compose(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
        {
            return string.Empty;
        }

        var executable = arguments[0];
        var command = OperatingSystem.IsWindows() && executable.Contains(' ')
            ? "call " + Quote(executable)
            : executable;
        return command + " " + string.Join(' ', arguments.Skip(1).Select(Quote));
    }
}
