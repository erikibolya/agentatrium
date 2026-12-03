#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The desk close-up renders only the transcript the service returned. It distinguishes live,
/// offline, paused, error, no-run and no-session states, renders real parts and images, and
/// stops its bounded poll on back and dispose.
/// </summary>
public sealed class DeskViewRenderingTests
{
    [Fact]
    public async Task ReadyTranscript_RendersReasoningToolMessagesAndRealImages()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var transcript = ReadyTranscript(
            agent.Id,
            new DeskTranscriptMessage(
                "msg_user",
                OpenCodeTranscriptRole.User,
                "Build the desk",
                OfficeTestSupport.Now,
                [Part(OpenCodeTranscriptPartKind.Text, "Please build the desk.")]),
            new DeskTranscriptMessage(
                "msg_assistant",
                OpenCodeTranscriptRole.Assistant,
                "Implemented",
                OfficeTestSupport.Now.AddSeconds(1),
                [
                    Part(OpenCodeTranscriptPartKind.Reasoning, "Inspect the persisted run first."),
                    new DeskTranscriptPart(
                        OpenCodeTranscriptPartKind.Tool,
                        "dotnet test AgentAtrium.slnx",
                        "bash",
                        "completed"),
                    Part(OpenCodeTranscriptPartKind.Text, "The desk transcript is wired."),
                    new DeskTranscriptPart(
                        OpenCodeTranscriptPartKind.Image,
                        Url: "https://example.test/generated-desk.png",
                        IsAvailable: true),
                    new DeskTranscriptPart(
                        OpenCodeTranscriptPartKind.Image,
                        "Generated image unavailable: the OpenCode part has no URL or path.",
                        IsAvailable: false)
                ]));
        var service = new FakeDeskTranscriptService(transcript);

        await using var host = await DeskHost.StartAsync(snapshot, agent, service, TimeSpan.Zero);

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"live\"", StringComparison.Ordinal));

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"desk-view\"", html);
        Assert.Contains("data-desk-action=\"back-to-office\"", html);
        Assert.Contains("Back to office", rendered);
        Assert.Contains("data-testid=\"desk-monitor\"", html);
        Assert.Contains("data-testid=\"desk-transcript\"", html);
        Assert.Contains("data-testid=\"desk-live\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains(">You<", rendered);
        Assert.Contains(">Agent<", rendered);
        Assert.Contains("Please build the desk.", rendered);
        Assert.Contains("Thinking", rendered);
        Assert.Contains("Inspect the persisted run first.", rendered);
        Assert.Contains("data-tool-name=\"bash\"", html);
        Assert.Contains("data-tool-status=\"completed\"", html);
        Assert.Contains("dotnet test AgentAtrium.slnx", rendered);
        Assert.Contains("The desk transcript is wired.", rendered);
        Assert.Contains("data-image-state=\"available\"", html);
        Assert.Contains("src=\"https://example.test/generated-desk.png\"", html);
        Assert.Contains("data-image-state=\"unavailable\"", html);
        Assert.Contains("Generated image unavailable", rendered);
        Assert.Contains("data-testid=\"desk-run\"", html);
        Assert.Contains("AgentAtrium", rendered);
        Assert.Contains("dev", rendered);
        Assert.DoesNotContain("Demo", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Leaderboard", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OfflineOpenCode_ShowsOfflineAndReadsNoSession()
    {
        var online = OfficeTestSupport.CreateSnapshot();
        var snapshot = online with { OpenCode = new OpenCodeHealth(false, null, "connection refused") };
        var service = new FakeDeskTranscriptService(ReadyTranscript(snapshot.Agents[0].Id));

        await using var host = await DeskHost.StartAsync(snapshot, snapshot.Agents[0], service, TimeSpan.FromMilliseconds(20));

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"offline\"", StringComparison.Ordinal));

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-live=\"offline\"", host.Html);
        Assert.Contains("OpenCode offline", rendered);
        Assert.Contains("No transcript is read while OpenCode is offline.", rendered);
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task PausedBoard_ShowsPausedAndKeepsTheLastTranscript()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var service = new FakeDeskTranscriptService(ReadyTranscript(snapshot.Agents[0].Id));

        await using var host = await DeskHost.StartAsync(
            snapshot,
            snapshot.Agents[0],
            service,
            TimeSpan.Zero,
            liveState: "paused");

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"live\"", StringComparison.Ordinal));

        Assert.Contains("data-desk-banner=\"paused\"", host.Html);
        Assert.Contains("data-live=\"paused\"", host.Html);
        Assert.DoesNotContain("data-live=\"live\"", host.Html);
        Assert.Contains("transcript may be stale", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task NoSession_ShowsAnExplicitNoSessionState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService(DeskTranscript.NoSession(
            agent.Id,
            Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"),
            2,
            RunStatus.Running,
            "Desk task",
            OfficeTestSupport.Now.AddMinutes(-2),
            null,
            "ses_unknown",
            "OpenCode no longer knows session 'ses_unknown'."));

        await using var host = await DeskHost.StartAsync(snapshot, agent, service, TimeSpan.Zero);

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"no-session\"", StringComparison.Ordinal));

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("No session", rendered);
        Assert.Contains("OpenCode no longer knows session", rendered);
        Assert.Contains("ses_unknown", rendered);
    }

    [Fact]
    public async Task NoRun_ShowsAnExplicitNoRunState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService(DeskTranscript.NoRun(
            agent.Id,
            "No active persisted run for this agent."));

        await using var host = await DeskHost.StartAsync(snapshot, agent, service, TimeSpan.Zero);

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"no-run\"", StringComparison.Ordinal));

        Assert.Contains("No active run", WebUtility.HtmlDecode(host.Html));
        Assert.Contains("No active persisted run for this agent.", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task SessionError_ShowsTheErrorState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService(new DeskTranscript(
            agent.Id,
            DeskTranscriptState.Error,
            Message: "OpenCode returned an unreadable transcript."));

        await using var host = await DeskHost.StartAsync(snapshot, agent, service, TimeSpan.Zero);

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"error\"", StringComparison.Ordinal));

        Assert.Contains("data-live=\"error\"", host.Html);
        Assert.Contains("OpenCode error", WebUtility.HtmlDecode(host.Html));
        Assert.Contains("OpenCode returned an unreadable transcript.", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task ThrownServiceFailure_ShowsTheErrorStateWithoutFakeContent()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService
        {
            Exception = new InvalidOperationException("Postgres went away")
        };

        await using var host = await DeskHost.StartAsync(snapshot, agent, service, TimeSpan.Zero);

        await host.WaitForAsync(html => html.Contains("data-desk-state=\"error\"", StringComparison.Ordinal));

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("Transcript error", rendered);
        Assert.Contains("Postgres went away", rendered);
        Assert.DoesNotContain("data-testid=\"desk-transcript-messages\"", host.Html);
    }

    [Fact]
    public async Task Polling_StopsWhenBackIsClicked()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService(ReadyTranscript(agent.Id));
        var backCalled = false;

        await using var host = await DeskHost.StartAsync(
            snapshot,
            agent,
            service,
            TimeSpan.FromMilliseconds(30),
            onBack: EventCallback.Factory.Create(this, () => { backCalled = true; }));

        await BoundedWait.UntilAsync(() => service.Calls >= 2, "the desk poll to run twice");

        await host.InvokeAsync(() => host.View.Component.BackAsync());

        Assert.True(backCalled);
        await Task.Delay(120);
        var afterBack = service.Calls;
        await Task.Delay(200);

        Assert.Equal(afterBack, service.Calls);
    }

    [Fact]
    public async Task Polling_StopsWhenTheDeskIsDisposed()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var agent = snapshot.Agents[0];
        var service = new FakeDeskTranscriptService(ReadyTranscript(agent.Id));

        await using var host = await DeskHost.StartAsync(
            snapshot,
            agent,
            service,
            TimeSpan.FromMilliseconds(30));

        await BoundedWait.UntilAsync(() => service.Calls >= 2, "the desk poll to run twice");

        await host.InvokeAsync(() => host.View.Component.DisposeAsync().AsTask());

        await Task.Delay(120);
        var afterDispose = service.Calls;
        await Task.Delay(200);

        Assert.Equal(afterDispose, service.Calls);
    }

    private static DeskTranscript ReadyTranscript(Guid agentId, params DeskTranscriptMessage[] messages) => new(
        agentId,
        DeskTranscriptState.Ready,
        Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"),
        1,
        RunStatus.Running,
        "Desk task",
        "ses_desk",
        OfficeTestSupport.Now.AddMinutes(-2),
        null,
        messages,
        LoadedAt: OfficeTestSupport.Now);

    private static DeskTranscriptPart Part(OpenCodeTranscriptPartKind kind, string text) =>
        new(kind, text);

    private sealed class FakeDeskTranscriptService(DeskTranscript? transcript = null) : IDeskTranscriptService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Exception? Exception { get; init; }

        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            if (Exception is not null)
            {
                return Task.FromException<DeskTranscript>(Exception);
            }

            return Task.FromResult(transcript ?? DeskTranscript.NoRun(agentId, "No active run."));
        }
    }

    private sealed class DeskHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;

        private DeskHost(ServiceProvider provider, ComponentTestRenderer renderer, RenderedComponent<DeskView> view)
        {
            _provider = provider;
            _renderer = renderer;
            View = view;
        }

        public RenderedComponent<DeskView> View { get; }

        public string Html => _renderer.GetHtml(View.ComponentId);

        public static async Task<DeskHost> StartAsync(
            DashboardSnapshot snapshot,
            AgentCard agent,
            IDeskTranscriptService service,
            TimeSpan pollInterval,
            EventCallback onBack = default,
            string liveState = "live")
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(service);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Agent"] = agent,
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = liveState,
                ["PollInterval"] = pollInterval,
                ["OnBack"] = onBack
            });

            var view = await renderer.RenderAsync<DeskView>(parameters);
            return new DeskHost(provider, renderer, view);
        }

        public Task WaitForAsync(Func<string, bool> condition) =>
            BoundedWait.UntilAsync(() => condition(Html), "the expected desk markup");

        public async Task InvokeAsync(Func<Task> action)
        {
            await _renderer.Dispatcher.InvokeAsync(action);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
