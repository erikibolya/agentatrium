using AgentAtrium.Core.OpenCode;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// The normalizer is pure and total: every documented OpenCode signal maps to one live event and
/// anything unknown or malformed becomes <see cref="OpenCodeLiveSignal.Unknown"/> without throwing.
/// </summary>
public sealed class OpenCodeLiveEventNormalizerTests
{
    private static OpenCodeEvent Raw(string type, string payload) =>
        new(type, payload, DateTimeOffset.UtcNow);

    [Fact]
    public void SessionCreated_MapsSessionIdTitleAndDirectory()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message",
            """
            {"type":"session.created","properties":{"info":{"id":"ses_1","title":"Fix the build","directory":"/srv/repo"}}}
            """));

        Assert.Equal(OpenCodeLiveSignal.SessionCreated, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("Fix the build", live.Title);
        Assert.Equal("/srv/repo", live.Directory);
        Assert.Equal("session.created", live.RawType);
    }

    [Fact]
    public void SessionUpdated_MapsTheNestedStatusObject()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "session.updated",
            """
            {"type":"session.updated","properties":{"info":{"id":"ses_1","title":"Renamed","status":{"type":"running"}}}}
            """));

        Assert.Equal(OpenCodeLiveSignal.SessionUpdated, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("Renamed", live.Title);
        Assert.Equal("running", live.Status);
    }

    [Fact]
    public void SessionDeleted_MapsTheDeletedSession()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "session.deleted",
            """{"type":"session.deleted","properties":{"info":{"id":"ses_9"}}}"""));

        Assert.Equal(OpenCodeLiveSignal.SessionDeleted, live.Signal);
        Assert.Equal("ses_9", live.SessionId);
    }

    [Fact]
    public void SessionIdle_MapsToIdle()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "session.idle",
            """{"type":"session.idle","properties":{"sessionID":"ses_1"}}"""));

        Assert.Equal(OpenCodeLiveSignal.Idle, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
    }

    [Theory]
    [InlineData("""{"type":"session.status","properties":{"sessionID":"ses_1","status":"running"}}""", "running")]
    [InlineData("""{"type":"session.status","properties":{"sessionID":"ses_1","status":{"type":"busy"}}}""", "busy")]
    public void SessionStatus_MapsTheReportedStatus(string payload, string expected)
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw("session.status", payload));

        Assert.Equal(OpenCodeLiveSignal.SessionStatus, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal(expected, live.Status);
    }

    [Fact]
    public void SessionError_MapsToIdleForTheSession()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "session.error",
            """{"type":"session.error","properties":{"sessionID":"ses_1","error":{"message":"provider failed"}}}"""));

        Assert.Equal(OpenCodeLiveSignal.Idle, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
    }

    [Fact]
    public void MessageTextPart_MapsTheTextAndIds()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.part.updated",
            """
            {"type":"message.part.updated","properties":{"part":{"id":"prt_1","sessionID":"ses_1","messageID":"msg_1","type":"text","text":"Writing the migration."}}}
            """));

        Assert.Equal(OpenCodeLiveSignal.MessageText, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("msg_1", live.MessageId);
        Assert.Equal("prt_1", live.PartId);
        Assert.Equal("Writing the migration.", live.Text);
    }

    [Fact]
    public void ReasoningPart_MapsToTheReasoningFlag()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.part.updated",
            """
            {"type":"message.part.updated","properties":{"part":{"id":"prt_2","sessionID":"ses_1","messageID":"msg_1","type":"reasoning","text":"chain of thought"}}}
            """));

        Assert.Equal(OpenCodeLiveSignal.Reasoning, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("prt_2", live.PartId);
    }

    [Theory]
    [InlineData("running", OpenCodeLiveSignal.ToolStarted)]
    [InlineData("pending", OpenCodeLiveSignal.ToolStarted)]
    [InlineData("completed", OpenCodeLiveSignal.ToolCompleted)]
    [InlineData("error", OpenCodeLiveSignal.ToolFailed)]
    public void ToolPart_MapsStartCompleteAndError(string status, OpenCodeLiveSignal expected)
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.part.updated",
            "{\"type\":\"message.part.updated\",\"properties\":{\"part\":{\"id\":\"prt_3\",\"sessionID\":\"ses_1\",\"messageID\":\"msg_1\",\"type\":\"tool\",\"tool\":\"bash\",\"callID\":\"call_1\",\"state\":{\"status\":\"" + status + "\"}}}}"));

        Assert.Equal(expected, live.Signal);
        Assert.Equal("bash", live.ToolName);
        Assert.Equal(status, live.ToolStatus);
        Assert.Equal("call_1", live.CallId);
        Assert.Equal("ses_1", live.SessionId);
    }

    [Fact]
    public void PermissionRequest_MapsTheWaitingTool()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "permission.updated",
            """{"type":"permission.updated","properties":{"sessionID":"ses_1","title":"Allow bash","type":"bash"}}"""));

        Assert.Equal(OpenCodeLiveSignal.PermissionRequested, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("Allow bash", live.ToolName);
        Assert.Equal("waiting", live.ToolStatus);
    }

    [Fact]
    public void PermissionReplied_MapsToResolved()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "permission.replied",
            """{"type":"permission.replied","properties":{"sessionID":"ses_1"}}"""));

        Assert.Equal(OpenCodeLiveSignal.PermissionResolved, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
    }

    [Fact]
    public void MessageUsage_MapsCostAndTokens()
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.updated",
            """
            {"type":"message.updated","properties":{"info":{"id":"msg_1","sessionID":"ses_1","role":"assistant","cost":0.42,"tokens":{"input":1200,"output":340}}}}
            """));

        Assert.Equal(OpenCodeLiveSignal.Usage, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal("msg_1", live.MessageId);
        Assert.Equal(0.42m, live.CostUsd);
        Assert.Equal(1200, live.InputTokens);
        Assert.Equal(340, live.OutputTokens);
    }

    [Theory]
    [InlineData("usage")]
    [InlineData("session.usage")]
    [InlineData("message.usage")]
    public void StandaloneUsageEnvelopes_MapCostAndTokens(string type)
    {
        var payload =
            "{\"type\":\"" + type + "\",\"properties\":{\"sessionID\":\"ses_1\",\"cost\":0.07,\"tokens\":{\"input\":64,\"output\":8}}}";
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(type, payload));

        Assert.Equal(OpenCodeLiveSignal.Usage, live.Signal);
        Assert.Equal("ses_1", live.SessionId);
        Assert.Equal(0.07m, live.CostUsd);
        Assert.Equal(64, live.InputTokens);
        Assert.Equal(8, live.OutputTokens);
    }

    [Fact]
    public void PartDelta_MapsTextAndReasoningDeltas()
    {
        var text = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.part.delta",
            """{"type":"message.part.delta","properties":{"sessionID":"ses_1","messageID":"msg_1","partID":"prt_1","field":"text","delta":"hel"}}"""));
        var reasoning = OpenCodeLiveEventNormalizer.Normalize(Raw(
            "message.part.delta",
            """{"type":"message.part.delta","properties":{"sessionID":"ses_1","messageID":"msg_1","partID":"prt_2","field":"reasoning","delta":"thinking"}}"""));

        Assert.Equal(OpenCodeLiveSignal.MessageText, text.Signal);
        Assert.Equal("hel", text.Text);
        Assert.Equal(OpenCodeLiveSignal.Reasoning, reasoning.Signal);
    }

    [Theory]
    [InlineData("event.unknown", """{"type":"event.unknown","properties":{}}""")]
    [InlineData("message", """{"type":"something.new","properties":{"id":"x"}}""")]
    [InlineData("message", "null")]
    [InlineData("message", "[]")]
    [InlineData("message", "{not json")]
    [InlineData("message", "")]
    public void UnknownAndMalformedPayloads_AreIgnoredWithoutThrowing(string type, string payload)
    {
        var live = OpenCodeLiveEventNormalizer.Normalize(Raw(type, payload));

        Assert.Equal(OpenCodeLiveSignal.Unknown, live.Signal);
        Assert.False(live.IsKnown);
        Assert.False(string.IsNullOrWhiteSpace(live.RawType) && string.IsNullOrWhiteSpace(type));
    }

    [Fact]
    public void NullEvent_ThrowsOnlyForACallerBugNotForBadPayloads()
    {
        Assert.Throws<ArgumentNullException>(() =>
            OpenCodeLiveEventNormalizer.Normalize((OpenCodeEvent)null!));
    }
}
