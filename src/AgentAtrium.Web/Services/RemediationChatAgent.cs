using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The bounded settings of the task-scoped remediation chat. The agent name must identify a
/// read-only OpenCode agent. The reply timeout bounds a single chat exchange, and every persisted
/// message is cut to <see cref="MaxMessageChars"/> after redaction.
/// </summary>
public sealed class RemediationChatOptions
{
    public const string SectionName = "RemediationChat";

    /// <summary>The OpenCode agent used for the chat. It is expected to deny edit and shell tools.</summary>
    public string AgentName { get; init; } = "reviewer";

    /// <summary>How long one chat exchange may wait for the agent to become idle.</summary>
    public int ReplyTimeoutSeconds { get; init; } = 90;

    /// <summary>Maximum stored characters for one human or agent message.</summary>
    public int MaxMessageChars { get; init; } = 4000;
}

/// <summary>
/// The read-only session seam used by the remediation chat. The production implementation talks to
/// OpenCode; tests replace it without a network or a real model. It deliberately exposes no edit,
/// shell, task or retry operation: the only possible effects are prompt, wait, read and interrupt.
/// </summary>
public interface IRemediationChatAgent
{
    /// <summary>Creates a chat session and selects the given read-only agent. Returns the session id.</summary>
    Task<string> CreateSessionAsync(
        string directory,
        string title,
        string agentName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the session and waits for it to become idle. Returns the latest assistant text, or
    /// null when the agent produced no readable text. A missing session throws an OpenCode
    /// protocol exception with status 404 so the caller can report the expired state.
    /// </summary>
    Task<string?> AskAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>Best-effort interrupt of a chat session.</summary>
    Task StopAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// A narrow snapshot seam for the chat's read-only guarantee. The production implementation reads
/// the real checkout's HEAD and dirty state; tests can replace it without git. <see cref="CaptureStateAsync"/>
/// returns null when the path is absent or not a usable worktree, in which case there is nothing to
/// verify and the exchange proceeds.
/// </summary>
public interface IRemediationChatWorktreeGuard
{
    /// <summary>Returns an opaque state string for the worktree, or null when it cannot be read.</summary>
    Task<string?> CaptureStateAsync(string? worktreePath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Compares the real worktree before and after a chat exchange, mirroring the review gate. A chat
/// agent that edits or commits anything changes the state and is never trusted.
/// </summary>
public sealed class WorktreeRemediationChatGuard(
    IWorktreeService worktrees,
    ILogger<WorktreeRemediationChatGuard> logger) : IRemediationChatWorktreeGuard
{
    public async Task<string?> CaptureStateAsync(
        string? worktreePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(worktreePath))
        {
            return null;
        }

        try
        {
            // Only Path is used by ResolveHeadAsync and IsDirtyAsync; the chat has no branch/base
            // facts to supply and never needs them.
            var handle = new WorktreeHandle(worktreePath, string.Empty, string.Empty);
            var head = await worktrees.ResolveHeadAsync(handle, cancellationToken);
            var dirty = await worktrees.IsDirtyAsync(handle, cancellationToken);
            return head + "|" + (dirty ? "dirty" : "clean");
        }
        catch (WorktreeException ex)
        {
            logger.LogDebug(ex, "The remediation chat could not read the worktree state at {Path}.", worktreePath);
            return null;
        }
    }
}

/// <summary>
/// The production chat agent. It creates a <see cref="OpenCodeSessionKind.Chat"/> session so the
/// worker routes every call to its bounded chat lane, then selects the configured read-only agent.
/// It never calls the git, verify, task or retry services.
/// </summary>
public sealed class OpenCodeRemediationChatAgent(
    IOpenCodeRunApi openCode,
    IOptions<RemediationChatOptions> options,
    TimeProvider time,
    ILogger<OpenCodeRemediationChatAgent> logger) : IRemediationChatAgent
{
    private readonly RemediationChatOptions _options = options.Value;

    public async Task<string> CreateSessionAsync(
        string directory,
        string title,
        string agentName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);

        var session = await openCode.CreateSessionAsync(
            directory,
            title,
            OpenCodeSessionKind.Chat,
            cancellationToken);

        await openCode.SetAgentAsync(
            session.Id,
            string.IsNullOrWhiteSpace(agentName) ? _options.AgentName : agentName,
            model: null,
            cancellationToken);

        return session.Id;
    }

    public async Task<string?> AskAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        await openCode.PromptAsync(sessionId, text, cancellationToken);

        var deadline = time.GetUtcNow().AddSeconds(Math.Clamp(_options.ReplyTimeoutSeconds, 5, 600));
        await openCode.WaitAsync(sessionId, deadline, cancellationToken);

        var messages = await openCode.GetMessagesAsync(sessionId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(messages.Summary))
        {
            return messages.Summary.Trim();
        }

        for (var index = messages.Messages.Count - 1; index >= 0; index--)
        {
            var message = messages.Messages[index];
            if (string.Equals(message.Type, "assistant", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(message.Text))
            {
                return message.Text.Trim();
            }
        }

        return null;
    }

    public async Task StopAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await openCode.InterruptAsync(sessionId, cancellationToken);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            // Stopping is best effort. A missing or already-idle session is not an error the human
            // needs to see; the conversation is closed durably regardless.
            logger.LogInformation(ex, "The remediation chat session {SessionId} could not be interrupted.", sessionId);
        }
    }
}
