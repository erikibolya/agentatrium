using System.Net;
using System.Text;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The OpenCode adapter's transcript extension. These tests use a stub HTTP handler so the wire
/// shape, normalization and error mapping are exercised without a live OpenCode server.
/// </summary>
public sealed class DeskTranscriptClientTests
{
    [Fact]
    public async Task Transcript_NormalizesReasoningToolMessagesAndImages()
    {
        const string json = """
        {
          "data": [
            {
              "id": "msg_user",
              "type": "user",
              "time": { "created": 1000 },
              "text": "Please build the desk."
            },
            {
              "id": "msg_assistant",
              "type": "assistant",
              "time": { "created": 2000 },
              "content": [
                { "type": "reasoning", "text": "I should inspect the tests." },
                {
                  "type": "tool",
                  "tool": "bash",
                  "state": {
                    "status": "completed",
                    "input": { "command": "dotnet test AgentAtrium.slnx" },
                    "output": "passed"
                  }
                },
                { "type": "text", "text": "Implemented the desk transcript." },
                {
                  "type": "image",
                  "mimeType": "image/png",
                  "url": "https://example.test/generated-desk.png"
                },
                { "type": "image", "mimeType": "image/png" }
              ]
            },
            {
              "id": "msg_idle",
              "type": "idle",
              "time": { "created": 3000 },
              "outcome": "succeeded"
            }
          ],
          "cursor": { "next": null }
        }
        """;

        using var harness = CreateClient(json);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var transcript = await harness.Client.GetSessionTranscriptAsync("ses_desk", maxMessages: 25, timeout.Token);

        Assert.Equal("ses_desk", transcript.SessionId);
        Assert.False(transcript.IsTruncated);
        Assert.Equal(3, transcript.Messages.Count);
        Assert.Equal(OpenCodeTranscriptRole.User, transcript.Messages[0].Role);
        Assert.Equal("Please build the desk.", transcript.Messages[0].Parts.Single(part => part.Kind == OpenCodeTranscriptPartKind.Text).Text);

        var assistant = transcript.Messages[1];
        Assert.Equal(OpenCodeTranscriptRole.Assistant, assistant.Role);
        Assert.Equal(
            [
                OpenCodeTranscriptPartKind.Reasoning,
                OpenCodeTranscriptPartKind.Tool,
                OpenCodeTranscriptPartKind.Text,
                OpenCodeTranscriptPartKind.Image,
                OpenCodeTranscriptPartKind.Image
            ],
            assistant.Parts.Select(part => part.Kind).ToArray());

        var reasoning = assistant.Parts[0];
        Assert.Equal("I should inspect the tests.", reasoning.Text);

        var tool = assistant.Parts[1];
        Assert.Equal("bash", tool.Name);
        Assert.Equal("completed", tool.Status);
        Assert.Contains("dotnet test AgentAtrium.slnx", tool.Text);
        Assert.Contains("passed", tool.Text);

        var image = assistant.Parts[3];
        Assert.True(image.IsAvailable);
        Assert.Equal("https://example.test/generated-desk.png", image.Url);

        var unavailable = assistant.Parts[4];
        Assert.False(unavailable.IsAvailable);
        Assert.Contains("no URL or path", unavailable.Text);

        Assert.Equal(OpenCodeTranscriptRole.System, transcript.Messages[2].Role);
        Assert.Equal("succeeded", transcript.Messages[2].Outcome);

        Assert.Contains(
            "order=desc&limit=25",
            Assert.Single(harness.Handler.Requests).RequestUri!.Query,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transcript_CapsTheNewestMessagesAndReportsTruncation()
    {
        var messages = Enumerable.Range(0, 80)
            .Select(index => $$"""
              {
                "id": "msg_{{index:D3}}",
                "type": "user",
                "time": { "created": {{index + 1}} },
                "text": "message {{index}}"
              }
              """);

        var json = $$"""{"data":[{{string.Join(',', messages)}}]}""";

        using var harness = CreateClient(json);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var transcript = await harness.Client.GetSessionTranscriptAsync("ses_cap", maxMessages: 5, timeout.Token);

        Assert.True(transcript.IsTruncated);
        Assert.Equal(5, transcript.Messages.Count);
        Assert.Equal("message 75", transcript.Messages[0].Parts[0].Text);
        Assert.Equal("message 79", transcript.Messages[^1].Parts[0].Text);
    }

    [Fact]
    public async Task Transcript_ReadsPartsShapeAndKeepsARealImagePath()
    {
        const string json = """
        {
          "data": [
            {
              "id": "msg_parts",
              "type": "assistant",
              "time": { "created": 10 },
              "parts": [
                { "type": "thinking", "text": "Planning the desk." },
                { "type": "file", "mime": "image/webp", "path": "/tmp/generated/desk.webp" }
              ]
            }
          ]
        }
        """;

        using var harness = CreateClient(json);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var message = Assert.Single((await harness.Client.GetSessionTranscriptAsync("ses_parts", cancellationToken: timeout.Token)).Messages);

        Assert.Equal(OpenCodeTranscriptPartKind.Reasoning, message.Parts[0].Kind);
        Assert.Equal("Planning the desk.", message.Parts[0].Text);

        var image = message.Parts[1];
        Assert.Equal(OpenCodeTranscriptPartKind.Image, image.Kind);
        Assert.True(image.IsAvailable);
        Assert.Null(image.Url);
        Assert.Equal("/tmp/generated/desk.webp", image.Path);
    }

    [Fact]
    public async Task Transcript_UnknownSessionIsAnExplicitNoSessionFailure()
    {
        using var harness = CreateClient("""{"_tag":"SessionNotFoundError"}""", HttpStatusCode.NotFound);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsAsync<OpenCodeSessionNotFoundException>(
            () => harness.Client.GetSessionTranscriptAsync("ses_missing", cancellationToken: timeout.Token));

        Assert.Equal("ses_missing", error.SessionId);
    }

    [Fact]
    public async Task Transcript_ServerErrorIsUnavailableAndMalformedJsonIsAProtocolError()
    {
        using var unavailable = CreateClient("""{"_tag":"ServiceUnavailableError"}""", HttpStatusCode.ServiceUnavailable);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<OpenCodeUnavailableException>(
            () => unavailable.Client.GetSessionTranscriptAsync("ses_down", cancellationToken: timeout.Token));

        using var malformed = CreateClient("""{"data":[""");
        await Assert.ThrowsAsync<OpenCodeProtocolException>(
            () => malformed.Client.GetSessionTranscriptAsync("ses_bad", cancellationToken: timeout.Token));
    }

    [Fact]
    public async Task Transcript_SupportsABaseAddressPath()
    {
        const string json = """{"data":[]}""";
        using var handler = new StubHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:4096/opencode/")
        };
        var client = new OpenCodeClient(http, NullLogger<OpenCodeClient>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await client.GetSessionTranscriptAsync("ses_path", cancellationToken: timeout.Token);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/opencode/api/session/ses_path/message", request.RequestUri!.AbsolutePath);
    }

    private static ClientHarness CreateClient(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:4096/")
        };

        return new ClientHarness(new OpenCodeClient(http, NullLogger<OpenCodeClient>.Instance), http, handler);
    }

    private sealed class ClientHarness(OpenCodeClient client, HttpClient http, StubHttpHandler handler) : IDisposable
    {
        public OpenCodeClient Client { get; } = client;

        public StubHttpHandler Handler { get; } = handler;

        public void Dispose() => http.Dispose();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _requests = [];

        public IReadOnlyList<HttpRequestMessage> Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _requests.Add(request);
            return Task.FromResult(responder(request));
        }
    }
}
