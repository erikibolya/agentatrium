using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Knowledge;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Knowledge;

public sealed class HttpEmbeddingClientTests
{
    [Fact]
    public async Task Disabled_ReturnsTypedConditionWithoutCallingTheHost()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("network must not be used"));
        var client = CreateClient(handler, enabled: false);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.Disabled, result.Failure!.Kind);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task OpenAiShape_ReturnsVectorsInIndexOrder()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"model":"test-embed","data":[
              {"index":1,"embedding":[0,1]},
              {"index":0,"embedding":[1,0]}
            ]}
            """));
        var client = CreateClient(handler, enabled: true, dimensions: 2);

        var result = await client.EmbedAsync(["first", "second"]);

        Assert.True(result.Succeeded);
        Assert.Collection(
            result.Vectors,
            vector => Assert.Equal([1f, 0f], vector),
            vector => Assert.Equal([0f, 1f], vector));
        Assert.Equal("Bearer test-key", handler.LastAuthorization);
    }

    [Fact]
    public async Task UnreachableHost_ReturnsTypedCondition()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("host down"));
        var client = CreateClient(handler);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.Unreachable, result.Failure!.Kind);
    }

    [Fact]
    public async Task Timeout_ReturnsTypedCondition()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return Json(HttpStatusCode.OK, """{"data":[{"embedding":[1,0]}]}""");
        });
        var client = CreateClient(handler, dimensions: 2);
        client.HttpClient.Timeout = TimeSpan.FromMilliseconds(100);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.Timeout, result.Failure!.Kind);
    }

    [Fact]
    public async Task DimensionMismatch_ReturnsTypedCondition()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.OK,
            """{"model":"test-embed","data":[{"embedding":[1,0,0]}]}"""));
        var client = CreateClient(handler, dimensions: 2);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.DimensionMismatch, result.Failure!.Kind);
    }

    [Fact]
    public async Task ModelMismatch_ReturnsTypedCondition()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.OK,
            """{"model":"another-model","data":[{"embedding":[1,0]}]}"""));
        var client = CreateClient(handler, dimensions: 2);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.ModelMismatch, result.Failure!.Kind);
    }

    [Fact]
    public async Task ServerError_ReturnsTypedProviderCondition()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            ReasonPhrase = "down"
        });
        var client = CreateClient(handler);

        var result = await client.EmbedAsync(["hello"]);

        Assert.False(result.Succeeded);
        Assert.Equal(EmbeddingFailureKind.ProviderError, result.Failure!.Kind);
    }

    private static TestClient CreateClient(
        StubHandler handler,
        bool enabled = true,
        int dimensions = 2)
    {
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://knowledge-embedding.test/v1")
        };
        var options = Options.Create(new KnowledgeEmbeddingOptions
        {
            Enabled = enabled,
            BaseUrl = "http://knowledge-embedding.test/v1",
            Endpoint = "/embeddings",
            Model = "test-embed",
            Dimensions = dimensions,
            ApiKey = "test-key",
            TimeoutSeconds = 5
        });
        return new TestClient(
            new HttpEmbeddingClient(http, options, NullLogger<HttpEmbeddingClient>.Instance),
            http);
    }

    private sealed record TestClient(HttpEmbeddingClient Client, HttpClient HttpClient)
    {
        public int Dimensions => Client.Dimensions;
        public Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts) =>
            Client.EmbedAsync(texts);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = JsonContent.Create(System.Text.Json.JsonDocument.Parse(json).RootElement)
        };

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respondAsync =
            (request, _) => Task.FromResult(respond(request));

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respondAsync)
            : this(request => respondAsync(request, CancellationToken.None).GetAwaiter().GetResult())
        {
            _respondAsync = respondAsync;
        }

        public int Calls { get; private set; }
        public string? LastAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastAuthorization = request.Headers.Authorization?.ToString();
            return await _respondAsync(request, cancellationToken);
        }
    }
}
