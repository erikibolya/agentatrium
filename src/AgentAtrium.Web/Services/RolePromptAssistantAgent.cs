using System.Net;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The production read-only agent. It uses the existing <see cref="IOpenCodeRunApi"/> router and the
/// role-assistant lane, selects only the configured neutral agent and never calls git, a task, a
/// role write or a shell. Every transport failure becomes a typed seam failure so the service can
/// return a stable code without leaking a raw OpenCode response.
/// </summary>
public sealed class OpenCodeRolePromptAssistantAgent(
    IOpenCodeRunApi openCode,
    IOptions<RolePromptAssistantOptions> options,
    TimeProvider time,
    ILogger<OpenCodeRolePromptAssistantAgent> logger) : IRolePromptAssistantAgent
{
    private readonly RolePromptAssistantOptions _options = options.Value;

    public async Task<string> CreateSessionAsync(
        string directory,
        string title,
        string agentName,
        OpenCodeModelRef? model = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var selectedAgent = string.IsNullOrWhiteSpace(agentName)
            ? _options.AgentName
            : agentName;
        if (string.IsNullOrWhiteSpace(selectedAgent))
        {
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.Disabled,
                "The role assistant agent is not configured.");
        }

        try
        {
            var session = await openCode.CreateSessionAsync(
                directory,
                title,
                OpenCodeSessionKind.RoleAssistant,
                cancellationToken);
            await openCode.SetAgentAsync(session.Id, selectedAgent, model, cancellationToken);
            return session.Id;
        }
        catch (OpenCodeProtocolException ex) when (IsUnknownAgent(ex))
        {
            // The agent file is installed system-wide; an unknown agent means the deployment has
            // not installed it. This is the only place that maps to RoleMissing.
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.RoleMissing,
                "The role assistant agent is not installed.");
        }
        catch (OpenCodeTimeoutException)
        {
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.Timeout,
                "The role assistant timed out.");
        }
        catch (OpenCodeException)
        {
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.ProtocolError,
                "The role assistant session could not be created.");
        }
    }

    public async Task<string?> AskAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        try
        {
            await openCode.PromptAsync(sessionId, text, cancellationToken);
            var deadline = time.GetUtcNow().AddSeconds(_options.ClampedTimeoutSeconds);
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
        catch (OpenCodeTimeoutException)
        {
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.Timeout,
                "The role assistant timed out.");
        }
        catch (OpenCodeProtocolException ex)
        {
            // Only agent selection can prove that the agent is missing. A 400/404 here is an
            // expired or unaddressable session, so it stays a protocol error instead of being
            // reported as an unavailable assistant.
            logger.LogInformation(
                "The role assistant session failed with OpenCode status {StatusCode}.",
                (int?)ex.StatusCode ?? 0);
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.ProtocolError,
                "The role assistant session failed.");
        }
        catch (OpenCodeException)
        {
            throw new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.ProtocolError,
                "The role assistant session failed.");
        }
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
            logger.LogInformation(
                "The role assistant session {SessionId} could not be interrupted.",
                sessionId);
        }
    }

    private static bool IsUnknownAgent(OpenCodeProtocolException exception) =>
        exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound;
}
