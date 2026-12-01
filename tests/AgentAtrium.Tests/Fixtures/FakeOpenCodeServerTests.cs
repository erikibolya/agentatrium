using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;

namespace AgentAtrium.Tests.Fixtures;

public sealed class FakeOpenCodeServerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CreateSession_ReturnsRequestedDirectoryInDataEnvelope()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            using var response = await PostJsonAsync(
                client,
                "/api/session",
                new { location = new { directory }, title = "Build the thing" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            var data = document.RootElement.GetProperty("data");
            var id = data.GetProperty("id").GetString();

            Assert.False(string.IsNullOrWhiteSpace(id));
            Assert.Equal(directory, data.GetProperty("location").GetProperty("directory").GetString());
            Assert.Equal("Build the thing", data.GetProperty("title").GetString());
            Assert.Equal("proj_fake", data.GetProperty("projectID").GetString());
            Assert.True(data.GetProperty("cost").GetDecimal() > 0);
            Assert.True(data.GetProperty("tokens").GetProperty("input").GetInt64() > 0);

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
    public async Task CreateSession_RejectsTopLevelDirectoryOnly()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();

        using var response = await PostJsonAsync(
            client,
            "/api/session",
            new { directory = "/tmp/not-a-location", title = "Wrong shape" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var document = await ReadJsonAsync(response);
        Assert.Equal("InvalidRequestError", document.RootElement.GetProperty("_tag").GetString());
        Assert.Equal("location.directory", document.RootElement.GetProperty("field").GetString());
        Assert.Empty(server.Sessions);
    }

    [Fact]
    public async Task CreateSession_RejectsUnknownProperty()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            using var response = await PostJsonAsync(
                client,
                "/api/session",
                new
                {
                    location = new { directory },
                    title = "Unknown field",
                    unexpected = true
                });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            Assert.Equal("unexpected", document.RootElement.GetProperty("field").GetString());
            Assert.Empty(server.Sessions);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SessionEndpoints_UsePublishedShapesAndRecordRequests()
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
                       new { agent = "build" }))
            {
                Assert.Equal(HttpStatusCode.NoContent, agentResponse.StatusCode);
            }

            using (var modelResponse = await PostJsonAsync(
                       client,
                       $"/api/session/{sessionId}/model",
                       new { model = new { id = "fake-model", providerID = "fake-provider", variant = "fast" } }))
            {
                Assert.Equal(HttpStatusCode.NoContent, modelResponse.StatusCode);
            }

            using (var promptResponse = await PostJsonAsync(
                       client,
                       $"/api/session/{sessionId}/prompt",
                       new { text = "Implement the change" }))
            {
                Assert.Equal(HttpStatusCode.OK, promptResponse.StatusCode);

                using var promptDocument = await ReadJsonAsync(promptResponse);
                var user = promptDocument.RootElement.GetProperty("data");
                Assert.Equal("user", user.GetProperty("type").GetString());
                Assert.Equal("Implement the change", user.GetProperty("payload").GetProperty("text").GetString());
            }

            var session = server.FindSession(sessionId);
            Assert.NotNull(session);
            Assert.Equal("build", session!.Agent);
            Assert.NotNull(session.Model);
            Assert.Equal("fake-model", session.Model!.Id);
            Assert.Equal("fake-provider", session.Model.ProviderId);
            Assert.Equal("fast", session.Model.Variant);
            Assert.Equal("Implement the change", session.Prompt);
            Assert.Equal("running", session.Status);

            using (var waitResponse = await PostJsonAsync(
                       client,
                       $"/api/experimental/session/{sessionId}/wait",
                       new { }))
            {
                Assert.Equal(HttpStatusCode.NoContent, waitResponse.StatusCode);
                Assert.Equal(0, waitResponse.Content.Headers.ContentLength ?? 0);
            }

            using (var messageResponse = await client.GetAsync($"/api/session/{sessionId}/message"))
            {
                Assert.Equal(HttpStatusCode.OK, messageResponse.StatusCode);

                using var document = await ReadJsonAsync(messageResponse);
                var root = document.RootElement;
                var messages = root.GetProperty("data");

                Assert.Equal(JsonValueKind.Array, messages.ValueKind);
                Assert.Equal(3, messages.GetArrayLength());
                Assert.Equal("user", messages[0].GetProperty("type").GetString());
                Assert.Equal("Implement the change", messages[0].GetProperty("text").GetString());
                Assert.Equal("assistant", messages[1].GetProperty("type").GetString());
                Assert.Equal(
                    server.AssistantReply,
                    messages[1].GetProperty("content")[1].GetProperty("text").GetString());
                Assert.Equal("idle", messages[2].GetProperty("type").GetString());
                Assert.Equal("succeeded", messages[2].GetProperty("outcome").GetString());
                Assert.True(root.GetProperty("cursor").TryGetProperty("next", out _));
            }

            using (var statsResponse = await client.GetAsync("/api/experimental/session/stats"))
            {
                Assert.Equal(HttpStatusCode.OK, statsResponse.StatusCode);

                using var document = await ReadJsonAsync(statsResponse);
                var data = document.RootElement.GetProperty("data");

                Assert.Equal(1, data.GetProperty("sessions").GetInt32());
                Assert.True(data.GetProperty("cost").GetDecimal() > 0);
                Assert.True(data.GetProperty("tokens").GetProperty("input").GetInt64() > 0);
                Assert.Equal("summary", data.GetProperty("tools").GetProperty("mode").GetString());
            }

            using (var sessionResponse = await client.GetAsync($"/api/session/{sessionId}"))
            {
                Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);

                using var document = await ReadJsonAsync(sessionResponse);
                var data = document.RootElement.GetProperty("data");
                Assert.Equal(sessionId, data.GetProperty("id").GetString());
                Assert.Equal(directory, data.GetProperty("location").GetProperty("directory").GetString());
                Assert.Equal("succeeded", data.GetProperty("outcome").GetString());
                Assert.True(data.GetProperty("cost").GetDecimal() > 0);
                Assert.True(data.GetProperty("tokens").GetProperty("output").GetInt64() > 0);
            }

            using (var diffResponse = await client.GetAsync($"/api/session/{sessionId}/diff"))
            {
                Assert.Equal(HttpStatusCode.OK, diffResponse.StatusCode);

                using var document = await ReadJsonAsync(diffResponse);
                Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("data").ValueKind);
                Assert.Equal(0, document.RootElement.GetProperty("data").GetArrayLength());
            }

            using (var interruptResponse = await client.PostAsync(
                       $"/api/session/{sessionId}/interrupt",
                       content: null))
            {
                Assert.Equal(HttpStatusCode.OK, interruptResponse.StatusCode);

                using var document = await ReadJsonAsync(interruptResponse);
                Assert.False(document.RootElement.GetProperty("interrupted").GetBoolean());
            }

            Assert.Equal("completed", server.FindSession(sessionId)!.Status);

            var recorded = server.Requests;
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == "/api/session" &&
                request.Body is not null &&
                request.Body.Contains("\"location\"", StringComparison.Ordinal) &&
                request.Body.Contains("\"directory\"", StringComparison.Ordinal) &&
                request.Body.Contains("Build the thing", StringComparison.Ordinal));
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/agent" &&
                request.Body is not null && request.Body.Contains("\"agent\"", StringComparison.Ordinal));
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/model" &&
                request.Body is not null && request.Body.Contains("providerID", StringComparison.Ordinal));
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/session/{sessionId}/prompt" &&
                request.Body is not null && request.Body.Contains("Implement the change"));
            Assert.Contains(recorded, request =>
                request.Method == "POST" && request.Path == $"/api/experimental/session/{sessionId}/wait");
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == $"/api/session/{sessionId}/message");
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == "/api/experimental/session/stats");
            Assert.Contains(recorded, request =>
                request.Method == "GET" && request.Path == $"/api/session/{sessionId}");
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
    public async Task Agent_RejectsModelInAgentBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var response = await PostJsonAsync(
                client,
                $"/api/session/{sessionId}/agent",
                new { agent = "build", model = "fake/model" });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            Assert.Equal("model", document.RootElement.GetProperty("field").GetString());
            Assert.Null(server.FindSession(sessionId)!.Agent);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_RejectsNonPublishedBody()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var response = await PostJsonAsync(
                client,
                $"/api/session/{sessionId}/prompt",
                new { prompt = "not the published field" });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(server.FindSession(sessionId)!.Prompt);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Interrupt_ReturnsTrueWhileRunningAndFalseWhenIdle()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);
            await PromptAsync(client, sessionId, "Work");

            using (var first = await client.PostAsync($"/api/session/{sessionId}/interrupt", content: null))
            {
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);

                using var document = await ReadJsonAsync(first);
                Assert.True(document.RootElement.GetProperty("interrupted").GetBoolean());
            }

            Assert.Equal("interrupted", server.FindSession(sessionId)!.Status);

            using (var second = await client.PostAsync($"/api/session/{sessionId}/interrupt", content: null))
            {
                Assert.Equal(HttpStatusCode.OK, second.StatusCode);

                using var document = await ReadJsonAsync(second);
                Assert.False(document.RootElement.GetProperty("interrupted").GetBoolean());
            }
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Model_RejectsUnknownProperty()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var response = await PostJsonAsync(
                client,
                $"/api/session/{sessionId}/model",
                new
                {
                    model = new { id = "fake-model", providerID = "fake-provider" },
                    unexpected = true
                });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            Assert.Equal("unexpected", document.RootElement.GetProperty("field").GetString());
            Assert.Null(server.FindSession(sessionId)!.Model);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Prompt_RejectsUnknownProperty()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using var response = await PostJsonAsync(
                client,
                $"/api/session/{sessionId}/prompt",
                new { text = "Work", unexpected = true });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            Assert.Equal("unexpected", document.RootElement.GetProperty("field").GetString());
            Assert.Null(server.FindSession(sessionId)!.Prompt);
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
            Assert.Equal(HttpStatusCode.NoContent, waitResponse.StatusCode);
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
        var diff = diffDocument.RootElement.GetProperty("data");
        Assert.Equal(1, diff.GetArrayLength());
        Assert.Equal("verified.marker", diff[0].GetProperty("file").GetString());
        Assert.Equal(1, diff[0].GetProperty("additions").GetInt32());
        Assert.Equal(0, diff[0].GetProperty("deletions").GetInt32());
        Assert.Equal("added", diff[0].GetProperty("status").GetString());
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
            new { location = new { directory = repo.Path }, title = "Wrong directory" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = await ReadJsonAsync(response);
        var data = document.RootElement.GetProperty("data");
        var id = data.GetProperty("id").GetString()!;
        var returnedDirectory = data.GetProperty("location").GetProperty("directory").GetString();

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

            Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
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
                Assert.Equal(HttpStatusCode.BadGateway, promptResponse.StatusCode);

                using var document = await ReadJsonAsync(promptResponse);
                Assert.Equal("SkillLoadError", document.RootElement.GetProperty("_tag").GetString());
                Assert.Contains(
                    "scripted boom",
                    document.RootElement.GetProperty("message").GetString());
            }

            using (var waitResponse = await PostJsonAsync(
                       client,
                       $"/api/experimental/session/{sessionId}/wait",
                       new { }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, waitResponse.StatusCode);

                using var document = await ReadJsonAsync(waitResponse);
                Assert.Equal("ServiceUnavailableError", document.RootElement.GetProperty("_tag").GetString());
            }

            Assert.Equal("failed", server.FindSession(sessionId)!.Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task PermissionAsked_WaitReturnsNoContentAndPermissionEndpoint()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(FakeOpenCodeMode.PermissionAsked);
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);

            using (var waitResponse = await PostJsonAsync(
                       client,
                       $"/api/experimental/session/{sessionId}/wait",
                       new { }))
            {
                Assert.Equal(HttpStatusCode.NoContent, waitResponse.StatusCode);
            }

            Assert.Equal("waiting_for_permission", server.FindSession(sessionId)!.Status);

            using var permissionResponse = await client.GetAsync(
                $"/api/session/{sessionId}/permission");
            Assert.Equal(HttpStatusCode.OK, permissionResponse.StatusCode);

            using var document = await ReadJsonAsync(permissionResponse);
            var permissions = document.RootElement.GetProperty("data");
            Assert.Equal(1, permissions.GetArrayLength());
            Assert.Equal(sessionId, permissions[0].GetProperty("sessionID").GetString());
            Assert.Equal("bash", permissions[0].GetProperty("action").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_HonourOrderLimitAndCursor()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.MessagePageSize = 1;
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);
            await PromptAsync(client, sessionId, "First");
            await PostJsonAsync(client, $"/api/experimental/session/{sessionId}/wait", new { });

            using (var first = await client.GetAsync(
                       $"/api/session/{sessionId}/message?order=asc&limit=1"))
            {
                using var document = await ReadJsonAsync(first);
                Assert.Equal(1, document.RootElement.GetProperty("data").GetArrayLength());
                Assert.Equal("1", document.RootElement.GetProperty("cursor").GetProperty("next").GetString());
            }

            using (var second = await client.GetAsync(
                       $"/api/session/{sessionId}/message?limit=1&cursor=1"))
            {
                using var document = await ReadJsonAsync(second);
                Assert.Equal(1, document.RootElement.GetProperty("data").GetArrayLength());
                Assert.Equal("2", document.RootElement.GetProperty("cursor").GetProperty("next").GetString());
            }

            using (var last = await client.GetAsync(
                       $"/api/session/{sessionId}/message?limit=1&cursor=2"))
            {
                using var document = await ReadJsonAsync(last);
                Assert.Equal(1, document.RootElement.GetProperty("data").GetArrayLength());
                Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("cursor").GetProperty("next").ValueKind);
            }
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Messages_RejectOrderCombinedWithCursor()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.MessagePageSize = 1;
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);
            await PromptAsync(client, sessionId, "First");

            using var response = await client.GetAsync(
                $"/api/session/{sessionId}/message?order=asc&limit=1&cursor=1");

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            Assert.Equal("InvalidRequestError", document.RootElement.GetProperty("_tag").GetString());
            Assert.Equal("order", document.RootElement.GetProperty("field").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Health_UsesApiInfoAndGlobalHealthIsNotPublished()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();

        using (var info = await client.GetAsync("/api/info"))
        {
            Assert.Equal(HttpStatusCode.OK, info.StatusCode);

            using var document = await ReadJsonAsync(info);
            Assert.Equal("fake-2.1.4", document.RootElement.GetProperty("version").GetString());
        }

        using (var legacy = await client.GetAsync("/global/health"))
        {
            Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        }
    }

    [Fact]
    public async Task ActiveSessions_UsePublishedMapShape()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var directory = NewTempDirectory();

        try
        {
            var sessionId = await CreateSessionAsync(client, directory);
            await PromptAsync(client, sessionId, "Work");

            using var response = await client.GetAsync("/api/session/active");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var document = await ReadJsonAsync(response);
            var data = document.RootElement.GetProperty("data");
            Assert.Equal(JsonValueKind.Object, data.ValueKind);
            Assert.Equal("running", data.GetProperty(sessionId).GetProperty("type").GetString());

            server.Mode = FakeOpenCodeMode.PermissionAsked;
            using (var wait = await PostJsonAsync(
                       client,
                       $"/api/experimental/session/{sessionId}/wait",
                       new { }))
            {
                Assert.Equal(HttpStatusCode.NoContent, wait.StatusCode);
            }

            using var waitingResponse = await client.GetAsync("/api/session/active");
            using var waitingDocument = await ReadJsonAsync(waitingResponse);
            Assert.False(waitingDocument.RootElement
                .GetProperty("data")
                .TryGetProperty(sessionId, out _));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Server_SupportsABasePathPrefix()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(basePath: "/prefix");
        using var client = new HttpClient
        {
            BaseAddress = new Uri(server.BaseAddress, "prefix/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        var directory = NewTempDirectory();

        try
        {
            using var response = await PostJsonAsync(
                client,
                "api/session",
                new { location = new { directory }, title = "Prefix" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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
            new { location = new { directory }, title },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = await ReadJsonAsync(response, cancellationToken);
        var id = document.RootElement.GetProperty("data").GetProperty("id").GetString();

        Assert.False(string.IsNullOrWhiteSpace(id));
        return id!;
    }

    private static async Task PromptAsync(
        HttpClient client,
        string sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        using var response = await PostJsonAsync(
            client,
            $"/api/session/{sessionId}/prompt",
            new { text },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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
