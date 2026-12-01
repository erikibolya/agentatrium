using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AgentAtrium.Tests.Fixtures;

public sealed class FakeOpenCodeServerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CreateSession_ReturnsRequestedDirectory()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            using var response = await PostJsonAsync(
                client,
                "/api/session",
                new { directory, title = "Build the thing" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            var root = document.RootElement;
            var id = root.GetProperty("id").GetString();

            Assert.False(string.IsNullOrWhiteSpace(id));
            Assert.Equal(directory, root.GetProperty("directory").GetString());
            Assert.Equal("Build the thing", root.GetProperty("title").GetString());

            var session = server.FindSession(id!);
            Assert.NotNull(session);
            Assert.Equal(directory, session!.RequestedDirectory);
            Assert.Equal(directory, session.Directory);
            Assert.Equal("created", session.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SessionEndpoints_RespondAndRecordRequests()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory, "Build the thing");

            using (var agentResponse = await PostJsonAsync(
                       client,
                       $"/api/session/{sessionId}/agent",
                       new { agent = "build", model = "fake/model" }))
            {
                Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);
            }

            using (var promptResponse = await PostJsonAsync(
                       client,
                       $"/api/session/{sessionId}/prompt",
                       new { text = "Implement the change" }))
            {
                Assert.Equal(HttpStatusCode.NoContent, promptResponse.StatusCode);
            }

            var session = server.FindSession(sessionId);
            Assert.NotNull(session);
            Assert.Equal("build", session!.Agent);
            Assert.Equal("fake/model", session.Model);
            Assert.Equal("Implement the change", session.Prompt);
            Assert.Equal("prompted", session.Status);

            using (var messageResponse = await client.GetAsync($"/api/session/{sessionId}/message"))
            {
                Assert.Equal(HttpStatusCode.OK, messageResponse.StatusCode);

                using var document = await ReadJsonAsync(messageResponse);
                var messages = document.RootElement;

                Assert.Equal(JsonValueKind.Array, messages.ValueKind);
                Assert.Equal(1, messages.GetArrayLength());
                Assert.Equal(
                    "assistant",
                    messages[0].GetProperty("info").GetProperty("role").GetString());
                Assert.Equal(
                    server.AssistantReply,
                    messages[0].GetProperty("parts")[0].GetProperty("text").GetString());
            }

            using (var statsResponse = await client.GetAsync("/api/experimental/session/stats"))
            {
                Assert.Equal(HttpStatusCode.OK, statsResponse.StatusCode);

                using var document = await ReadJsonAsync(statsResponse);
                var root = document.RootElement;

                Assert.Equal(1, root.GetProperty("sessionCount").GetInt32());
                Assert.Equal(sessionId, root.GetProperty("sessions")[0].GetProperty("id").GetString());
                Assert.True(root.GetProperty("totalTokens").GetInt64() > 0);
            }

            using (var diffResponse = await client.GetAsync($"/api/session/{sessionId}/diff"))
            {
                Assert.Equal(HttpStatusCode.OK, diffResponse.StatusCode);

                using var document = await ReadJsonAsync(diffResponse);
                Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
                Assert.Equal(0, document.RootElement.GetArrayLength());
            }

            using (var interruptResponse = await client.PostAsync(
                       $"/api/session/{sessionId}/interrupt",
                       content: null))
            {
                Assert.Equal(HttpStatusCode.NoContent, interruptResponse.StatusCode);
            }

            Assert.Equal("interrupted", server.FindSession(sessionId)!.Status);

            var recorded = server.Requests;
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == "/api/session" &&
                request.Body is not null &&
                request.Body.Contains("\"directory\"", StringComparison.Ordinal) &&
                request.Body.Contains("Build the thing", StringComparison.Ordinal));
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/agent");
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/prompt" &&
                request.Body is not null && request.Body.Contains("Implement the change"));
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == $"/api/session/{sessionId}/message");
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == "/api/experimental/session/stats");
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == $"/api/session/{sessionId}/diff");
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/interrupt");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SucceedWithEdit_WritesFileIntoSessionDirectory()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.SucceedWithEdit);
        server.EditRelativePath = "verified.marker";
        server.EditContent = "verified\n";
        using var client = server.CreateClient();

        var sessionId = await CreateSessionAsync(client, repo.Path);

        using (var waitResponse = await PostJsonAsync(
                   client,
                   $"/api/experimental/session/{sessionId}/wait",
                   new { }))
        {
            Assert.Equal(HttpStatusCode.OK, waitResponse.StatusCode);

            using var document = await ReadJsonAsync(waitResponse);
            Assert.True(document.RootElement.GetProperty("completed").GetBoolean());
        }

        var marker = Path.Combine(repo.Path, "verified.marker");
        Assert.True(File.Exists(marker));
        Assert.Equal("verified\n", File.ReadAllText(marker));
        Assert.Equal("completed", server.FindSession(sessionId)!.Status);

        var verify = repo.RunVerify();
        Assert.True(verify.Succeeded, verify.ToString());

        var status = repo.RunGit("status", "--porcelain");
        Assert.Contains("?? verified.marker", status.StandardOutput);

        using var diffResponse = await client.GetAsync($"/api/session/{sessionId}/diff");
        Assert.Equal(HttpStatusCode.OK, diffResponse.StatusCode);

        using var diffDocument = await ReadJsonAsync(diffResponse);
        var diff = diffDocument.RootElement;
        Assert.Equal(1, diff.GetArrayLength());
        Assert.Equal("verified.marker", diff[0].GetProperty("file").GetString());
        Assert.Equal(1, diff[0].GetProperty("additions").GetInt32());
        Assert.Equal(0, diff[0].GetProperty("deletions").GetInt32());
        Assert.Contains("+verified", diff[0].GetProperty("patch").GetString());
    }

    [Fact]
    public async Task WrongDirectory_IsDetectable()
    {
        using var repo = new ToyRepoFixture();
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.WrongDirectory);
        using var client = server.CreateClient();

        using var response = await PostJsonAsync(
            client,
            "/api/session",
            new { directory = repo.Path, title = "Wrong directory" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;
        var id = root.GetProperty("id").GetString()!;
        var returnedDirectory = root.GetProperty("directory").GetString();

        Assert.NotEqual(repo.Path, returnedDirectory);

        var session = server.FindSession(id);
        Assert.NotNull(session);
        Assert.Equal(repo.Path, session!.RequestedDirectory);
        Assert.NotEqual(repo.Path, session.Directory);
    }

    [Fact]
    public async Task Hang_WaitHonoursCancellation()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Hang);
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            var stopwatch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await PostJsonAsync(
                    client,
                    $"/api/experimental/session/{sessionId}/wait",
                    new { },
                    cancellation.Token));

            stopwatch.Stop();
            Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));

            // The server must stay healthy after the cancelled wait.
            server.Mode = FakeOpenCodeMode.Succeed;
            using var retry = await PostJsonAsync(
                client,
                $"/api/experimental/session/{sessionId}/wait",
                new { });

            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.Equal("completed", server.FindSession(sessionId)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Fail_IsObservable()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.Fail);
        server.FailureMessage = "scripted boom";
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using (var promptResponse = await PostJsonAsync(
                       client,
                       $"/api/session/{sessionId}/prompt",
                       new { text = "Try to work" }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, promptResponse.StatusCode);
                Assert.Contains(
                    "scripted boom",
                    await promptResponse.Content.ReadAsStringAsync());
            }

            using (var waitResponse = await PostJsonAsync(
                       client,
                       $"/api/experimental/session/{sessionId}/wait",
                       new { }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, waitResponse.StatusCode);
                Assert.Contains(
                    "scripted boom",
                    await waitResponse.Content.ReadAsStringAsync());
            }

            Assert.Equal("failed", server.FindSession(sessionId)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task PermissionAsked_WaitReturnsPermissionRequest()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.PermissionAsked);
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var waitResponse = await PostJsonAsync(
                client,
                $"/api/experimental/session/{sessionId}/wait",
                new { });

            Assert.Equal(HttpStatusCode.OK, waitResponse.StatusCode);

            using var document = await ReadJsonAsync(waitResponse);
            var root = document.RootElement;

            Assert.Equal("waiting_for_permission", root.GetProperty("status").GetString());
            Assert.False(root.GetProperty("completed").GetBoolean());

            var permission = root.GetProperty("permission");
            Assert.Equal(sessionId, permission.GetProperty("sessionID").GetString());
            Assert.False(string.IsNullOrWhiteSpace(permission.GetProperty("id").GetString()));
            Assert.Equal("bash", permission.GetProperty("type").GetString());

            Assert.Equal("waiting_for_permission", server.FindSession(sessionId)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task DisposeAsync_StopsServer()
    {
        var server = await FakeOpenCodeServer.StartAsync();
        var address = server.BaseAddress;

        Assert.True(server.IsRunning);

        await server.DisposeAsync();

        Assert.False(server.IsRunning);

        using var client = new HttpClient
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(2)
        };

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await client.GetAsync("/api/experimental/session/stats"));
    }

    private static async Task<string> CreateSessionAsync(
        HttpClient client,
        string directory,
        string title = "Test session",
        CancellationToken cancellationToken = default)
    {
        using var response = await PostJsonAsync(
            client,
            "/api/session",
            new { directory, title },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = await ReadJsonAsync(response, cancellationToken);
        var id = document.RootElement.GetProperty("id").GetString();

        Assert.False(string.IsNullOrWhiteSpace(id));
        return id!;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client,
        string path,
        object body,
        CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return client.PostAsync(path, content, cancellationToken);
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken = default)
    {
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(json);
    }

    private static string NewTempDirectory() =>
        Path.Combine(Path.GetTempPath(), "agentatrium-fake-" + Guid.NewGuid().ToString("N"));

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
