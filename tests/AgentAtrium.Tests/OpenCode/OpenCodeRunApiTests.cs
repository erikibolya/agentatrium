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
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CreateSession_SendsDirectoryAndTitle_AndReturnsCreatedDirectory()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "M2.8 run", timeout.Token);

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

            Assert.Equal(directory, body.RootElement.GetProperty("directory").GetString());
            Assert.Equal("M2.8 run", body.RootElement.GetProperty("title").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Theory]
    [InlineData(202)]
    [InlineData(204)]
    public async Task SetAgentAndPrompt_SendExpectedBodies_AndAcceptQueuedResponses(int promptStatusCode)
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.PromptStatusCode = promptStatusCode;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Agent selection", timeout.Token);

            await api.SetAgentAsync(created.Id, "build", "fake/model", timeout.Token);
            await api.PromptAsync(created.Id, "Implement the change", timeout.Token);

            var session = server.FindSession(created.Id);
            Assert.NotNull(session);
            Assert.Equal("build", session!.Agent);
            Assert.Equal("fake/model", session.Model);
            Assert.Equal("Implement the change", session.Prompt);

            var requests = server.Requests.ToList();
            var agentIndex = requests.FindIndex(item =>
                item.Method == "POST" && item.Path == $"/api/session/{created.Id}/agent");
            var promptIndex = requests.FindIndex(item =>
                item.Method == "POST" && item.Path == $"/api/session/{created.Id}/prompt");

            Assert.True(agentIndex >= 0, "The agent request was not sent.");
            Assert.True(promptIndex > agentIndex, "The agent must be selected before the prompt is queued.");

            using var agentBody = ParseBody(requests[agentIndex]);
            Assert.Equal("build", agentBody.RootElement.GetProperty("agent").GetString());
            Assert.Equal("fake/model", agentBody.RootElement.GetProperty("model").GetString());

            using var promptBody = ParseBody(requests[promptIndex]);
            Assert.Equal("Implement the change", promptBody.RootElement.GetProperty("text").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_ReturnsCompleted_WhenAgentStops()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Wait", timeout.Token);
            await api.PromptAsync(created.Id, "Do the work", timeout.Token);

            var result = await api.WaitAsync(
                created.Id,
                DateTimeOffset.UtcNow.AddSeconds(5),
                timeout.Token);

            Assert.True(result.Completed);
            Assert.Equal("completed", result.Status);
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
    public async Task Wait_AcceptsNoContentAsCompleted()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.WaitReturnsNoContent = true;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "No content wait", timeout.Token);
            await api.PromptAsync(created.Id, "Do the work", timeout.Token);

            var result = await api.WaitAsync(
                created.Id,
                DateTimeOffset.UtcNow.AddSeconds(5),
                timeout.Token);

            Assert.True(result.Completed);
            Assert.Equal("idle", result.Status);
            Assert.Equal("completed", server.FindSession(created.Id)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_ReturnsPermissionStateWithoutInterrupting()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.PermissionAsked);
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Permission", timeout.Token);
            await api.PromptAsync(created.Id, "Ask before running", timeout.Token);

            var result = await api.WaitAsync(
                created.Id,
                DateTimeOffset.UtcNow.AddSeconds(5),
                timeout.Token);

            Assert.False(result.Completed);
            Assert.Equal("waiting_for_permission", result.Status);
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
    public async Task Wait_ThrowsTimeout_AndInterruptsExactlyOnce()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Timeout", timeout.Token);
            await api.PromptAsync(created.Id, "Work until the deadline", timeout.Token);
            server.Mode = FakeOpenCodeMode.Hang;

            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(600);
            var stopwatch = Stopwatch.StartNew();

            var exception = await Assert.ThrowsAsync<OpenCodeTimeoutException>(() =>
                api.WaitAsync(created.Id, deadline, timeout.Token));

            stopwatch.Stop();
            Assert.Equal(deadline, exception.Deadline);
            Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5));

            Assert.Single(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/session/{created.Id}/interrupt");
            Assert.Equal("interrupted", server.FindSession(created.Id)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Wait_FallsBackToSessionPolling_WhenWaitEndpointIsMissing()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.WaitEndpointUnavailable = true;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Polling", timeout.Token);
            await api.PromptAsync(created.Id, "Complete on the first poll", timeout.Token);

            var result = await api.WaitAsync(
                created.Id,
                DateTimeOffset.UtcNow.AddSeconds(5),
                timeout.Token);

            Assert.True(result.Completed);
            Assert.Contains(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/experimental/session/{created.Id}/wait");
            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" && request.Path == $"/api/session/{created.Id}");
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
    public async Task Wait_FallsBackToSessionPolling_AndTimesOut()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        server.WaitEndpointUnavailable = true;
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Polling timeout", timeout.Token);
            await api.PromptAsync(created.Id, "Never finish", timeout.Token);

            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(600);
            await Assert.ThrowsAsync<OpenCodeTimeoutException>(() =>
                api.WaitAsync(created.Id, deadline, timeout.Token));

            Assert.Single(
                server.Requests,
                request => request.Method == "POST" &&
                           request.Path == $"/api/session/{created.Id}/interrupt");
            Assert.Equal("interrupted", server.FindSession(created.Id)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_MapAssistantReplyAndSummary()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Messages", timeout.Token);
            await api.PromptAsync(created.Id, "Write the report", timeout.Token);

            var messages = await api.GetMessagesAsync(created.Id, timeout.Token);

            var message = Assert.Single(messages.Messages);
            Assert.False(string.IsNullOrWhiteSpace(message.Id));
            Assert.Equal("assistant", message.Role);
            Assert.Equal(server.AssistantReply, message.Text);
            Assert.Equal(server.AssistantReply, messages.Summary);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Stats_MapCostTokensAndSessionUsage()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Stats", timeout.Token);
            await api.PromptAsync(created.Id, "Spend some tokens", timeout.Token);

            var stats = await api.GetStatsAsync(created.Id, timeout.Token);

            Assert.Equal(0.01m, stats.Total.Cost);
            Assert.Equal(1234, stats.Total.Tokens);
            Assert.Equal(0.01m, stats.Cost);
            Assert.Equal(1234, stats.Tokens);
            Assert.Equal(1, stats.SessionCount);

            Assert.NotNull(stats.Session);
            Assert.Equal(created.Id, stats.Session!.SessionId);
            Assert.Equal(0.01m, stats.Session.Usage.Cost);
            Assert.Equal(1234, stats.Session.Usage.Tokens);
            Assert.Equal("prompted", stats.Session.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Diff_MapsChangedFiles()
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
            var created = await api.CreateSessionAsync(directory, "Diff", timeout.Token);
            await api.PromptAsync(created.Id, "Edit the file", timeout.Token);
            await api.WaitAsync(created.Id, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token);

            var diff = await api.GetDiffAsync(created.Id, timeout.Token);

            var file = Assert.Single(diff.Files);
            Assert.Equal("src/output.txt", file.File);
            Assert.Equal(2, file.Additions);
            Assert.Equal(0, file.Deletions);
            Assert.Contains("+line one", file.Patch, StringComparison.Ordinal);
            Assert.Contains("+line two", file.Patch, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task ServerError_ThrowsUnavailableWithBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "scripted boom";
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Failure", timeout.Token);

            var exception = await Assert.ThrowsAsync<OpenCodeUnavailableException>(() =>
                api.PromptAsync(created.Id, "This will fail", timeout.Token));

            Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
            Assert.Contains("scripted boom", exception.Message, StringComparison.Ordinal);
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
        Assert.Contains("not found", exception.ResponseBody!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectionFailure_ThrowsUnavailable()
    {
        var address = UnusedLoopbackAddress();
        using var client = new HttpClient
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(5)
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
            var created = await api.CreateSessionAsync(directory, "Malformed", timeout.Token);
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
    public async Task WrongDirectory_IsVisibleInTheCreatedSession()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WrongDirectory);
        using var client = server.CreateClient();
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var created = await api.CreateSessionAsync(directory, "Wrong directory", timeout.Token);

            Assert.NotEqual(directory, created.Directory);
            Assert.Equal(directory, server.FindSession(created.Id)!.RequestedDirectory);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task HealthInfoAndActiveSessions_WorkWithOpenCodeClient()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        var api = CreateApi(client);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var health = await observer.GetHealthAsync(timeout.Token);
            Assert.True(health.IsOnline);
            Assert.Equal("fake-1.0", health.Version);

            Assert.Empty(await observer.GetActiveSessionsAsync(timeout.Token));

            var created = await api.CreateSessionAsync(directory, "Live session", timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);

            var active = await observer.GetActiveSessionsAsync(timeout.Token);
            var session = Assert.Single(active);
            Assert.Equal(created.Id, session.Id);
            Assert.Equal(directory, session.Directory);
            Assert.Equal("prompted", session.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Health_FallsBackToInfo_WhenGlobalHealthIsMissing()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.HealthEndpointAvailable = false;
        using var client = server.CreateClient();
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var health = await observer.GetHealthAsync(timeout.Token);

        Assert.True(health.IsOnline);
        Assert.Equal("fake-1.0", health.Version);
        Assert.Contains(
            server.Requests,
            request => request.Method == "GET" && request.Path == "/api/info");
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
