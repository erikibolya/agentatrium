using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The desk transcript read model: it must select the newest active persisted run by agent,
/// use only that run's stored session id, and project OpenCode's real parts. Missing runs,
/// missing sessions and OpenCode failures are distinct, honest states.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DeskTranscriptServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Get_UsesTheNewestActiveRunOfTheAgentAndItsPersistedSession()
    {
        var now = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        var newerTask = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "Newer running task",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Priority = 3,
            CreatedAt = now.AddMinutes(-1),
            AvailableAt = now.AddMinutes(-1)
        };
        Guid newerRunId;
        var openCode = new RecordingOpenCodeClient(Transcript(
            "ses_newer",
            Message("msg_user", OpenCodeTranscriptRole.User, "Build the desk", part: Text("Build the desk")),
            Message("msg_assistant", OpenCodeTranscriptRole.Assistant, "Done", part: Reasoning("Checked the run."))));

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(newerTask);
            var olderActive = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_older",
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = now.AddMinutes(-10)
            };
            var newestActive = new Run
            {
                TaskId = newerTask.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_newer",
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = now.AddMinutes(-1)
            };
            var newestTerminal = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_terminal",
                Status = RunStatus.Succeeded,
                Attempt = 2,
                StartedAt = now
            };

            db.Runs.AddRange(olderActive, newestActive, newestTerminal);
            await db.SaveChangesAsync();
            newerRunId = newestActive.Id;
        }

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);

        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.Ready, transcript.State);
        Assert.Equal(newerRunId, transcript.RunId);
        Assert.Equal("ses_newer", transcript.SessionId);
        Assert.Equal("Newer running task", transcript.TaskTitle);
        Assert.Equal(["ses_newer"], openCode.Sessions);
        Assert.Equal([DeskTranscriptService.MaxTranscriptMessages], openCode.Limits);

        Assert.Equal(2, transcript.Entries.Count);
        Assert.Equal(OpenCodeTranscriptRole.User, transcript.Entries[0].Role);
        Assert.Equal(OpenCodeTranscriptPartKind.Text, transcript.Entries[0].Parts[0].Kind);
        Assert.Equal("Build the desk", transcript.Entries[0].Parts[0].Text);
        Assert.Equal(OpenCodeTranscriptPartKind.Reasoning, transcript.Entries[1].Parts[0].Kind);
        Assert.Equal("Checked the run.", transcript.Entries[1].Parts[0].Text);
    }

    [Fact]
    public async Task Get_ClampsTheMessageWindowBeforeReadingTheSession()
    {
        var graph = await SeedGraphAsync();
        var openCode = new RecordingOpenCodeClient(Transcript("ses_capped"));
        await AddActiveRunAsync(graph, "ses_capped");

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);

        await service.GetAsync(graph.Agent.Id, maxMessages: int.MaxValue);
        await service.GetAsync(graph.Agent.Id, maxMessages: 0);

        // The desk can never ask OpenCode for an unbounded or empty window.
        Assert.Equal(
            [OpenCodeTranscriptLimits.MaxMessages, 1],
            openCode.Limits);
    }

    [Fact]
    public async Task Get_ProjectsThinkingToolImagesAndUnavailableImageHonestly()
    {
        var graph = await SeedGraphAsync();
        var openCode = new RecordingOpenCodeClient(Transcript(
            "ses_parts",
            new OpenCodeTranscriptMessage(
                "msg_assistant",
                OpenCodeTranscriptRole.Assistant,
                "Implemented",
                DateTimeOffset.UtcNow,
                [
                    new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Reasoning, "Plan the change."),
                    new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Tool, "dotnet test", "bash", "completed"),
                    new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Text, "The test passes."),
                    new OpenCodeTranscriptPart(
                        OpenCodeTranscriptPartKind.Image,
                        Url: "https://example.test/desk.png"),
                    new OpenCodeTranscriptPart(
                        OpenCodeTranscriptPartKind.Image,
                        "Generated image unavailable: no URL or path.",
                        IsAvailable: false)
                ])));

        await AddActiveRunAsync(graph, "ses_parts");

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.Ready, transcript.State);
        var parts = Assert.Single(transcript.Entries).Parts;
        Assert.Equal(
            [
                OpenCodeTranscriptPartKind.Reasoning,
                OpenCodeTranscriptPartKind.Tool,
                OpenCodeTranscriptPartKind.Text,
                OpenCodeTranscriptPartKind.Image,
                OpenCodeTranscriptPartKind.Image
            ],
            parts.Select(part => part.Kind).ToArray());

        Assert.Equal("Plan the change.", parts[0].Text);
        Assert.Equal("bash", parts[1].Name);
        Assert.Equal("completed", parts[1].Status);
        Assert.Equal("https://example.test/desk.png", parts[3].Url);
        Assert.True(parts[3].IsAvailable);
        Assert.False(parts[4].IsAvailable);
        Assert.Contains("unavailable", parts[4].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Get_WithoutAnActiveRun_ReturnsNoRunAndReadsNoSession()
    {
        var graph = await SeedGraphAsync();
        var openCode = new RecordingOpenCodeClient(Transcript("ses_never"));

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_done",
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.NoRun, transcript.State);
        Assert.Contains("No active persisted run", transcript.Message);
        Assert.Empty(openCode.Sessions);
    }

    [Fact]
    public async Task Get_WhenTheActiveRunHasNoSessionId_ReturnsNoSessionWithoutInventingOne()
    {
        var graph = await SeedGraphAsync();
        var openCode = new RecordingOpenCodeClient(Transcript("ses_never"));
        await AddActiveRunAsync(graph, sessionId: null);

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.NoSession, transcript.State);
        Assert.Null(transcript.SessionId);
        Assert.Contains("has not persisted an OpenCode session id", transcript.Message);
        Assert.Empty(openCode.Sessions);
    }

    [Fact]
    public async Task Get_WhenOpenCodeNoLongerKnowsTheSession_ReturnsNoSession()
    {
        var graph = await SeedGraphAsync();
        await AddActiveRunAsync(graph, "ses_unknown");
        var openCode = new RecordingOpenCodeClient
        {
            Exception = new OpenCodeSessionNotFoundException("ses_unknown")
        };

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.NoSession, transcript.State);
        Assert.Equal("ses_unknown", transcript.SessionId);
        Assert.Contains("no longer knows session", transcript.Message);
    }

    [Fact]
    public async Task Get_WhenOpenCodeIsUnavailable_ReturnsTheUnavailableState()
    {
        var graph = await SeedGraphAsync();
        await AddActiveRunAsync(graph, "ses_offline");
        var openCode = new RecordingOpenCodeClient
        {
            Exception = new OpenCodeUnavailableException("connection refused")
        };

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.Unavailable, transcript.State);
        Assert.Contains("OpenCode is unavailable", transcript.Message);
        Assert.Contains("connection refused", transcript.Message);
    }

    [Fact]
    public async Task Get_WhenOpenCodeReturnsAProtocolError_ReturnsTheErrorState()
    {
        var graph = await SeedGraphAsync();
        await AddActiveRunAsync(graph, "ses_bad");
        var openCode = new RecordingOpenCodeClient
        {
            Exception = new OpenCodeProtocolException("message part was not an object")
        };

        var service = new DeskTranscriptService(Database.CreateFactory(), openCode);
        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.Error, transcript.State);
        Assert.Contains("unreadable transcript", transcript.Message);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task AddActiveRunAsync(TaskGraph graph, string? sessionId)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = sessionId,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static OpenCodeSessionTranscript Transcript(
        string sessionId,
        params OpenCodeTranscriptMessage[] messages) => new(
        sessionId,
        messages,
        DateTimeOffset.UtcNow);

    private static OpenCodeTranscriptMessage Message(
        string id,
        OpenCodeTranscriptRole role,
        string text,
        OpenCodeTranscriptPart part) => new(
        id,
        role,
        text,
        DateTimeOffset.UtcNow,
        [part]);

    private static OpenCodeTranscriptPart Text(string text) =>
        new(OpenCodeTranscriptPartKind.Text, text);

    private static OpenCodeTranscriptPart Reasoning(string text) =>
        new(OpenCodeTranscriptPartKind.Reasoning, text);

    private sealed class RecordingOpenCodeClient(OpenCodeSessionTranscript? transcript = null) : IOpenCodeClient
    {
        public List<string> Sessions { get; } = [];

        public List<int> Limits { get; } = [];

        public Exception? Exception { get; init; }

        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "test", "online"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default)
        {
            Sessions.Add(sessionId);
            Limits.Add(maxMessages);

            if (Exception is not null)
            {
                return Task.FromException<OpenCodeSessionTranscript>(Exception);
            }

            return Task.FromResult(transcript ?? new OpenCodeSessionTranscript(
                sessionId,
                [],
                DateTimeOffset.UtcNow));
        }
    }
}
