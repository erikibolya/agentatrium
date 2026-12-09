using AgentAtrium.Core.OpenCode;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// Durable ownership of one OpenCode session created through the server router. The router is a
/// singleton whose in-memory session map dies with the process; this row lets a restarted app send
/// a worker-backed chat or review session back to the worker that owns it, with the lane the
/// session reserved, instead of falling back to the server-local OpenCode. A null
/// <see cref="WorkerId"/> records a session that the local OpenCode owns, so a restart cannot
/// promote a local session to a worker without new evidence.
/// </summary>
public sealed class OpenCodeSessionOwner
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The OpenCode session id returned by the worker or the local server.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>The owning worker; null means the server-local OpenCode owns the session.</summary>
    public Guid? WorkerId { get; set; }
    public WorkerNode? Worker { get; set; }

    /// <summary>The worker lane kind reserved when the session was created.</summary>
    public OpenCodeSessionKind Kind { get; set; } = OpenCodeSessionKind.Run;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
