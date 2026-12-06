using AgentAtrium.Core.OpenCode;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// The live projection is bounded, thread-safe state keyed by session id. These tests prove each
/// signal updates the expected field, replay is idempotent, idle resets the tool, usage is
/// last-value and reconciliation removes a vanished session without duplicating survivors.
/// </summary>
public sealed class OpenCodeLiveStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    private static OpenCodeLiveState NewState() => new();

    private static OpenCodeLiveEvent Session(string id, string title = "Fix the build") =>
        new(OpenCodeLiveSignal.SessionCreated, SessionId: id, Title: title, Directory: "/srv/repo");

    private static OpenCodeLiveEvent Tool(
        string id,
        string name,
        string status,
        string callId = "call_1",
        OpenCodeLiveSignal? signal = null) =>
        new(
            signal ?? (status == "completed"
                ? OpenCodeLiveSignal.ToolCompleted
                : status == "error"
                    ? OpenCodeLiveSignal.ToolFailed
                    : OpenCodeLiveSignal.ToolStarted),
            SessionId: id,
            MessageId: "msg_1",
            PartId: "prt_1",
            ToolName: name,
            ToolStatus: status,
            CallId: callId);

    [Fact]
    public void Apply_SessionAndTool_BuildsTheLiveSessionWithTitleDirectoryToolAndStatus()
    {
        var state = NewState();

        state.Apply(Session("ses_1"), Now);
        state.Apply(Tool("ses_1", "bash", "running"), Now.AddSeconds(1));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("ses_1", session.SessionId);
        Assert.Equal("Fix the build", session.Title);
        Assert.Equal("/srv/repo", session.Directory);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("running", session.CurrentToolStatus);
        Assert.Equal("running", session.Status);
        Assert.False(session.WaitingForApproval);
        Assert.False(session.IsReasoning);
        Assert.Equal(Now.AddSeconds(1), session.LastEventAt);
    }

    [Fact]
    public void Apply_Reasoning_SetsTheIndicatorAndNeverStoresRawThoughtText()
    {
        var state = NewState();

        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Reasoning,
            SessionId: "ses_1",
            Text: "private chain of thought"), Now);

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.True(session.IsReasoning);
        Assert.Equal("running", session.Status);
        Assert.DoesNotContain("chain of thought", session.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_PermissionRequest_SetsWaitingUntilResolved()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);

        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.PermissionRequested,
            SessionId: "ses_1",
            ToolName: "Allow bash"), Now.AddSeconds(1));

        var waiting = Assert.Single(state.Snapshot().Sessions);
        Assert.True(waiting.WaitingForApproval);
        Assert.Equal("Allow bash", waiting.CurrentTool);

        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.PermissionResolved,
            SessionId: "ses_1"), Now.AddSeconds(2));

        var resolved = Assert.Single(state.Snapshot().Sessions);
        Assert.False(resolved.WaitingForApproval);
        Assert.Null(resolved.CurrentTool);
    }

    [Fact]
    public void Apply_Idle_ResetsToolReasoningAndWaiting()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(new OpenCodeLiveEvent(OpenCodeLiveSignal.Reasoning, SessionId: "ses_1"), Now.AddSeconds(1));
        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.PermissionRequested,
            SessionId: "ses_1",
            ToolName: "Allow bash"), Now.AddSeconds(2));

        state.Apply(new OpenCodeLiveEvent(OpenCodeLiveSignal.Idle, SessionId: "ses_1"), Now.AddSeconds(3));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("idle", session.Status);
        Assert.Null(session.CurrentTool);
        Assert.Null(session.CurrentToolStatus);
        Assert.False(session.IsReasoning);
        Assert.False(session.WaitingForApproval);
    }

    [Fact]
    public void Apply_SessionUpdatedAndStatus_UpdateTheTitleAndStatus()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(
            new OpenCodeLiveEvent(
                OpenCodeLiveSignal.SessionUpdated,
                SessionId: "ses_1",
                Title: "Renamed session",
                Directory: "/srv/renamed",
                Status: "busy"),
            Now.AddSeconds(1));
        state.Apply(
            new OpenCodeLiveEvent(OpenCodeLiveSignal.SessionStatus, SessionId: "ses_1", Status: "running"),
            Now.AddSeconds(2));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("Renamed session", session.Title);
        Assert.Equal("/srv/renamed", session.Directory);
        Assert.Equal("running", session.Status);
    }

    [Fact]
    public void Apply_MessageText_ClearsReasoningAndKeepsTheSessionActive()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(new OpenCodeLiveEvent(OpenCodeLiveSignal.Reasoning, SessionId: "ses_1"), Now.AddSeconds(1));

        state.Apply(
            new OpenCodeLiveEvent(OpenCodeLiveSignal.MessageText, SessionId: "ses_1", Text: "Writing the migration."),
            Now.AddSeconds(2));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.False(session.IsReasoning);
        Assert.Equal("running", session.Status);
    }

    [Fact]
    public void Apply_ToolError_MarksTheCurrentToolAndTimelineAsFailed()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(Tool("ses_1", "bash", "running", callId: "call_1"), Now.AddSeconds(1));

        state.Apply(Tool("ses_1", "bash", "error", callId: "call_1"), Now.AddSeconds(2));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("error", session.CurrentToolStatus);
        Assert.Equal("error", Assert.Single(session.Tools).Status);
    }

    [Fact]
    public void Apply_SessionDeleted_RemovesTheSession()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(Session("ses_2", "Other session"), Now.AddSeconds(1));

        state.Apply(
            new OpenCodeLiveEvent(OpenCodeLiveSignal.SessionDeleted, SessionId: "ses_1"),
            Now.AddSeconds(2));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("ses_2", session.SessionId);
    }

    [Fact]
    public void Apply_ReplayedToolEvent_DoesNotDuplicateTheTimeline()
    {
        var state = NewState();
        var started = Tool("ses_1", "bash", "running");

        state.Apply(started, Now);
        state.Apply(started, Now.AddSeconds(1));
        state.Apply(Tool("ses_1", "bash", "completed"), Now.AddSeconds(2));
        state.Apply(Tool("ses_1", "bash", "completed"), Now.AddSeconds(3));

        var session = Assert.Single(state.Snapshot().Sessions);
        var tool = Assert.Single(session.Tools);
        Assert.Equal("bash", tool.Name);
        Assert.Equal("completed", tool.Status);
        Assert.Equal("completed", session.CurrentToolStatus);
    }

    [Fact]
    public void Apply_ReplayedUsage_IsLastValueAndDoesNotDoubleCount()
    {
        var state = NewState();
        var usage = new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Usage,
            SessionId: "ses_1",
            MessageId: "msg_1",
            CostUsd: 0.25m,
            InputTokens: 100,
            OutputTokens: 20);

        state.Apply(Session("ses_1"), Now);
        state.Apply(usage, Now.AddSeconds(1));
        state.Apply(usage, Now.AddSeconds(2));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal(0.25m, session.CostUsd);
        Assert.Equal(100, session.InputTokens);
        Assert.Equal(20, session.OutputTokens);
    }

    [Fact]
    public void Apply_UsageAfterAReconnect_KeepsTheLargerReportedValue()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);

        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Usage, SessionId: "ses_1", CostUsd: 0.5m, InputTokens: 200, OutputTokens: 40), Now);
        // A replay of an older, smaller value must not move the meter backwards.
        state.Apply(new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Usage, SessionId: "ses_1", CostUsd: 0.25m, InputTokens: 100, OutputTokens: 20), Now.AddSeconds(1));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal(0.5m, session.CostUsd);
        Assert.Equal(200, session.InputTokens);
        Assert.Equal(40, session.OutputTokens);
    }

    [Fact]
    public void Reconcile_RemovesAVanishedSessionAndKeepsTheSurvivingDetail()
    {
        var state = NewState();
        state.Apply(Session("ses_old", "Old session"), Now);
        state.Apply(Session("ses_stays", "Kept session"), Now.AddSeconds(1));
        state.Apply(Tool("ses_stays", "bash", "running"), Now.AddSeconds(2));

        state.Reconcile(
            [new OpenCodeSessionInfo("ses_stays", "Kept session", "/srv/repo", "running")],
            Now.AddSeconds(3));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("ses_stays", session.SessionId);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("running", session.CurrentToolStatus);
    }

    [Fact]
    public void Reconcile_AnIdleStatusHealsAToolAndReasoningMissedDuringADrop()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        state.Apply(new OpenCodeLiveEvent(OpenCodeLiveSignal.Reasoning, SessionId: "ses_1"), Now.AddSeconds(1));
        state.Apply(Tool("ses_1", "bash", "running"), Now.AddSeconds(2));

        state.Reconcile(
            [new OpenCodeSessionInfo("ses_1", "Fix the build", "/srv/repo", "idle")],
            Now.AddSeconds(3));

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("idle", session.Status);
        Assert.Null(session.CurrentTool);
        Assert.Null(session.CurrentToolStatus);
        Assert.False(session.IsReasoning);
    }

    [Fact]
    public void Reconcile_AddsNewSessionsAndNeverDuplicatesAKnownOne()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);
        var active = new[]
        {
            new OpenCodeSessionInfo("ses_1", "Fix the build", "/srv/repo", "running"),
            new OpenCodeSessionInfo("ses_2", "Second session", "/srv/other", "running")
        };

        state.Reconcile(active, Now.AddSeconds(1));
        state.Reconcile(active, Now.AddSeconds(2));

        var sessions = state.Snapshot().Sessions;
        Assert.Equal(2, sessions.Count);
        Assert.Single(sessions, session => session.SessionId == "ses_1");
        Assert.Single(sessions, session => session.SessionId == "ses_2");
    }

    [Fact]
    public void Apply_UnknownSignal_IsIgnored()
    {
        var state = NewState();

        state.Apply(new OpenCodeLiveEvent(OpenCodeLiveSignal.Unknown, RawType: "future.event"), Now);

        Assert.Empty(state.Snapshot().Sessions);
    }

    [Fact]
    public void Apply_OverTheSessionBound_EvictsTheOldestSession()
    {
        var state = new OpenCodeLiveState(maxSessions: 2);

        state.Apply(Session("ses_1"), Now);
        state.Apply(Session("ses_2"), Now.AddSeconds(1));
        state.Apply(Session("ses_3"), Now.AddSeconds(2));

        var sessions = state.Snapshot().Sessions;
        Assert.Equal(2, sessions.Count);
        Assert.DoesNotContain(sessions, session => session.SessionId == "ses_1");
        Assert.Contains(sessions, session => session.SessionId == "ses_3");
    }

    [Fact]
    public void SetConnection_IsVisibleOnTheSnapshotAndOnEverySession()
    {
        var state = NewState();
        state.Apply(Session("ses_1"), Now);

        state.SetConnection(true, Now.AddSeconds(1));

        var snapshot = state.Snapshot();
        Assert.True(snapshot.IsConnected);
        Assert.True(Assert.Single(snapshot.Sessions).Connected);
    }
}
