using System.Net;
using System.Text;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Tests.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.OpenCode;

public sealed class OpenCodeBasicAuthTests
{
    private const string Username = "opencode";
    private const string Password = "preview-secret";

    private static string ExpectedHeader =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));

    [Fact]
    public async Task Configure_SendsTheBasicAuthorizationHeaderOnARealRequest()
    {
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var options = new OpenCodeOptions
        {
            BaseUrl = "http://opencode:4096",
            Username = Username,
            Password = Password,
            TimeoutSeconds = 7
        };

        OpenCodeHttpClientConfiguration.Configure(options, client, TimeSpan.FromSeconds(7));

        using var response = await client.GetAsync("/api/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ExpectedHeader, handler.Authorization);
        Assert.Equal(new Uri("http://opencode:4096/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(7), client.Timeout);
    }

    [Fact]
    public async Task Configure_OmitsTheAuthorizationHeaderWhenThePasswordIsEmpty()
    {
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var options = new OpenCodeOptions { BaseUrl = "http://127.0.0.1:4096" };

        OpenCodeHttpClientConfiguration.Configure(options, client, Timeout.InfiniteTimeSpan);

        using var response = await client.GetAsync("/api/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(handler.Authorization);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public void CreateAuthorizationHeader_UsesTheDefaultUsernameWhenItIsBlank()
    {
        var header = OpenCodeHttpClientConfiguration.CreateAuthorizationHeader(new OpenCodeOptions
        {
            Username = string.Empty,
            Password = Password
        });

        Assert.NotNull(header);
        Assert.Equal(
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{OpenCodeOptions.DefaultUsername}:{Password}")),
            header.ToString());
    }

    [Fact]
    public void Options_BindFromConfiguration()
    {
        using var provider = BuildProvider("http://opencode:4096/", Password);
        var options = provider.GetRequiredService<IOptions<OpenCodeOptions>>().Value;

        Assert.Equal("opencode:4096", new Uri(options.BaseUrl).Authority);
        Assert.Equal(Username, options.Username);
        Assert.Equal(Password, options.Password);
    }

    [Fact]
    public void Options_DoNotRevealThePasswordInToString()
    {
        var options = new OpenCodeOptions
        {
            Username = Username,
            Password = Password
        };

        var text = options.ToString();

        Assert.DoesNotContain(Password, text);
        Assert.Contains("Password = ***", text);
    }

    [Fact]
    public void Options_ShowAnEmptyPasswordWithoutAValue()
    {
        var text = new OpenCodeOptions().ToString();

        Assert.Contains("Password = <empty>", text);
    }

    [Fact]
    public void AllThreeHttpClientsUseTheSharedBasicAuthConfiguration()
    {
        using var provider = BuildProvider("http://opencode:4096/", Password);
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        foreach (var name in new[]
                 {
                     typeof(IOpenCodeClient).Name,
                     DependencyInjection.EventStreamHttpClientName,
                     DependencyInjection.RunApiHttpClientName
                 })
        {
            using var client = factory.CreateClient(name);

            Assert.Equal(ExpectedHeader, client.DefaultRequestHeaders.Authorization?.ToString());
            Assert.Equal(new Uri("http://opencode:4096/"), client.BaseAddress);
        }
    }

    [Fact]
    public void AllThreeHttpClientsStayUnauthenticatedWithoutAPassword()
    {
        using var provider = BuildProvider("http://opencode:4096/", password: string.Empty);
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        foreach (var name in new[]
                 {
                     typeof(IOpenCodeClient).Name,
                     DependencyInjection.EventStreamHttpClientName,
                     DependencyInjection.RunApiHttpClientName
                 })
        {
            using var client = factory.CreateClient(name);

            Assert.Null(client.DefaultRequestHeaders.Authorization);
        }
    }

    [Fact]
    public async Task HealthAndRunApiClientsAuthenticateAgainstAServerThatRequiresBasicAuth()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.RequireBasicAuth(Username, Password);
        using var provider = BuildProvider(server.BaseAddress.ToString(), Password);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var health = await provider.GetRequiredService<IOpenCodeClient>().GetHealthAsync(timeout.Token);
        Assert.True(health.IsOnline);

        var api = provider.GetRequiredService<IOpenCodeRunApi>();
        var created = await api.CreateSessionAsync(Path.GetTempPath(), "Auth session", cancellationToken: timeout.Token);
        await api.PromptAsync(created.Id, "Work", timeout.Token);

        Assert.NotEmpty(server.Requests);
        Assert.All(server.Requests, request => Assert.Equal(ExpectedHeader, request.Authorization));
    }

    [Theory]
    [InlineData("wrong-secret")]
    [InlineData("")]
    public async Task Health_IsOffline_WhenBasicAuthIsRejected(string password)
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.RequireBasicAuth(Username, Password);
        using var provider = BuildProvider(server.BaseAddress.ToString(), password);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var health = await provider.GetRequiredService<IOpenCodeClient>().GetHealthAsync(timeout.Token);

        Assert.False(health.IsOnline);
        Assert.Contains("401", health.Message);
    }

    [Theory]
    [InlineData("wrong-secret")]
    [InlineData("")]
    public async Task RunApi_FailsWithUnauthorized_WhenBasicAuthIsRejected(string password)
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        server.RequireBasicAuth(Username, Password);
        using var provider = BuildProvider(server.BaseAddress.ToString(), password);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var api = provider.GetRequiredService<IOpenCodeRunApi>();

        var error = await Assert.ThrowsAsync<OpenCodeProtocolException>(
            () => api.CreateSessionAsync(Path.GetTempPath(), "Rejected auth", cancellationToken: timeout.Token));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("HTTP 401", error.Message);
    }

    [Fact]
    public async Task EventStreamClientAuthenticatesAgainstAServerThatRequiresBasicAuth()
    {
        var received = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var authorization = context.Request.Headers.Authorization;
            received.TrySetResult(authorization);

            if (!string.Equals(authorization, ExpectedHeader, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: auth-ok\n\n");
            await context.Response.Body.FlushAsync();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // The client stops reading after the assertion.
            }
        });

        using var provider = BuildProvider(server.BaseAddress.ToString(), Password);
        var stream = provider.GetRequiredService<IOpenCodeEventStream>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (var item in stream.ReadAsync(timeout.Token))
        {
            Assert.Equal("auth-ok", item.PayloadJson);
            break;
        }

        Assert.Equal(ExpectedHeader, await received.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static ServiceProvider BuildProvider(string baseUrl, string password)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["OpenCode:BaseUrl"] = baseUrl,
                ["OpenCode:Username"] = Username,
                ["OpenCode:Password"] = password
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
