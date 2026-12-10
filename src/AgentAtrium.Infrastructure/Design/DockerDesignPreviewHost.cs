using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>The outcome of one preview host command.</summary>
public sealed record DesignPreviewProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs the preview host CLI (Docker in production). Tests replace it to avoid a daemon.</summary>
public interface IDesignPreviewProcessRunner
{
    Task<DesignPreviewProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class SystemDesignPreviewProcessRunner : IDesignPreviewProcessRunner
{
    public async Task<DesignPreviewProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new DesignPreviewProcessResult(
            process.ExitCode,
            await stdout,
            await stderr);
    }
}

/// <summary>The exact Docker invocation for one preview instance, kept inspectable for tests.</summary>
public sealed record DesignPreviewPlan(
    string Executable,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment)
{
    public string ContainerName => Environment["ATRIUM_PREVIEW_CONTAINER"];
    public string PreviewDatabase => Environment["ATRIUM_PREVIEW_DATABASE"];
}

/// <summary>
/// Starts the isolated preview container. The container runs on an internal Docker network (no
/// outbound traffic), publishes only a loopback port, drops capabilities, runs non-root with a
/// read-only root and uses a dedicated preview database. It never receives the production
/// connection string, application secrets or the workspace mount; a deployment that has not
/// configured both the signing key and the preview database keeps the static snapshot.
/// </summary>
public sealed partial class DockerDesignPreviewHost(
    IOptions<DesignStudioOptions> options,
    IConfiguration configuration,
    IDesignPreviewProcessRunner runner,
    ILogger<DockerDesignPreviewHost>? logger = null) : IProjectDesignPreviewHost
{
    private static readonly Regex SafeInstanceId = new(
        "^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly DesignStudioOptions _options = options.Value;

    /// <summary>
    /// A configured host must also be provably separate from production: the preview database
    /// template carries a <c>{database}</c> placeholder and is never the app connection string.
    /// </summary>
    public bool IsAvailable =>
        _options.IsLivePreviewConfigured
        && IsPreviewDatabaseIsolated(_options.PreviewDatabaseConnection, configuration);

    public async Task<DesignPreviewHostResult> StartAsync(
        DesignPreviewLaunchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            return DesignPreviewHostResult.Failed(
                "Live preview is not configured for this deployment.");
        }

        var plan = BuildPlan(request, _options.PreviewDatabaseConnection!, _options.PreviewDockerPath);
        try
        {
            var network = await runner.RunAsync(
                _options.PreviewDockerPath,
                ["network", "inspect", "--format", "{{.Internal}}", _options.PreviewNetwork],
                cancellationToken);
            if (network.Succeeded)
            {
                // A pre-existing non-internal network would give the container egress, so it is
                // refused instead of being reused silently.
                if (!string.Equals(network.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    logger?.LogWarning(
                        "The preview network {Network} exists but is not internal; live preview stays unavailable.",
                        _options.PreviewNetwork);
                    return DesignPreviewHostResult.Failed(
                        "The isolated preview network is not internal.");
                }
            }
            else
            {
                var created = await runner.RunAsync(
                    _options.PreviewDockerPath,
                    ["network", "create", "--internal", _options.PreviewNetwork],
                    cancellationToken);
                if (!created.Succeeded)
                {
                    logger?.LogWarning(
                        "The preview network {Network} could not be created; live preview stays unavailable.",
                        _options.PreviewNetwork);
                    return DesignPreviewHostResult.Failed(
                        "The isolated preview network could not be created.");
                }
            }

            var started = await runner.RunAsync(
                plan.Executable,
                plan.Arguments,
                cancellationToken);
            if (!started.Succeeded)
            {
                // The CLI's stderr can echo arguments; log a bounded snippet and return a generic
                // typed reason so a connection string or token never reaches the studio.
                logger?.LogWarning(
                    "Starting the design preview container {Container} failed with exit code {ExitCode}.",
                    request.ContainerName,
                    started.ExitCode);
                return DesignPreviewHostResult.Failed(
                    "The isolated preview instance did not start.");
            }

            var instanceUrl = $"http://{request.BindAddress}:{request.HostPort}";
            return DesignPreviewHostResult.Ok(request.ContainerName, instanceUrl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The design preview container {Container} could not be started.",
                request.ContainerName);
            return DesignPreviewHostResult.Failed(
                "The isolated preview instance did not start.");
        }
    }

    public async Task<DesignPreviewStopResult> StopAsync(
        string? instanceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return DesignPreviewStopResult.Ok();
        }

        if (!SafeInstanceId.IsMatch(instanceId))
        {
            // The name is never passed to the CLI, so it cannot become an argument injection. A
            // row with a corrupt instance id cannot own a container this host started.
            return DesignPreviewStopResult.Failed("The preview instance id is not valid.");
        }

        try
        {
            var removed = await runner.RunAsync(
                _options.PreviewDockerPath,
                ["rm", "--force", instanceId],
                cancellationToken);
            if (removed.Succeeded || IsAlreadyGone(removed))
            {
                return DesignPreviewStopResult.Ok();
            }

            logger?.LogWarning(
                "Stopping the design preview container {Container} failed with exit code {ExitCode}; the reaper retries.",
                instanceId,
                removed.ExitCode);
            return DesignPreviewStopResult.Failed("The isolated preview instance could not be stopped.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The design preview container {Container} could not be stopped; the reaper retries.",
                instanceId);
            return DesignPreviewStopResult.Failed("The isolated preview instance could not be stopped.");
        }
    }

    /// <summary>
    /// Docker reports an already removed container as a CLI error. That is the desired state, not a
    /// failed cleanup, so the row can be closed instead of being retried forever.
    /// </summary>
    private static bool IsAlreadyGone(DesignPreviewProcessResult result) =>
        result.StandardError.Contains("no such container", StringComparison.OrdinalIgnoreCase)
        || result.StandardOutput.Contains("no such container", StringComparison.OrdinalIgnoreCase);

    /// <summary>The isolated Docker invocation. Public so a security test can assert every flag.</summary>
    public static DesignPreviewPlan BuildPlan(
        DesignPreviewLaunchRequest request,
        string previewDatabaseConnection,
        string executable = "docker")
    {
        var connection = previewDatabaseConnection
            .Replace("{database}", request.PreviewDatabaseName, StringComparison.OrdinalIgnoreCase)
            .Replace("{session}", request.SessionId.ToString("N"), StringComparison.OrdinalIgnoreCase);
        var artifactSource = request.ArtifactDirectory.Replace('\\', '/');

        var arguments = new List<string>
        {
            "run",
            "--detach",
            "--rm",
            "--name",
            request.ContainerName,
            "--network",
            request.Network,
            "--read-only",
            "--tmpfs",
            "/tmp:rw,noexec,nosuid,size=64m",
            "--cap-drop",
            "ALL",
            "--security-opt",
            "no-new-privileges",
            "--pids-limit",
            request.PidsLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--memory",
            request.MemoryLimit,
            "--cpus",
            request.CpuLimit,
            "--user",
            "65534:65534",
            "--publish",
            $"{request.BindAddress}:{request.HostPort}:8080",
            "--mount",
            $"type=bind,source={artifactSource},target=/preview,readonly",
            "--env",
            "ASPNETCORE_URLS=http://+:8080",
            "--env",
            "ATRIUM_PREVIEW_ARTIFACT=/preview",
            "--env",
            "ASPNETCORE_ENVIRONMENT=Preview",
            "--env",
            "ATRIUM_PREVIEW=1",
            "--env",
            $"ATRIUM_PREVIEW_CONTAINER={request.ContainerName}",
            "--env",
            $"ATRIUM_PREVIEW_SESSION={request.SessionId:N}",
            "--env",
            $"ATRIUM_PREVIEW_STUDY={request.StudyId}",
            "--env",
            $"ATRIUM_PREVIEW_VARIANT={request.VariantId}",
            "--env",
            $"ATRIUM_PREVIEW_DATABASE={request.PreviewDatabaseName}",
            "--env",
            $"ATRIUM_PREVIEW_EXPIRES_AT={request.ExpiresAt:O}",
            "--env",
            $"ConnectionStrings__Atrium={connection}",
            "--label",
            "atrium.design.preview=true",
            "--label",
            $"atrium.design.session={request.SessionId:N}",
            request.Image
        };

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ASPNETCORE_URLS"] = "http://+:8080",
            ["ASPNETCORE_ENVIRONMENT"] = "Preview",
            ["ATRIUM_PREVIEW_ARTIFACT"] = "/preview",
            ["ATRIUM_PREVIEW"] = "1",
            ["ATRIUM_PREVIEW_CONTAINER"] = request.ContainerName,
            ["ATRIUM_PREVIEW_SESSION"] = request.SessionId.ToString("N"),
            ["ATRIUM_PREVIEW_STUDY"] = request.StudyId.ToString(),
            ["ATRIUM_PREVIEW_VARIANT"] = request.VariantId.ToString(),
            ["ATRIUM_PREVIEW_DATABASE"] = request.PreviewDatabaseName,
            ["ATRIUM_PREVIEW_EXPIRES_AT"] = request.ExpiresAt.ToString("O"),
            ["ConnectionStrings__Atrium"] = connection
        };

        return new DesignPreviewPlan(executable, arguments, environment);
    }

    /// <summary>
    /// True when the preview template is separate from the application database: it has its own
    /// database placeholder and is not the exact production connection string.
    /// </summary>
    public static bool IsPreviewDatabaseIsolated(
        string? previewConnection,
        IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(previewConnection)
            || !previewConnection.Contains("{database}", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var production = configuration.GetConnectionString("Atrium");
        if (string.Equals(previewConnection.Trim(), production?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A template that reuses the production password is a production secret leak even when
        // it names a different database. A preview-only user/password pair is required.
        try
        {
            var preview = new Npgsql.NpgsqlConnectionStringBuilder(previewConnection);
            if (!string.IsNullOrEmpty(preview.Password)
                && !string.IsNullOrWhiteSpace(production))
            {
                var app = new Npgsql.NpgsqlConnectionStringBuilder(production);
                if (string.Equals(preview.Password, app.Password, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        catch (ArgumentException)
        {
            // A malformed connection string can never be a safe preview template.
            return false;
        }

        return true;
    }
}
