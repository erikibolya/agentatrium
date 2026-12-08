using System.Net;
using System.Net.Sockets;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.OpenCode;

public sealed class OpenCodeClientTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Health_UsesApiInfoAsThePrimarySurface()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var health = await observer.GetHealthAsync(timeout.Token);

        Assert.True(health.IsOnline);
        Assert.Equal("fake-2.1.4", health.Version);
        Assert.Contains(
            server.Requests,
            request => request.Method == "GET" && request.Path == "/api/info");
        Assert.DoesNotContain(
            server.Requests,
            request => request.Method == "GET" && request.Path == "/global/health");
    }

    [Fact]
    public async Task Health_FallsBackToLegacyGlobalHealth_WhenInfoIsUnavailable()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.InfoEndpointAvailable = false;
        server.HealthEndpointAvailable = true;
        using var client = server.CreateClient();
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var health = await observer.GetHealthAsync(timeout.Token);

        Assert.True(health.IsOnline);
        Assert.Equal("fake-2.1.4", health.Version);
        Assert.Contains(
            server.Requests,
            request => request.Method == "GET" && request.Path == "/api/info");
        Assert.Contains(
            server.Requests,
            request => request.Method == "GET" && request.Path == "/global/health");
    }

    [Fact]
    public async Task Health_ReturnsOffline_WhenInfoCannotBeReached()
    {
        var address = UnusedLoopbackAddress();
        using var client = new HttpClient
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(5)
        };
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);

        var health = await observer.GetHealthAsync(timeout.Token);

        Assert.False(health.IsOnline);
        Assert.NotNull(health.Message);
    }

    [Fact]
    public async Task ActiveSessions_ParsesThePublishedRunningMap()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var client = server.CreateClient();
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        var api = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            Assert.Empty(await observer.GetActiveSessionsAsync(timeout.Token));

            var created = await api.CreateSessionAsync(directory, "Live session", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);

            var active = await observer.GetActiveSessionsAsync(timeout.Token);

            var session = Assert.Single(active);
            Assert.Equal(created.Id, session.Id);
            Assert.Equal("running", session.Status);
            Assert.Null(session.Title);
            Assert.Null(session.Directory);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task HealthAndActiveSessions_PreserveABaseAddressPath()
    {
        await using var server = await FakeOpenCodeServer.StartAsync(basePath: "/prefix");
        using var client = new HttpClient
        {
            BaseAddress = new Uri(server.BaseAddress, "prefix/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        var api = new OpenCodeRunApi(client, NullLogger<OpenCodeRunApi>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var directory = NewTempDirectory();

        try
        {
            var health = await observer.GetHealthAsync(timeout.Token);
            Assert.True(health.IsOnline);

            var created = await api.CreateSessionAsync(directory, "Prefixed", cancellationToken: timeout.Token);
            await api.PromptAsync(created.Id, "Work", timeout.Token);

            var active = Assert.Single(await observer.GetActiveSessionsAsync(timeout.Token));
            Assert.Equal(created.Id, active.Id);
            Assert.Equal("running", active.Status);

            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" && request.Path == "/prefix/api/info");
            Assert.Contains(
                server.Requests,
                request => request.Method == "GET" && request.Path == "/prefix/api/session/active");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task ActiveSessions_ReturnsEmpty_WhenTheServerIsOffline()
    {
        var address = UnusedLoopbackAddress();
        using var client = new HttpClient
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(5)
        };
        var observer = new OpenCodeClient(client, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TestTimeout);

        Assert.Empty(await observer.GetActiveSessionsAsync(timeout.Token));
    }

    private static string NewTempDirectory() =>
        Path.Combine(Path.GetTempPath(), "agentatrium-client-" + Guid.NewGuid().ToString("N"));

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
