using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>The tray app's testable core: repo scanning, config persistence, HTTP auth and heartbeat.</summary>
public sealed class WorkerCoreTests
{
    [Fact]
    public void RepoScanner_ReportsTheRootAndDirectChildRepositories()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var child = Path.Combine(directory.Path, "AgentAtrium");
        Directory.CreateDirectory(Path.Combine(child, ".git"));
        Directory.CreateDirectory(Path.Combine(directory.Path, "not-a-repo"));

        var repositories = RepoScanner.Scan(directory.Path);

        Assert.Equal(2, repositories.Count);
        Assert.Contains(repositories, repository => repository.Path == directory.Path);
        Assert.Contains(repositories, repository => repository.Key == "AgentAtrium" && repository.Name == "AgentAtrium");
        Assert.DoesNotContain(repositories, repository => repository.Name == "not-a-repo");
    }

    [Fact]
    public void WorkerConfigStore_RoundTripsTheConfigAndFallsBackOnMalformedJson()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "worker.json");
        var store = new WorkerConfigStore(path);
        var config = new WorkerConfig
        {
            ServerUrl = "https://agent-atrium.example",
            Token = "secret-token",
            RepoRoot = @"D:\dev",
            OpenCodeUrl = "http://127.0.0.1:4096",
            HeartbeatSeconds = 45,
            OpenCodeConcurrency = 12
        };

        store.Save(config);
        var loaded = store.Load();

        Assert.Equal(config.ServerUrl, loaded.ServerUrl);
        Assert.Equal(config.Token, loaded.Token);
        Assert.Equal(config.RepoRoot, loaded.RepoRoot);
        Assert.Equal(config.OpenCodeUrl, loaded.OpenCodeUrl);
        Assert.Equal(45, loaded.HeartbeatSeconds);
        Assert.Equal(12, loaded.OpenCodeConcurrency);

        File.WriteAllText(path, "not-json");
        Assert.False(store.Load().IsConfigured);
    }

    [Fact]
    public void WorkerSettingsSave_KeepsTheStoredSelfUpdateFields()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "worker.json");
        var store = new WorkerConfigStore(path);
        store.Save(new WorkerConfig
        {
            ServerUrl = "https://old.example",
            Token = "old-token",
            RepoRoot = @"D:\dev",
            UpdateInstallDirectory = @"D:\AgentAtrium-worker",
            UpdateSourcePath = @"D:\dev\AgentAtrium",
            UpdateDotnetPath = @"C:\Program Files\dotnet\dotnet.exe",
            UpdateBuildConfiguration = "Release"
        });

        // What "Save & start" in the tray does: the form only edits the connection fields, so the
        // save must merge onto the stored config instead of rebuilding it from the form fields.
        var saved = new WorkerSettingsEdit(
            ServerUrl: "https://new.example",
            Token: "new-token",
            RepoRoot: @"D:\dev",
            OpenCodeUrl: "http://127.0.0.1:4096",
            OpenCodeUsername: "opencode",
            OpenCodePassword: "secret",
            HeartbeatSeconds: 20,
            OpenCodeConcurrency: 6,
            PathMappings: [new WorkerPathMapping("/mnt/user", @"Z:\")])
            .ApplyTo(store.Load());
        store.Save(saved);
        var reloaded = store.Load();

        Assert.Equal("https://new.example", reloaded.ServerUrl);
        Assert.Equal("new-token", reloaded.Token);
        Assert.Equal(20, reloaded.HeartbeatSeconds);
        Assert.Equal(6, reloaded.OpenCodeConcurrency);
        Assert.Equal("/mnt/user", Assert.Single(reloaded.PathMappings).ServerPrefix);

        // The platform-triggered worker update depends on these; a settings save must not drop them.
        Assert.Equal(@"D:\AgentAtrium-worker", reloaded.UpdateInstallDirectory);
        Assert.Equal(@"D:\dev\AgentAtrium", reloaded.UpdateSourcePath);
        Assert.Equal(@"C:\Program Files\dotnet\dotnet.exe", reloaded.UpdateDotnetPath);
        Assert.Equal("Release", reloaded.UpdateBuildConfiguration);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    [InlineData(100, 64)]
    public void WorkerRuntimeOptions_FromConfig_CarriesAndClampsTheOpenCodeLaneWidth(
        int configured,
        int expected)
    {
        var options = WorkerCommandRuntimeOptions.FromConfig(new WorkerConfig
        {
            OpenCodeConcurrency = configured
        });

        Assert.Equal(expected, options.OpenCodeConcurrency);
    }

    [Fact]
    public async Task WorkerApiClient_SendsTheBearerTokenAndParsesTheHeartbeat()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "token-123");
        using var client = new WorkerApiClient(http);
        var request = new WorkerHeartbeatRequest(
            "PC",
            "Windows",
            "0.1.0",
            [new WorkerRepositoryInfo("repo", "repo", "/repo")]);

        var response = await client.HeartbeatAsync(request);

        Assert.Equal("erik-pc", response.Name);
        Assert.Equal("POST", handler.Method);
        Assert.Equal("https://atrium.test/api/worker/heartbeat", handler.Uri);
        Assert.Equal("Bearer token-123", handler.Authorization);
        Assert.Contains("repo", handler.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerApiClient_ThrowsATypedErrorForUnauthorized()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.Unauthorized };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        using var client = new WorkerApiClient(http);

        var exception = await Assert.ThrowsAsync<WorkerApiException>(() =>
            client.HeartbeatAsync(new WorkerHeartbeatRequest(null, null, null, [])));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Contains("token", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkerApiClient_SendsTheAvailableLanesOnTheClaim()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.NoContent };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        using var client = new WorkerApiClient(http);

        var command = await client.NextCommandAsync(
            [WorkerCommandLane.Git, WorkerCommandLane.OpenCodeLive]);

        Assert.Null(command);
        Assert.Equal("POST", handler.Method);
        Assert.Equal("https://atrium.test/api/worker/commands/next", handler.Uri);
        Assert.Contains("\"lanes\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"Git\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"OpenCodeLive\"", handler.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerApiClient_MapsACompletionThatLostItsRowToATerminalOutcome()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.NotFound };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        using var client = new WorkerApiClient(http);

        var result = await client.CompleteCommandAsync(
            Guid.NewGuid(),
            new WorkerCommandResultRequest(true, "null", null));

        Assert.Equal(WorkerCommandCompletionOutcome.NotFound, result.Outcome);
        Assert.Null(result.Status);
        Assert.Equal("POST", handler.Method);
        Assert.Contains("/complete", handler.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerApiClient_MapsAnOversizedCompletionToATypedTerminalOutcome()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.RequestEntityTooLarge };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        using var client = new WorkerApiClient(http);

        var result = await client.CompleteCommandAsync(
            Guid.NewGuid(),
            new WorkerCommandResultRequest(true, "null", null));

        Assert.Equal(WorkerCommandCompletionOutcome.TooLarge, result.Outcome);
        Assert.Null(result.Status);
        Assert.Contains("limit", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkerApiClient_ParsesAnIdempotentCompletionAck()
    {
        var commandId = Guid.CreateVersion7();
        var handler = new RecordingHandler
        {
            ResponseBody = JsonSerializer.Serialize(
                new WorkerCommandCompletionResult(
                    commandId,
                    WorkerCommandCompletionOutcome.AlreadyCompleted,
                    AgentAtrium.Core.Domain.WorkerCommandStatus.Completed,
                    null),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://atrium.test/") };
        using var client = new WorkerApiClient(http);

        var result = await client.CompleteCommandAsync(
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null));

        Assert.Equal(WorkerCommandCompletionOutcome.AlreadyCompleted, result.Outcome);
        Assert.Equal(AgentAtrium.Core.Domain.WorkerCommandStatus.Completed, result.Status);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task WorkerOpenCodeExecutor_MapsTheSharedDirectoryAndRunsASession()
    {
        await using var server = await AgentAtrium.Tests.Fixtures.FakeOpenCodeServer.StartAsync(
            AgentAtrium.Tests.Fixtures.FakeOpenCodeMode.Succeed);
        using var executor = new WorkerOpenCodeExecutor(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = Path.GetTempPath(),
            OpenCodeUrl = server.BaseAddress.ToString().TrimEnd('/'),
            PathMappings =
            [
                new WorkerPathMapping("/server/worktree", @"Z:\mapped")
            ]
        });

        var createdJson = await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/server/worktree","title":"Milo · test"}""");
        var session = JsonSerializer.Deserialize<AgentAtrium.Core.OpenCode.OpenCodeCreatedSession>(
            createdJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(session);
        var fake = Assert.Single(server.Sessions);
        Assert.Contains(@"Z:\mapped", fake.RequestedDirectory);

        // The worker session contract carries the directory OpenCode actually used, in worker-local
        // terms. The server router owns the reverse mapping and the run/review directory guard.
        Assert.Equal(@"Z:\mapped", session.Directory);

        await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeSetAgent,
            JsonSerializer.Serialize(
                new { sessionId = session!.Id, agent = "build", model = (object?)null },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodePrompt,
            JsonSerializer.Serialize(
                new { sessionId = session.Id, text = "Do the task" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeWait,
            JsonSerializer.Serialize(
                new { sessionId = session.Id, deadline = DateTimeOffset.UtcNow.AddMinutes(1) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var after = Assert.Single(server.Sessions);
        Assert.Equal("build", after.Agent);
        Assert.Equal("Do the task", after.Prompt);
    }

    [Fact]
    public async Task WorkerOpenCodeExecutor_ReportsTheActualSessionDirectoryToTheServer()
    {
        await using var server = await AgentAtrium.Tests.Fixtures.FakeOpenCodeServer.StartAsync(
            AgentAtrium.Tests.Fixtures.FakeOpenCodeMode.WrongDirectory);
        using var executor = new WorkerOpenCodeExecutor(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = Path.GetTempPath(),
            OpenCodeUrl = server.BaseAddress.ToString().TrimEnd('/'),
            PathMappings =
            [
                new WorkerPathMapping("/server/worktree", @"Z:\mapped")
            ]
        });

        var createdJson = await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/server/worktree","title":"Milo · wrong directory"}""");
        var session = JsonSerializer.Deserialize<AgentAtrium.Core.OpenCode.OpenCodeCreatedSession>(
            createdJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // The worker must not restore the requested path: the router needs the real directory to
        // detect that OpenCode ignored the mapped checkout.
        Assert.NotNull(session);
        Assert.Equal(@"Z:\mapped-wrong-directory", session.Directory);
    }

    [Fact]
    public void WorkerCommandErrors_PreserveTheTypedWorktreeReason()
    {
        var original = new WorktreeException(
            WorktreeFailureReason.NothingToCommit,
            "Worktree has no changes to commit.");

        var decoded = WorkerCommandErrors.ToWorktreeException(WorkerCommandErrors.Encode(original));

        Assert.Equal(WorktreeFailureReason.NothingToCommit, decoded.Reason);
        Assert.Equal(original.Message, decoded.Message);

        var plain = WorkerCommandErrors.ToWorktreeException("a plain failure");
        Assert.Equal(WorktreeFailureReason.CommandFailed, plain.Reason);
        Assert.Equal("a plain failure", plain.Message);
    }

    [Fact]
    public void WorkerPathMapper_UsesTheLongestPrefixAndLeavesUnmappedPathsAlone()
    {
        var mapper = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", @"Z:\"),
            new WorkerPathMapping("/mnt/user/Development", @"Y:\dev")
        ]);

        Assert.Equal(@"Y:\dev\repos\app", mapper.Map("/mnt/user/Development/repos/app"));
        Assert.Equal(@"Z:\other", mapper.Map("/mnt/user/other"));
        Assert.Equal("/not/mapped", mapper.Map("/not/mapped"));
    }

    [Fact]
    public void WorkerPathMapper_PreservesUnixLocalPrefixesOnEveryHost()
    {
        var mapper = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", "/srv/atrium")
        ]);

        Assert.Equal("/srv/atrium/repos/app", mapper.Map("/mnt/user/repos/app"));
        Assert.Equal("/srv/atrium", mapper.Map("/mnt/user"));
    }

    [Fact]
    public void WorkerPathMapper_MapsAnExactPrefixToAWindowsRootWithoutLosingTheSeparator()
    {
        var drive = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", @"Z:\")
        ]);

        Assert.Equal(@"Z:\", drive.Map("/mnt/user"));
        Assert.Equal(@"Z:\", drive.Map("/mnt/user/"));
        Assert.Equal(@"Z:\repos\app", drive.Map("/mnt/user/repos/app"));

        var bareDrive = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", "Z:")
        ]);

        Assert.Equal(@"Z:\", bareDrive.Map("/mnt/user"));
    }

    [Fact]
    public void WorkerPathMapper_MatchesWindowsLocalPrefixesCaseInsensitivelyAndKeepsUnixOnesCaseSensitive()
    {
        var windows = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", @"Z:\")
        ]);

        Assert.Equal(@"Z:\", windows.Map("/MNT/USER"));
        Assert.Equal(@"Z:\repos\app", windows.Map("/MNT/User/repos/app"));

        var unix = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", "/srv/atrium")
        ]);

        Assert.Equal("/srv/atrium/repos/app", unix.Map("/mnt/user/repos/app"));
        Assert.Equal("/MNT/user/repos/app", unix.Map("/MNT/user/repos/app"));
    }

    [Fact]
    public void WorkerPathMapper_HandlesTrailingSeparatorsAndUncRoots()
    {
        var unix = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user/", "/srv/atrium/")
        ]);

        Assert.Equal("/srv/atrium", unix.Map("/mnt/user"));
        Assert.Equal("/srv/atrium", unix.Map("/mnt/user/"));
        Assert.Equal("/srv/atrium/repos", unix.Map("/mnt/user/repos"));

        var unc = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user/", @"\\server\share\")
        ]);

        Assert.Equal(@"\\server\share\", unc.Map("/mnt/user"));
        Assert.Equal(@"\\server\share\", unc.Map("/mnt/user/"));
        Assert.Equal(@"\\server\share\repos\app", unc.Map("/mnt/user/repos/app"));

        var bareUnc = new WorkerPathMapper(
        [
            new WorkerPathMapping("/mnt/user", @"\\server\share")
        ]);

        Assert.Equal(@"\\server\share", bareUnc.Map("/mnt/user"));
        Assert.Equal(@"\\server\share\repos\app", bareUnc.Map("/mnt/user/repos/app"));
    }

    [Fact]
    public async Task WorkerRuntime_BeatsImmediatelyAndReportsOnline()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var fake = new FakeWorkerApiClient();
        await using var runtime = new WorkerRuntime(_ => fake);
        var statuses = new List<WorkerRuntimeStatus>();
        runtime.StatusChanged += status => statuses.Add(status);

        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });

        await fake.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.Status.IsOnline);
        Assert.Equal("erik-pc", runtime.Status.WorkerName);
        Assert.Single(fake.Requests);

        await runtime.StopAsync();
        Assert.Equal(WorkerRuntimeState.Stopped, runtime.Status.State);
        Assert.Contains(statuses, status => status.State == WorkerRuntimeState.Online);
    }

    [Fact]
    public async Task WorkerRuntime_RejectsIncompleteConfigWithoutStarting()
    {
        await using var runtime = new WorkerRuntime(_ => new FakeWorkerApiClient());

        await runtime.StartAsync(new WorkerConfig());

        Assert.Equal(WorkerRuntimeState.Error, runtime.Status.State);
        Assert.Contains("required", runtime.Status.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string? ResponseBody { get; set; }
        public string? Method { get; private set; }
        public string? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method.Method;
            Uri = request.RequestUri?.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var response = new HttpResponseMessage(StatusCode);
            if (StatusCode == HttpStatusCode.OK)
            {
                response.Content = new StringContent(
                    ResponseBody ?? JsonSerializer.Serialize(new WorkerHeartbeatResponse(
                        Guid.NewGuid(),
                        "erik-pc",
                        DateTimeOffset.UtcNow,
                        WorkerTokens.OnlineSeconds,
                        ["worker"])),
                    Encoding.UTF8,
                    "application/json");
            }

            return response;
        }
    }

    private sealed class FakeWorkerApiClient : IWorkerApiClient
    {
        public TaskCompletionSource FirstHeartbeat { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<WorkerHeartbeatRequest> Requests { get; } = [];

        public Task<WorkerHeartbeatResponse> HeartbeatAsync(
            WorkerHeartbeatRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            FirstHeartbeat.TrySetResult();
            return Task.FromResult(new WorkerHeartbeatResponse(
                Guid.NewGuid(),
                "erik-pc",
                DateTimeOffset.UtcNow,
                WorkerTokens.OnlineSeconds,
                ["worker"]));
        }

        public Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerView(
                Guid.NewGuid(),
                "erik-pc",
                "PC",
                "Windows",
                "0.1.0",
                [],
                ["worker"],
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null));

        public Task<WorkerCommandView?> NextCommandAsync(
            IReadOnlyList<WorkerCommandLane>? availableLanes = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkerCommandView?>(null);

        public Task<WorkerCommandCompletionResult> CompleteCommandAsync(
            Guid commandId,
            WorkerCommandResultRequest result,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.Applied,
                result.Success
                    ? AgentAtrium.Core.Domain.WorkerCommandStatus.Completed
                    : AgentAtrium.Core.Domain.WorkerCommandStatus.Failed,
                result.Success ? null : result.Error));

        public void Dispose()
        {
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentatrium-worker-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }
    }
}
