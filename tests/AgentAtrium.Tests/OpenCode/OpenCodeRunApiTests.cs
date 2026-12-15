using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.OpenCode;

public sealed class OpenCodeRunApiTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task CreateSession_SendsLocationDirectoryAndReadsDataEnvelope()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "M2.8 run", cancellationToken: timeout.Token);

            Assert.StartsWith("ses_", created.Id, StringComparison.Ordinal);
            Assert.Equal(directory, created.Directory);
            Assert.Equal("M2.8 run", created.Title);

            var session = server.FindSession(created.Id);
            Assert.NotNull(session);
            Assert.Equal(directory, session!.RequestedDirectory);
            Assert.Equal("M2.8 run", session.Title);

            var request = Assert.Single(
                server.Requests,
                item => item.Method == "POST" && item.Path == "/api/session");
            using var body = ParseBody(request);
            var location = body.RootElement.GetProperty("location");

            Assert.Equal(directory, location.GetProperty("directory").GetString());
            Assert.Equal("M2.8 run", body.RootElement.GetProperty("title").GetString());
            Assert.False(body.RootElement.TryGetProperty("directory", out _));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task CreateSession_WrongDirectory_IsVisibleInTheCreatedSession()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WrongDirectory);
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Wrong directory", cancellationToken: timeout.Token);

            Assert.NotEqual(directory, created.Directory);
            Assert.Equal(directory, server.FindSession(created.Id)!.RequestedDirectory);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SetAgentAndModel_SendSeparatePublishedBodiesBeforePrompt()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Agent selection", cancellationToken: timeout.Token);
            var model = new OpenCodeModelRef("fake-model", "fake-provider", "fast");

            await api.SetAgentAsync(created.Id, "build", model, timeout.Token);
            await api.PromptAsync(created.Id, "Implement the change", timeout.Token);

            var session = server.FindSession(created.Id);
            Assert.NotNull(session);
            Assert.Equal("build", session!.Agent);
            Assert.NotNull(session.Model);
            Assert.Equal("fake-model", session.Model!.Id);
            Assert.Equal("fake-provider", session.Model.ProviderId);
            Assert.Equal("fast", session.Model.Variant);
            Assert.Equal("Implement the change", session.Prompt);

            var requests = server.Requests.ToList();
            var agentIndex = requests.FindIndex(item =>
                item.Method == "POST" && item.Path == $"/api/session/{created.Id}/agent");
            var modelIndex = requests.FindIndex(item =>
                item.Method == "POST" && item.Path == $"/api/session/{created.Id}/model");
            var promptIndex = requests.FindIndex(item =>
                item.Method == "POST" && item.Path == $"/api/session/{created.Id}/prompt");

            Assert.True(agentIndex >= 0, "The agent request was not sent.");
            Assert.True(modelIndex > agentIndex, "The model must be selected after the agent.");
            Assert.True(promptIndex > modelIndex, "The prompt must be queued after agent and model selection.");

            using var agentBody = ParseBody(requests[agentIndex]);
            Assert.Equal("build", agentBody.RootElement.GetProperty("agent").GetString());
            Assert.False(agentBody.RootElement.TryGetProperty("model", out _));

            using var modelBody = ParseBody(requests[modelIndex]);
            var modelPayload = modelBody.RootElement.GetProperty("model");
            Assert.Equal("fake-model", modelPayload.GetProperty("id").GetString());
            Assert.Equal("fake-provider", modelPayload.GetProperty("providerID").GetString());
            Assert.Equal("fast", modelPayload.GetProperty("variant").GetString());

            using var promptBody = ParseBody(requests[promptIndex]);
            Assert.Equal("Implement the change", promptBody.RootElement.GetProperty("text").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SetAgent_WithoutModel_DoesNotCallModelEndpoint()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Agent only", cancellationToken: timeout.Token);

            await api.SetAgentAsync(created.Id, "build", model: null, timeout.Token);

            Assert.Equal("build", server.FindSession(created.Id)!.Agent);
            Assert.DoesNotContain(
                server.Requests,
                request => request.Path == $"/api/session/{created.Id}/model");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_SendsTextAndAcceptsPublishedQueuedResponse()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Prompt", cancellationToken: timeout.Token);

            await api.PromptAsync(created.Id, "Implement the change", timeout.Token);

            Assert.Equal("Implement the change", server.FindSession(created.Id)!.Prompt);

            var request = Assert.Single(
                server.Requests,
                item => item.Method == "POST" && item.Path == $"/api/session/{created.Id}/prompt");
            using var body = ParseBody(request);
            Assert.Equal("Implement the change", body.RootElement.GetProperty("text").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Theory]
    [InlineData(202)]
    [InlineData(204)]
    public async Task Prompt_ToleratesQueuedStatusCodes(int promptStatusCode)
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.PromptStatusCode = promptStatusCode;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Prompt status", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Queue the message", timeout.Token);
            Assert.Equal("Queue the message", server.FindSession(created.Id)!.Prompt);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_502SkillLoadError_ThrowsProtocolWithBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "skill failed to load";
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Skill failure", cancellationToken: timeout.Token);

            var exception = await Assert.ThrowsAsync<OpenCodeProtocolException>(() =>
                api.PromptAsync(created.Id, "This triggers a skill", timeout.Token));

            Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
            Assert.NotNull(exception.ResponseBody);
            Assert.Contains("SkillLoadError", exception.ResponseBody!, StringComparison.Ordinal);
            Assert.Contains("skill failed to load", exception.ResponseBody!, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_502WithoutSkillLoadErrorTag_ThrowsUnavailable()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "bad gateway";
        server.PromptFailureTag = null;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Proxy failure", cancellationToken: timeout.Token);

            var exception = await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
                api.PromptAsync(created.Id, "Fail through a proxy", timeout.Token));

            Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
            Assert.Contains("bad gateway", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_500_ThrowsUnavailable()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "server exploded";
        server.PromptFailureStatusCode = 500;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Server failure", cancellationToken: timeout.Token);

            var exception = await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
                api.PromptAsync(created.Id, "Fail", timeout.Token));

            Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
            Assert.Contains("server exploded", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_ReturnsAfterNoContentWithoutInterrupting()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Wait", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Do the work", timeout.Token);

            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var session = server.FindSession(created.Id);
            Assert.NotNull(session);
            Assert.Equal("completed", session!.Status);
            Assert.Equal("succeeded", session.Outcome);
            Assert.Single(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/experimental/session/{created.Id}/wait");
            Assert.DoesNotContain(
                server.Requests,
                request => request.Path == $"/api/session/{created.Id}/interrupt");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_SessionNotFound_ThrowsProtocolWithPublishedBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var exception = await Assert.ThrowsAsync<OpenCodeProtocolException>(() =>
            api.WaitAsync("ses_missing", DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.NotNull(exception.ResponseBody);
        Assert.Contains("SessionNotFoundError", exception.ResponseBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wait_503_ThrowsUnavailable()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "wait is unavailable";
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Wait unavailable", cancellationToken: timeout.Token);

            var exception = await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
                api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
            Assert.Contains("wait is unavailable", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_TimeoutWhileReadingA503Body_LeavesInterruptToTheSupervisor()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Stalled 503", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);

            server.Mode = FakeOpenCodeMode.Fail;
            server.WaitFailureBodyDelayMs = 2000;

            await Assert.ThrowsAsync<OpenCodeTimeoutException>(() =>
                api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddMilliseconds(600), timeout.Token));

            Assert.DoesNotContain(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/session/{created.Id}/interrupt");
            Assert.Equal("running", server.FindSession(created.Id)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_Timeout_DoesNotInterrupt()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Timeout", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work until the deadline", timeout.Token);

            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(600);
            var stopwatch = Stopwatch.StartNew();

            var exception = await Assert.ThrowsAsync<OpenCodeTimeoutException>(() =>
                api.WaitAsync(created.Id, deadline, timeout.Token));

            stopwatch.Stop();
            Assert.Equal(deadline, exception.Deadline);
            Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5));

            Assert.DoesNotContain(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/session/{created.Id}/interrupt");
            Assert.Equal("running", server.FindSession(created.Id)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_DeadlineAlreadyPassed_DoesNotInterrupt()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Expired deadline", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Never observed running", timeout.Token);

            await Assert.ThrowsAsync<OpenCodeTimeoutException>(() =>
                api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(-1), timeout.Token));

            Assert.DoesNotContain(
                server.Requests,
                request => request.Path.EndsWith("/wait", StringComparison.Ordinal));
            Assert.DoesNotContain(
                server.Requests,
                request => request.Path == $"/api/session/{created.Id}/interrupt");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_ReadsPublishedEnvelopeAndFiltersAssistantContent()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Messages", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Write the report", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var messages = await api.GetMessagesAsync(created.Id, timeout.Token);

            Assert.Equal(3, messages.Messages.Count);
            var user = Assert.Single(messages.Messages, message => message.Type == "user");
            Assert.Equal("Write the report", user.Text);

            var assistant = Assert.Single(messages.Messages, message => message.Type == "assistant");
            Assert.Equal(server.AssistantReply, assistant.Text);
            Assert.DoesNotContain(server.AssistantReply + "\n" + server.AssistantReply, assistant.Text);
            Assert.Equal(server.AssistantReply, messages.Summary);

            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" &&
                           request.Path.StartsWith(
                               $"/api/session/{created.Id}/message?order=asc&limit=100",
                               StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_FollowsCursor()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.MessagePageSize = 1;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Paged messages", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Write the report", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var messages = await api.GetMessagesAsync(created.Id, timeout.Token);

            Assert.Equal(3, messages.Messages.Count);
            Assert.Equal(server.AssistantReply, messages.Summary);

            var messageRequests = server.Requests
                .Where(request => request.Method == "GET" &&
                                  request.Path.StartsWith(
                                      $"/api/session/{created.Id}/message",
                                      StringComparison.Ordinal))
                .ToList();

            Assert.True(messageRequests.Count >= 3, "Expected at least three message pages.");
            Assert.Contains("order=asc", messageRequests[0].Path, StringComparison.Ordinal);
            Assert.DoesNotContain("order=", messageRequests[1].Path, StringComparison.Ordinal);
            Assert.Contains("cursor=", messageRequests[1].Path, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_ExposeFailedIdleOutcomeAndError()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.FailureMessage = "the agent failed";
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Failed idle", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);

            server.Mode = FakeOpenCodeMode.Fail;
            await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
                api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token));

            var messages = await api.GetMessagesAsync(created.Id, timeout.Token);
            var idle = Assert.Single(messages.Messages, message => message.Type == "idle");

            Assert.Equal("failed", idle.Outcome);
            Assert.NotNull(idle.Error);
            Assert.Equal("error", idle.Error!.Type);
            Assert.Equal("the agent failed", idle.Error.Message);

            var stats = await api.GetStatsAsync(created.Id, timeout.Token);
            Assert.Equal("failed", stats.Session.Outcome);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_SummaryIsNull_WhenAssistantHasNoText()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.AssistantReply = string.Empty;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "No assistant text", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Do not use this as the summary", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var messages = await api.GetMessagesAsync(created.Id, timeout.Token);

            Assert.Null(messages.Summary);
            var assistant = Assert.Single(messages.Messages, message => message.Type == "assistant");
            Assert.Equal(string.Empty, assistant.Text);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Stats_MapsAggregateAndSessionInfo()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Stats", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Spend some tokens", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var stats = await api.GetStatsAsync(created.Id, timeout.Token);

            Assert.Equal(0.01m, stats.Total.Cost);
            Assert.Equal(1234, stats.Total.Tokens);
            Assert.Equal(1000, stats.Total.InputTokens);
            Assert.Equal(234, stats.Total.OutputTokens);
            Assert.Equal(0.01m, stats.Cost);
            Assert.Equal(1234, stats.Tokens);
            Assert.Equal(1L, stats.SessionCount);

            Assert.Equal(created.Id, stats.Session.SessionId);
            Assert.Equal(0.01m, stats.Session.Cost);
            Assert.Equal(1234, stats.Session.Tokens);
            Assert.Equal("succeeded", stats.Session.Outcome);

            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" &&
                           request.Path == "/api/experimental/session/stats");
            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" && request.Path == $"/api/session/{created.Id}");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Stats_DistinguishesAggregateTotalsFromTheRequestedSession()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var first = await api.CreateSessionAsync(directory, "First", cancellationToken: timeout.Token);
            var second = await api.CreateSessionAsync(directory, "Second", cancellationToken: timeout.Token);
            await api.PromptAsync(first.Id, "Work on the first", timeout.Token);
            await api.PromptAsync(second.Id, "Work on the second", timeout.Token);

            var stats = await api.GetStatsAsync(first.Id, timeout.Token);

            Assert.Equal(2L, stats.SessionCount);
            Assert.Equal(0.02m, stats.Total.Cost);
            Assert.Equal(2468, stats.Total.Tokens);
            Assert.Equal(first.Id, stats.Session.SessionId);
            Assert.Equal(0.01m, stats.Session.Cost);
            Assert.Equal(0.01m, stats.Cost);
            Assert.Equal(1234, stats.Tokens);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Diff_MapsPublishedEnvelopeAndStatus()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "src/output.txt";
        server.EditContent = "line one\nline two\n";
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Diff", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Edit the file", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var diff = await api.GetDiffAsync(created.Id, timeout.Token);

            var file = Assert.Single(diff.Files);
            Assert.Equal("src/output.txt", file.File);
            Assert.Equal(2L, file.Additions);
            Assert.Equal(0L, file.Deletions);
            Assert.Equal("added", file.Status);
            Assert.Contains("+line one", file.Patch, StringComparison.Ordinal);
            Assert.Contains("+line two", file.Patch, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task UnknownSession_ThrowsProtocolWithRawBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var exception = await Assert.ThrowsAsync<OpenCodeProtocolException>(() =>
            api.GetDiffAsync("ses_missing", timeout.Token));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.NotNull(exception.ResponseBody);
        Assert.Contains("SessionNotFoundError", exception.ResponseBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectionFailure_ThrowsUnavailable()
    {
        var address = UnusedLoopbackAddress();
        using var client = new HttpClient
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(30)
        };
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var exception = await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
            api.GetStatsAsync("ses_1", timeout.Token));

        Assert.Contains("unavailable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MalformedJson_ThrowsProtocol()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Malformed", cancellationToken: timeout.Token);
            server.ReturnMalformedJson = true;

            var exception = await Assert.ThrowsAsync<OpenCodeProtocolException>(() =>
                api.GetStatsAsync(created.Id, timeout.Token));

            Assert.Equal(HttpStatusCode.OK, exception.StatusCode);
            Assert.Contains("malformed", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(exception.ResponseBody);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task BaseAddressPath_IsPreserved()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(basePath: "/prefix");
        using var client = new HttpClient
        {
            BaseAddress = new Uri(server.BaseAddress, "prefix/"),
            Timeout = TimeSpan.FromSeconds(60)
        };
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Prefixed base address", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            Assert.Equal(directory, created.Directory);
            Assert.Equal("completed", server.FindSession(created.Id)!.Status);
            Assert.Contains(
                server.Requests,
                request => request.Path == "/prefix/api/session");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersRunApiWithInfiniteTimeout()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var http = factory.CreateClient(DependencyInjection.RunApiHttpClientName);

        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
        Assert.Equal(new Uri("http://127.0.0.1:4096/"), http.BaseAddress);
        Assert.IsType<OpenCodeRunApi>(provider.GetRequiredService<IOpenCodeRunApi>());
    }

    private static OpenCodeRunApi CreateApi(HttpClient client) =>
        new(client, NullLogger<OpenCodeRunApi>.Instance);

    private static JsonDocument ParseBody(FakeOpenCodeRequest request)
    {
        Assert.False(string.IsNullOrWhiteSpace(request.Body), "The request body was not recorded.");
        return JsonDocument.Parse(request.Body!);
    }

    private static string NewTempDirectory() =>
        Path.Combine(Path.GetTempPath(), "agentatrium-run-" + Guid.NewGuid().ToString("N"));

    private static Uri UnusedLoopbackAddress()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new Uri($"http://127.0.0.1:{port}/");
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }
}
