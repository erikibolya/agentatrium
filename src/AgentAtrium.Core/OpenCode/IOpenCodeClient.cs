namespace AgentAtrium.Core.OpenCode;

public interface IOpenCodeClient
{
    Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(CancellationToken cancellationToken = default);
}

public sealed record OpenCodeHealth(bool IsOnline, string? Version, string? Message);

public sealed record OpenCodeSessionInfo(string Id, string? Title, string? Directory, string? Status);
