using System.Net;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The production read-only seam against a fake <see cref="IOpenCodeRunApi"/>. It proves the agent
/// creates only a role-assistant session, selects only the configured neutral agent with the
/// resolved shared role's model, and maps every transport failure to the typed assistant code
/// without leaking a raw response.
/// </summary>
public sealed class RolePromptAssistantAgentTests
{
    [Fact]
    public async Task CreateSessionAsync_UsesTheRoleAssistantLaneAndTheConfiguredNeutralAgent()
    {
        var api = new FakeOpenCodeRunApi();
        var agent = CreateAgent(api);
        var model = new OpenCodeModelRef("deepseek-flash", "deepseek");

        var sessionId = await agent.CreateSessionAsync(
            "/workspace/.atrium/role-assistant/abc",
            "Atrium role draft",
            "atrium-role-assistant",
            model);

        Assert.Equal("session-1", sessionId);
        Assert.Equal(OpenCodeSessionKind.RoleAssistant, api.SessionKind);
        Assert.Equal("/workspace/.atrium/role-assistant/abc", api.Directory);
        Assert.Equal("Atrium role draft", api.Title);
        Assert.Equal("atrium-role-assistant", api.Agent);
        Assert.Equal(model, api.Model);
    }

    [Fact]
    public async Task AskAsync_ExpiredSessionIsAProtocolErrorNotAnUnavailableAssistant()
    {
        var api = new FakeOpenCodeRunApi
        {
            WaitException = new OpenCodeProtocolException(
                "expired session",
                HttpStatusCode.NotFound)
        };
        var agent = CreateAgent(api);

        var exception = await Assert.ThrowsAsync<RolePromptAssistantAgentException>(
            () => agent.AskAsync("session-1", "the built prompt"));

        Assert.Equal(RolePromptAssistantFailureCode.ProtocolError, exception.Code);
    }

    [Fact]
    public async Task AskAsync_ReturnsThePublishedSummaryAndNeverLeaksThePromptAsAnAnswer()
    {
        var api = new FakeOpenCodeRunApi
        {
            Messages = new OpenCodeMessages([], "  {\"displayName\":\"Role\"}  ")
        };
        var agent = CreateAgent(api);

        var answer = await agent.AskAsync("session-1", "the built prompt");

        Assert.Equal("{\"displayName\":\"Role\"}", answer);
        Assert.Equal("the built prompt", api.Prompt);
        Assert.True(api.Waited);
    }

    [Fact]
    public async Task AskAsync_WithoutAssistantText_ReturnsNull()
    {
        var api = new FakeOpenCodeRunApi
        {
            Messages = new OpenCodeMessages(
                [new OpenCodeMessage("m1", "user", "the built prompt", null)],
                Summary: null)
        };
        var agent = CreateAgent(api);

        Assert.Null(await agent.AskAsync("session-1", "the built prompt"));
    }

    [Fact]
    public async Task AskAsync_TimeoutBecomesATypedTimeoutWithoutARawMessage()
    {
        var api = new FakeOpenCodeRunApi
        {
            WaitException = new OpenCodeTimeoutException(
                "raw transport sentence",
                DateTimeOffset.UtcNow)
        };
        var agent = CreateAgent(api);

        var exception = await Assert.ThrowsAsync<RolePromptAssistantAgentException>(
            () => agent.AskAsync("session-1", "the built prompt"));

        Assert.Equal(RolePromptAssistantFailureCode.Timeout, exception.Code);
        Assert.DoesNotContain("raw transport sentence", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskAsync_ProtocolFailureBecomesATypedProtocolError()
    {
        var api = new FakeOpenCodeRunApi
        {
            WaitException = new OpenCodeProtocolException(
                "raw transport sentence",
                HttpStatusCode.InternalServerError,
                "{\"secret\":\"supersecret\"}")
        };
        var agent = CreateAgent(api);

        var exception = await Assert.ThrowsAsync<RolePromptAssistantAgentException>(
            () => agent.AskAsync("session-1", "the built prompt"));

        Assert.Equal(RolePromptAssistantFailureCode.ProtocolError, exception.Code);
        Assert.DoesNotContain("raw transport sentence", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateSessionAsync_UnknownAgentBecomesRoleMissingWithoutASession()
    {
        var api = new FakeOpenCodeRunApi
        {
            SetAgentException = new OpenCodeProtocolException(
                "unknown agent",
                HttpStatusCode.NotFound)
        };
        var agent = CreateAgent(api);

        var exception = await Assert.ThrowsAsync<RolePromptAssistantAgentException>(
            () => agent.CreateSessionAsync("/workspace/.atrium/role-assistant/abc", "title", "atrium-role-assistant"));

        Assert.Equal(RolePromptAssistantFailureCode.RoleMissing, exception.Code);
    }

    private static OpenCodeRolePromptAssistantAgent CreateAgent(FakeOpenCodeRunApi api) =>
        new(
            api,
            Options.Create(new RolePromptAssistantOptions()),
            TimeProvider.System,
            NullLogger<OpenCodeRolePromptAssistantAgent>.Instance);

    private sealed class FakeOpenCodeRunApi : IOpenCodeRunApi
    {
        public OpenCodeSessionKind? SessionKind { get; private set; }
        public string? Directory { get; private set; }
        public string? Title { get; private set; }
        public string? Agent { get; private set; }
        public OpenCodeModelRef? Model { get; private set; }
        public string? Prompt { get; private set; }
        public bool Waited { get; private set; }
        public OpenCodeMessages Messages { get; init; } = new([], null);
        public Exception? WaitException { get; init; }
        public Exception? SetAgentException { get; init; }

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default)
        {
            Directory = directory;
            Title = title;
            SessionKind = sessionKind;
            return Task.FromResult(new OpenCodeCreatedSession("session-1", directory, title));
        }

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default)
        {
            if (SetAgentException is not null)
            {
                return Task.FromException(SetAgentException);
            }

            Agent = agent;
            Model = model;
            return Task.CompletedTask;
        }

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            Prompt = text;
            return Task.CompletedTask;
        }

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default)
        {
            if (WaitException is not null)
            {
                return Task.FromException(WaitException);
            }

            Waited = true;
            return Task.CompletedTask;
        }

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Messages);

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The role assistant never reads stats.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The role assistant never reads a diff.");

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
