using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>
/// A typed stop decision from <see cref="SupervisorLoop"/>'s stop gates. The reason maps to
/// <see cref="LoopStopReason"/>; the detail is persisted verbatim on the project loop.
/// </summary>
public sealed record StopDecision(LoopStopReason Reason, string Detail);
