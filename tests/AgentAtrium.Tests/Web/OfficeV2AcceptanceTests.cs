#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent acceptance checks for Office v2. These tests do not extend the implementation
/// tests: they restate the user-visible contract — one desk per roster member, a seeded and
/// presentation-only idle life, the working-agent live desk with its persisted session, the
/// meeting room as decoration, and the matching documentation.
/// </summary>
public sealed class OfficeV2DeskAcceptanceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(24)]
    public void DeskCount_EqualsTheRoster_AndEveryDeskHasNameAndRole(int count)
    {
        var agents = OfficeTestSupport.CreateAgents(count);
        var desks = OfficeFloor.BuildDesks(agents);

        Assert.Equal(agents.Count, desks.Count);
        Assert.Equal(agents.Count, desks.Count);
        Assert.Equal(
            agents.Select(agent => agent.Id).OrderBy(id => id),
            desks.Select(desk => desk.AgentId).OrderBy(id => id));

        foreach (var desk in desks)
        {
            Assert.False(string.IsNullOrWhiteSpace(desk.Name));
            Assert.False(string.IsNullOrWhiteSpace(desk.Role));

            var agent = Assert.Single(agents, candidate => candidate.Id == desk.AgentId);
            Assert.Equal(agent.Name, desk.Name);
            Assert.Equal(agent.Role, desk.Role);
            Assert.Equal(agent.DeskIndex, desk.DeskIndex);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(24)]
    public async Task Floor_RendersNoEmptyDesk_ForEmptySingleFullAndOverflowRosters(int count)
    {
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: OfficeTestSupport.CreateAgents(count));
        var html = await RenderOfficeAsync(snapshot);

        Assert.Equal(count, CountOccurrences(html, "data-testid=\"office-desk\""));
        Assert.DoesNotContain("OPEN DESK", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Hot desk", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Reserved", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Future hire", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Available", html, StringComparison.OrdinalIgnoreCase);

        foreach (var agent in snapshot.Agents)
        {
            Assert.Contains($"data-agent-id=\"{agent.Id}\"", html);
            Assert.Contains(WebUtility.HtmlEncode(agent.Name), html);
            Assert.Contains(WebUtility.HtmlEncode(agent.Role), html);
        }
    }

    [Fact]
    public void Floor_NeverDrawsAGapOrDuplicateAsAnExtraDesk()
    {
        var agents = OfficeTestSupport.CreateAgents(4);
        var gapped = new[]
        {
            agents[0] with { DeskIndex = 0 },
            agents[1] with { DeskIndex = 3 },
            agents[2] with { DeskIndex = 1 },
            agents[3] with { DeskIndex = 1 }
        };

        var desks = OfficeFloor.BuildDesks(gapped);

        Assert.Equal(gapped.Length, desks.Count);
        Assert.Equal(
            gapped.Select(agent => agent.Id).OrderBy(id => id),
            desks.Select(desk => desk.AgentId).OrderBy(id => id));
        Assert.DoesNotContain(desks, desk => desk.Name.Contains("OPEN DESK", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([0, 1, 1, 3], desks.Select(desk => desk.DeskIndex).OrderBy(index => index).ToArray());
    }

    private static async Task<string> RenderOfficeAsync(DashboardSnapshot snapshot)
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<PixelOfficeView>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["SnapshotAt"] = OfficeTestSupport.Now,
                    ["LiveState"] = "live",
                    ["ProjectId"] = snapshot.ProjectId,
                    ["SelectedAgentId"] = snapshot.Agents.FirstOrDefault()?.Id
                }));
            return output.ToHtmlString();
        });
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}

/// <summary>Idle life is deterministic, resets on the persisted state epoch, and is visual only.</summary>
public sealed class OfficeV2IdleAcceptanceTests
{
    [Fact]
    public void IdlePlan_IsSeededAndStableAcrossOneHundredEvaluations()
    {
        var agents = OfficeTestSupport.CreateAgents(6, AgentState.Idle);
        var expected = OfficeFloor.BuildIdlePlans(agents);

        for (var evaluation = 0; evaluation < 100; evaluation++)
        {
            var actual = OfficeFloor.BuildIdlePlans(agents);

            Assert.Equal(agents.Count, actual.Count);
            foreach (var agent in agents)
            {
                Assert.Equal(expected[agent.Id].Seed, actual[agent.Id].Seed);
                Assert.Equal(expected[agent.Id].EpochMilliseconds, actual[agent.Id].EpochMilliseconds);
                Assert.Equal(expected[agent.Id].PartnerAgentId, actual[agent.Id].PartnerAgentId);
                Assert.Equal(
                    expected[agent.Id].Slots.Select(slot => slot.Id),
                    actual[agent.Id].Slots.Select(slot => slot.Id));
            }
        }
    }

    [Fact]
    public void IdlePlan_ResetsOnStateEpochAndDisappearsWhenTheAgentLeavesIdle()
    {
        var agents = OfficeTestSupport.CreateAgents(4, AgentState.Idle);
        var before = OfficeFloor.BuildIdlePlans(agents);
        var bumped = agents
            .Select(agent => agent with { StateChangedAt = agent.StateChangedAt!.Value.AddSeconds(7) })
            .ToList();
        var after = OfficeFloor.BuildIdlePlans(bumped);

        foreach (var agent in agents)
        {
            Assert.NotEqual(before[agent.Id].Seed, after[agent.Id].Seed);
            Assert.NotEqual(before[agent.Id].EpochMilliseconds, after[agent.Id].EpochMilliseconds);
        }

        var working = bumped
            .Select(agent => agent with { State = AgentState.Working, CurrentTask = "Persisted task" })
            .ToList();

        Assert.Empty(OfficeFloor.BuildIdlePlans(working));
        Assert.All(OfficeFloor.BuildDesks(working), desk =>
        {
            Assert.Null(desk.Idle);
            Assert.True(desk.AtDesk);
            Assert.Equal("working", desk.Pose);
        });
    }

    [Fact]
    public void IdleCatalogue_CoversTheRoomsAndNeverInventsAMeeting()
    {
        var plans = OfficeFloor.BuildIdlePlans(OfficeTestSupport.CreateAgents(6, AgentState.Idle));
        var ids = plans.Values.SelectMany(plan => plan.Slots).Select(slot => slot.Id).Distinct().ToList();

        Assert.Contains("coffee", ids);
        Assert.Contains("lounge", ids);
        Assert.Contains("fridge", ids);
        Assert.Contains("waterCooler", ids);
        Assert.Contains("windowGaze", ids);
        Assert.Contains("tableTennis", ids);
        Assert.DoesNotContain(ids, id => id.Contains("meeting", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void IdleLife_IsPresentationOnly_AndTheSnapshotIsNotMutated()
    {
        var agents = OfficeTestSupport.CreateAgents(6, AgentState.Idle);
        var original = agents.Select(agent => (
            agent.Id,
            agent.State,
            agent.StateChangedAt,
            agent.CurrentTask,
            agent.CostToday)).ToArray();

        OfficeFloor.BuildDesks(agents);

        Assert.Equal(original, agents.Select(agent => (
            agent.Id,
            agent.State,
            agent.StateChangedAt,
            agent.CurrentTask,
            agent.CostToday)).ToArray());

        var idleModule = ReadRepoFile("web/src/office-idle.ts");
        Assert.DoesNotContain("fetch(", idleModule);
        Assert.DoesNotContain("invokeMethodAsync", idleModule);
        Assert.DoesNotContain("WebSocket", idleModule);
        Assert.DoesNotContain("localStorage", idleModule);

        var floor = ReadRepoFile("src/AgentAtrium.Web/Components/Office/OfficeFloor.cs");
        Assert.DoesNotContain("SaveChanges", floor);
        Assert.DoesNotContain("DbContext", floor);
        Assert.DoesNotContain("HttpClient", floor);
        Assert.DoesNotContain("RunEvent", floor);
    }

    private static string ReadRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = Path.Combine(directory!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected repository file {relativePath} at {path}.");
        return File.ReadAllText(path);
    }
}

/// <summary>The working-agent click opens the same persisted live desk and transcript.</summary>
public sealed class OfficeV2LiveDeskAcceptanceTests
{
    [Fact]
    public async Task WorkingAgentClick_OpensTheLiveDesk_AndIdleAgentClickDoesNot()
    {
        var working = new AgentCard(
            Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"),
            "Aria",
            "Orchestrator",
            "AR",
            "#b8f36b",
            AgentState.Working,
            "Show the live run",
            0,
            OfficeTestSupport.Now.AddMinutes(-5),
            1.25m);
        var idle = new AgentCard(
            Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002"),
            "Nova",
            "Designer",
            "NO",
            "#a78bfa",
            AgentState.Idle,
            null,
            1,
            OfficeTestSupport.Now.AddMinutes(-15),
            0.50m);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: [working, idle]);
        var transcriptService = new AcceptanceTranscriptService(working.Id);

        await using var host = await HomeAcceptanceHost.StartAsync(snapshot, transcriptService);
        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await host.WaitForAsync(html => html.Contains("data-testid=\"pixel-office\"", StringComparison.Ordinal));

        await host.InvokeAsync(() => host.Page.SelectAgentFromOffice(working.Id));

        Assert.Contains("data-testid=\"desk\"", host.Html);
        Assert.DoesNotContain("data-testid=\"pixel-office\"", host.Html);
        Assert.Equal(working.Id, transcriptService.LastAgentId);

        var deskHtml = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("Thinking", deskHtml);
        Assert.Contains("Read the persisted run first.", deskHtml);
        Assert.Contains("dotnet test AgentAtrium.slnx", deskHtml);
        Assert.Contains("The live desk is real.", deskHtml);
        Assert.Contains("https://example.test/live-desk.png", host.Html);
        Assert.Contains("Back to office", deskHtml);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        var callsBeforeIdle = transcriptService.Calls;
        await host.InvokeAsync(() => host.Page.SelectAgentFromOffice(idle.Id));

        Assert.Contains("data-testid=\"pixel-office\"", host.Html);
        Assert.DoesNotContain("data-testid=\"desk\"", host.Html);
        Assert.Equal(callsBeforeIdle, transcriptService.Calls);
    }

    private sealed class AcceptanceTranscriptService(Guid workingAgentId) : IDeskTranscriptService
    {
        public int Calls { get; private set; }

        public Guid? LastAgentId { get; private set; }

        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastAgentId = agentId;

            if (agentId != workingAgentId)
            {
                return Task.FromResult(DeskTranscript.NoRun(agentId, "No run linked to this agent."));
            }

            return Task.FromResult(new DeskTranscript(
                agentId,
                DeskTranscriptState.Ready,
                Guid.Parse("aaaaaaaa-0000-4000-8000-000000000099"),
                1,
                RunStatus.Running,
                "Show the live run",
                "ses_acceptance",
                OfficeTestSupport.Now.AddMinutes(-5),
                null,
                [
                    new DeskTranscriptMessage(
                        "msg_live",
                        OpenCodeTranscriptRole.Assistant,
                        "The live desk is real.",
                        OfficeTestSupport.Now,
                        [
                            new DeskTranscriptPart(OpenCodeTranscriptPartKind.Reasoning, "Read the persisted run first."),
                            new DeskTranscriptPart(OpenCodeTranscriptPartKind.Tool, "dotnet test AgentAtrium.slnx", "bash", "completed"),
                            new DeskTranscriptPart(OpenCodeTranscriptPartKind.Text, "The live desk is real."),
                            new DeskTranscriptPart(OpenCodeTranscriptPartKind.Image, Url: "https://example.test/live-desk.png")
                        ])
                ],
                LoadedAt: OfficeTestSupport.Now));
        }
    }

    private sealed class HomeAcceptanceHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private HomeAcceptanceHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<HomeAcceptanceHost> StartAsync(
            DashboardSnapshot snapshot,
            IDeskTranscriptService transcriptService)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new AcceptanceNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(snapshot));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubIntakeService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<AgentAtrium.Web.Services.ITaskRetryService>(new StubTaskRetryService());
            services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
            services.AddSingleton(transcriptService);
            OfficeTestSupport.AddLoopServices(services);
            services.AddSingleton<IReviewService, StubReviewService>();
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeAcceptanceHost(provider, renderer, home, parameters);
        }

        public Task WaitForAsync(Func<string, bool> condition) =>
            BoundedWait.UntilAsync(() => condition(Html), "the expected office markup");

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task InvokeAsync(Action action) => InvokeAsync(() =>
        {
            action();
            return Task.CompletedTask;
        });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class FixedDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(snapshot);
    }

    private sealed class EmptyRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class StubIntakeService : ITaskIntakeService
    {
        public Task<IntakeResult> CreateAsync(
            Guid projectId,
            string message,
            IReadOnlyList<IntakeAttachment> attachments,
            decimal? budgetUsd = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(IntakeResult.Created(Guid.NewGuid()));
    }

    private sealed class AcceptanceNavigationManager : NavigationManager
    {
        public AcceptanceNavigationManager() => Initialize("http://localhost/office", "http://localhost/office");
    }
}

/// <summary>
/// The transcript is read through the session id persisted on the run, not invented from the
/// prompt, and each honesty state keeps its own explicit copy.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class OfficeV2TranscriptAcceptanceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Transcript_UsesThePersistedSession_AndProjectsThinkingToolMessageAndImage()
    {
        var graph = await SeedGraphWithRunAsync("ses_acceptance");
        var now = DateTimeOffset.UtcNow;
        var client = new RecordingOpenCodeClient(new OpenCodeSessionTranscript(
            "ses_acceptance",
            [
                new OpenCodeTranscriptMessage(
                    "msg_one",
                    OpenCodeTranscriptRole.Assistant,
                    "Finished.",
                    now,
                    [
                        new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Reasoning, "Inspect the run first."),
                        new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Tool, "dotnet test", "bash", "completed"),
                        new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Text, "All checks pass."),
                        new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Image, Url: "https://example.test/ev.png")
                    ])
            ],
            now));
        var service = new DeskTranscriptService(Database.CreateFactory(), client);

        var transcript = await service.GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.Ready, transcript.State);
        Assert.Equal("ses_acceptance", transcript.SessionId);
        Assert.Equal(["ses_acceptance"], client.Sessions);

        var parts = Assert.Single(transcript.Entries).Parts;
        Assert.Equal(OpenCodeTranscriptPartKind.Reasoning, parts[0].Kind);
        Assert.Equal("Inspect the run first.", parts[0].Text);
        Assert.Equal(OpenCodeTranscriptPartKind.Tool, parts[1].Kind);
        Assert.Equal("bash", parts[1].Name);
        Assert.Equal("completed", parts[1].Status);
        Assert.Equal(OpenCodeTranscriptPartKind.Text, parts[2].Kind);
        Assert.Equal(OpenCodeTranscriptPartKind.Image, parts[3].Kind);
        Assert.Equal("https://example.test/ev.png", parts[3].Url);
    }

    [Fact]
    public async Task Transcript_WithoutASession_ReadsNothingAndSaysNoSession()
    {
        var graph = await SeedGraphWithRunAsync(null);
        var client = new RecordingOpenCodeClient();

        var transcript = await new DeskTranscriptService(Database.CreateFactory(), client)
            .GetAsync(graph.Agent.Id);

        Assert.Equal(DeskTranscriptState.NoSession, transcript.State);
        Assert.Empty(client.Sessions);
        Assert.Contains("has not persisted an OpenCode session id", transcript.Message);
    }

    [Fact]
    public async Task Transcript_OfflineAndProtocolFailures_AreDistinctHonestStates()
    {
        var graph = await SeedGraphWithRunAsync("ses_acceptance");
        var service = new DeskTranscriptService(Database.CreateFactory(), new RecordingOpenCodeClient
        {
            Exception = new OpenCodeUnavailableException("connection refused")
        });

        var offline = await service.GetAsync(graph.Agent.Id);
        Assert.Equal(DeskTranscriptState.Unavailable, offline.State);
        Assert.Contains("OpenCode is unavailable", offline.Message);

        var errorService = new DeskTranscriptService(Database.CreateFactory(), new RecordingOpenCodeClient
        {
            Exception = new OpenCodeProtocolException("part was not an object")
        });
        var error = await errorService.GetAsync(graph.Agent.Id);
        Assert.Equal(DeskTranscriptState.Error, error.State);
        Assert.Contains("unreadable transcript", error.Message);
    }

    [Fact]
    public async Task DeskView_RendersThinkingToolMessageImageAndHonestyStates()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var now = OfficeTestSupport.Now;
        var ready = new DeskTranscript(
            agent.Id,
            DeskTranscriptState.Ready,
            Guid.NewGuid(),
            1,
            RunStatus.Running,
            "Desk task",
            "ses_acceptance",
            now.AddMinutes(-5),
            null,
            [
                new DeskTranscriptMessage(
                    "msg_one",
                    OpenCodeTranscriptRole.Assistant,
                    "Finished.",
                    now,
                    [
                        new DeskTranscriptPart(OpenCodeTranscriptPartKind.Reasoning, "Inspect the run first."),
                        new DeskTranscriptPart(OpenCodeTranscriptPartKind.Tool, "dotnet test", "bash", "completed"),
                        new DeskTranscriptPart(OpenCodeTranscriptPartKind.Text, "All checks pass."),
                        new DeskTranscriptPart(OpenCodeTranscriptPartKind.Image, Url: "https://example.test/ev.png")
                    ])
            ],
            LoadedAt: now);

        var readyHtml = WebUtility.HtmlDecode(
            await RenderDeskAsync(snapshot, agent, new StaticDeskTranscriptService(ready)));
        Assert.Contains("Thinking", readyHtml);
        Assert.Contains("Inspect the run first.", readyHtml);
        Assert.Contains("dotnet test", readyHtml);
        Assert.Contains("All checks pass.", readyHtml);
        Assert.Contains("https://example.test/ev.png", readyHtml);

        var noSession = new DeskTranscript(
            agent.Id,
            DeskTranscriptState.NoSession,
            Guid.NewGuid(),
            1,
            RunStatus.Running,
            "Desk task",
            "ses_unknown",
            now,
            null,
            Message: "OpenCode no longer knows session 'ses_unknown'.");
        var noSessionHtml = WebUtility.HtmlDecode(
            await RenderDeskAsync(snapshot, agent, new StaticDeskTranscriptService(noSession)));
        Assert.Contains("data-desk-state-panel=\"no-session\"", noSessionHtml);
        Assert.Contains("No session", noSessionHtml);
        Assert.Contains("ses_unknown", noSessionHtml);

        var unavailable = new DeskTranscript(
            agent.Id,
            DeskTranscriptState.Unavailable,
            Guid.NewGuid(),
            1,
            RunStatus.Running,
            "Desk task",
            "ses_acceptance",
            now,
            null,
            Message: "OpenCode is unavailable: connection refused.");
        var unavailableHtml = WebUtility.HtmlDecode(
            await RenderDeskAsync(snapshot, agent, new StaticDeskTranscriptService(unavailable)));
        Assert.Contains("data-desk-state-panel=\"offline\"", unavailableHtml);
        Assert.Contains("OpenCode unavailable", unavailableHtml);
        Assert.Contains("connection refused", unavailableHtml);

        var error = new DeskTranscript(
            agent.Id,
            DeskTranscriptState.Error,
            Guid.NewGuid(),
            1,
            RunStatus.Running,
            "Desk task",
            "ses_acceptance",
            now,
            null,
            Message: "OpenCode returned an unreadable transcript.");
        var errorHtml = WebUtility.HtmlDecode(
            await RenderDeskAsync(snapshot, agent, new StaticDeskTranscriptService(error)));
        Assert.Contains("data-desk-state-panel=\"error\"", errorHtml);
        Assert.Contains("OpenCode error", errorHtml);

        var noRun = DeskTranscript.NoRun(agent.Id, "No run linked to this agent.");
        var noRunHtml = WebUtility.HtmlDecode(
            await RenderDeskAsync(snapshot, agent, new StaticDeskTranscriptService(noRun)));
        Assert.Contains("data-desk-state-panel=\"no-run\"", noRunHtml);
        Assert.Contains("No run linked to this agent.", noRunHtml);

        var offlineSnapshot = snapshot with { OpenCode = new OpenCodeHealth(false, null, "offline") };
        var offlineService = new StaticDeskTranscriptService(ready);
        var offlineHtml = WebUtility.HtmlDecode(await RenderDeskAsync(offlineSnapshot, agent, offlineService));
        Assert.Contains("data-desk-state-panel=\"offline\"", offlineHtml);
        Assert.Contains("OpenCode offline", offlineHtml);
        Assert.Equal(0, offlineService.Calls);
    }

    private async Task<TaskGraph> SeedGraphWithRunAsync(string? sessionId)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            OpenCodeSessionId = sessionId,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
        return graph;
    }

    private static async Task<string> RenderDeskAsync(
        DashboardSnapshot snapshot,
        AgentCard agent,
        IDeskTranscriptService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<DeskView>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Agent"] = agent,
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = snapshot.OpenCode.IsOnline ? "live" : "offline",
                ["PollInterval"] = TimeSpan.Zero
            }));

        await BoundedWait.UntilAsync(
            () =>
            {
                var html = renderer.GetHtml(view.ComponentId);
                return html.Contains("data-testid=\"desk-view\"", StringComparison.Ordinal) &&
                    !html.Contains("data-desk-state-panel=\"loading\"", StringComparison.Ordinal);
            },
            "the desk view to finish reading the transcript");
        return renderer.GetHtml(view.ComponentId);
    }

    private sealed class StaticDeskTranscriptService(DeskTranscript transcript) : IDeskTranscriptService
    {
        public int Calls { get; private set; }

        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(transcript);
        }
    }

    private sealed class RecordingOpenCodeClient(OpenCodeSessionTranscript? transcript = null) : IOpenCodeClient
    {
        public List<string> Sessions { get; } = [];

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
            if (Exception is not null)
            {
                return Task.FromException<OpenCodeSessionTranscript>(Exception);
            }

            return Task.FromResult(transcript ?? new OpenCodeSessionTranscript(sessionId, [], DateTimeOffset.UtcNow));
        }
    }
}

/// <summary>The MEETING room is decoration in the view and in the decision document.</summary>
public sealed class OfficeV2MeetingAcceptanceTests
{
    [Fact]
    public async Task MeetingRoom_IsLabelledDecoration_AndThePayloadCarriesNoMeetingState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<PixelOfficeView>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["SnapshotAt"] = OfficeTestSupport.Now,
                    ["LiveState"] = "live",
                    ["ProjectId"] = snapshot.ProjectId
                }));
            return output.ToHtmlString();
        });

        Assert.Contains("data-testid=\"office-room-legend\"", html);
        Assert.Contains("data-decoration=\"true\"", html);
        Assert.Contains("Rooms are decoration. Coordination happens in tasks and review.", html);
        Assert.Contains("data-testid=\"office-meeting-decoration\"", html);
        Assert.Contains("MEETING room: Decoration.", WebUtility.HtmlDecode(html));

        Assert.True(OfficeFloor.MeetingRoom.Decoration);
        Assert.Contains("Decoration", OfficeFloor.MeetingRoom.Note);
        Assert.DoesNotContain("meetingId", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("attendee", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MeetingDecision_DocumentHasNoInventedMeetingClaim()
    {
        var doc = ReadRepoFile("docs/MEETING.md");

        Assert.Contains("AgentAtrium does not orchestrate meetings", doc);
        Assert.Contains("pixel floor is decoration", doc);
        Assert.Contains("There is no meeting entity", doc);
        Assert.Contains("Meeting room — decoration only. AgentAtrium does not schedule or record meetings.", doc);
        Assert.DoesNotContain("AgentAtrium schedules meetings", doc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AgentAtrium records meetings", doc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AgentAtrium lists meetings", doc, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = Path.Combine(directory!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected repository file {relativePath} at {path}.");
        return File.ReadAllText(path);
    }
}
