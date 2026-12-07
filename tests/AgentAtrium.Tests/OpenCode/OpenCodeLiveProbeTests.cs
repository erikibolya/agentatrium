using System.Net;
using System.Text;
using AgentAtrium.Infrastructure.OpenCode;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// The worker-side live probe reads health, active sessions, session identity and the newest
/// assistant parts from one concrete OpenCode server. These tests exercise the published wire
/// shapes with a stub handler so the probe never needs a live server.
/// </summary>
public sealed class OpenCodeLiveProbeTests
{
    [Fact]
    public async Task ReadAsync_MapsTheActiveSessionItsTitleDirectoryToolTimelineAndWaitingState()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/info" => Json("""{ "version": "1.4.2" }"""),
            "/api/session/active" => Json("""{ "data": { "ses_live": { "type": "running" } } }"""),
            "/api/session/ses_live" => Json(
                """
                {
                  "data": {
                    "id": "ses_live",
                    "title": "Fix the live stream",
                    "location": { "directory": "D:/dev/AgentAtrium" },
                    "cost": 0.42,
                    "tokens": { "input": 1200, "output": 300 },
                    "time": { "updated": 1700000000000 }
                  }
                }
                """),
            "/api/session/ses_live/message" => Json(
                """
                {
                  "data": [
                    {
                      "id": "msg_1",
                      "type": "assistant",
                      "time": { "created": 1700000001000 },
                      "content": [
                        { "type": "reasoning", "text": "read the tests" },
                        {
                          "type": "tool",
                          "tool": "read",
                          "callID": "call_read",
                          "state": { "status": "completed" }
                        },
                        {
                          "type": "tool",
                          "tool": "bash",
                          "callID": "call_bash",
                          "state": {
                            "status": "running",
                            "title": "Run the verify command",
                            "input": { "command": "dotnet build AgentAtrium.slnx" }
                          }
                        }
                      ]
                    }
                  ],
                  "cursor": { "next": null }
                }
                """),
            "/api/session/ses_live/permission" => Json("""{ "data": [] }"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:4096/") };
        var probe = new OpenCodeLiveProbe(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var live = await probe.ReadAsync(timeout.Token);

        Assert.True(live.IsOnline);
        Assert.Equal("1.4.2", live.Version);
        var session = Assert.Single(live.Sessions);
        Assert.Equal("ses_live", session.SessionId);
        Assert.Equal("Fix the live stream", session.Title);
        Assert.Equal("D:/dev/AgentAtrium", session.Directory);
        Assert.Equal("running", session.Status);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("running", session.CurrentToolStatus);
        Assert.False(session.IsReasoning);
        Assert.False(session.WaitingForApproval);
        Assert.Equal(0.42m, session.CostUsd);
        Assert.Equal(1200, session.InputTokens);
        Assert.Equal(300, session.OutputTokens);
        Assert.Equal(
            ["read", "bash"],
            session.Tools.Select(tool => tool.Name).ToArray());
        Assert.Equal(1700000000000, session.LastEventAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task ReadAsync_PendingPermissionMarksTheSessionAsWaitingAndNamesTheAction()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/info" => Json("""{ "version": "1.4.2" }"""),
            "/api/session/active" => Json("""{ "data": { "ses_wait": { "type": "running" } } }"""),
            "/api/session/ses_wait" => Json(
                """{ "data": { "id": "ses_wait", "title": "Waiting task" } }"""),
            "/api/session/ses_wait/message" => Json("""{ "data": [], "cursor": { "next": null } }"""),
            "/api/session/ses_wait/permission" => Json(
                """{ "data": [ { "id": "per_1", "action": "bash" } ] }"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:4096/") };
        var probe = new OpenCodeLiveProbe(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var live = await probe.ReadAsync(timeout.Token);

        var session = Assert.Single(live.Sessions);
        Assert.True(session.WaitingForApproval);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("waiting", session.CurrentToolStatus);
        Assert.Empty(session.Tools);
    }

    [Fact]
    public async Task ReadAsync_WhenTheActiveQueryFails_ReportsAnOfflineProbeInsteadOfAnEmptyButLiveServer()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/info" => Json("""{ "version": "1.4.2" }"""),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:4096/") };
        var probe = new OpenCodeLiveProbe(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var live = await probe.ReadAsync(timeout.Token);

        Assert.False(live.IsOnline);
        Assert.Empty(live.Sessions);
        Assert.Contains("active-session query failed", live.Message);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
