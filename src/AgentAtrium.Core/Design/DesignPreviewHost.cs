namespace AgentAtrium.Core.Design;

/// <summary>
/// Everything the preview host needs to start one isolated instance. It deliberately carries no
/// production connection string, no API key and no workspace path: the isolated instance renders a
/// preview-only database and the design variant artifacts, nothing else.
/// </summary>
public sealed record DesignPreviewLaunchRequest(
    Guid SessionId,
    Guid ProjectId,
    Guid StudyId,
    Guid VariantId,
    int Round,
    string ContainerName,
    string Image,
    string Network,
    string BindAddress,
    int HostPort,
    string PreviewDatabaseName,
    string PreviewDatabaseConnection,
    string ArtifactDirectory,
    DateTimeOffset ExpiresAt,
    string MemoryLimit,
    string CpuLimit,
    int PidsLimit);

/// <summary>
/// The result of one start call. A failure is not thrown: the studio falls back to the static
/// snapshot and shows the sanitized reason.
/// </summary>
public sealed record DesignPreviewHostResult(
    bool Succeeded,
    string? InstanceId,
    string? InstanceUrl,
    string? Error)
{
    public static DesignPreviewHostResult Ok(string instanceId, string instanceUrl) =>
        new(true, instanceId, instanceUrl, null);

    public static DesignPreviewHostResult Failed(string error) =>
        new(false, null, null, error);
}

/// <summary>
/// The result of one stop call. A stop is only successful when the instance is gone; anything else
/// keeps the session row active so the reaper can retry the cleanup instead of leaking a container.
/// </summary>
public sealed record DesignPreviewStopResult(bool Succeeded, string? Error)
{
    public static DesignPreviewStopResult Ok() => new(true, null);

    public static DesignPreviewStopResult Failed(string error) => new(false, error);
}

/// <summary>
/// Starts and stops the isolated instance behind a live design preview (phase 2 in
/// <c>docs/DESIGN_STUDIO.md</c>). The implementation runs a preview-only container with an internal
/// network, no production secrets and a separate database. <see cref="IsAvailable"/> is false when
/// the host is not configured; the platform then keeps the static snapshot only.
/// </summary>
public interface IProjectDesignPreviewHost
{
    /// <summary>False when no isolated host is configured for this deployment.</summary>
    bool IsAvailable { get; }

    /// <summary>Starts one instance. The caller owns the session row; the host owns the process.</summary>
    Task<DesignPreviewHostResult> StartAsync(
        DesignPreviewLaunchRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the instance. It is idempotent: an already removed instance or an empty id is a
    /// success, so a TTL cleanup pass and an explicit stop can both run without failing. A real
    /// failure is returned, never swallowed, so the caller keeps the row for the next retry.
    /// </summary>
    Task<DesignPreviewStopResult> StopAsync(
        string? instanceId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A host that never starts anything. It is the safe default for a deployment that has not
/// configured the preview container; the static snapshot remains the only preview.
/// </summary>
public sealed class DisabledDesignPreviewHost : IProjectDesignPreviewHost
{
    public bool IsAvailable => false;

    public Task<DesignPreviewHostResult> StartAsync(
        DesignPreviewLaunchRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DesignPreviewHostResult.Failed(
            "Live preview is not configured for this deployment."));

    public Task<DesignPreviewStopResult> StopAsync(
        string? instanceId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DesignPreviewStopResult.Ok());
}
