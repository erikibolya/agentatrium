using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Reads the transcript of the newest active persisted run of one agent. It never creates a
/// session and never returns demo messages; a missing run or session is an explicit state.
/// </summary>
public interface IDeskTranscriptService
{
    Task<DeskTranscript> GetAsync(
        Guid agentId,
        int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
        CancellationToken cancellationToken = default);
}
