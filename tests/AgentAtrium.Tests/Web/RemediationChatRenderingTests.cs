using System.Net;
using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The resolve dialog's remediation chat is a real conversation path: it opens from the failure
/// dialog, shows the seeded context, sends and renders persisted messages, stops and replaces the
/// conversation, reports forbidden/expired states and hands the agreed text to the resolution.
/// It is read-only: the rendered panel exposes no edit, shell, task or retry control.
/// </summary>
public sealed class RemediationChatRenderingTests
{
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid TaskId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid RunId = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 18, 30, 0, TimeSpan.Zero);
    private const string AgentAnswer = "Add the null guard in src/Parser.cs:42 and rerun the parser test.";

    [Fact]
    public async Task Dialog_OpenChat_RendersTheSeededContextSendsAndHandsTheAnswerToTheResolution()
    {
        var chat = BuildChat(
            RemediationChatStatus.Active,
            Context("Acceptance criteria: the parser test passes."));
        var service = new FakeRemediationChatService(chat);
        var retry = new List<TaskResolutionRequest>();
        await using var host = await DialogHost.StartAsync(service, retry);

        await host.ClickAsync("resolve-open-chat");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        Assert.Contains("data-testid=\"remediation-chat\"", html);
        Assert.Contains("data-task-id=\"" + TaskId + "\"", html);
        Assert.Contains("data-run-id=\"" + RunId + "\"", html);
        Assert.Contains("data-testid=\"remediation-chat-context\"", html);
        Assert.Contains("Acceptance criteria: the parser test passes.", rendered);
        Assert.Contains("data-testid=\"remediation-chat-readonly\"", html);
        Assert.Contains("cannot edit files", rendered);
        Assert.Contains("data-testid=\"remediation-chat-input\"", html);
        Assert.Contains("data-testid=\"remediation-chat-send\"", html);
        Assert.Contains("data-testid=\"remediation-chat-stop\"", html);
        Assert.Contains("data-testid=\"remediation-chat-new\"", html);
        // No error or handoff notice before an exchange.
        Assert.DoesNotContain("data-testid=\"remediation-chat-error\"", html);
        Assert.DoesNotContain("data-testid=\"remediation-chat-guidance-handoff\"", html);

        // The conversation surface has no mutation control at all.
        Assert.DoesNotContain("remediation-chat-edit", html);
        Assert.DoesNotContain("remediation-chat-shell", html);
        Assert.DoesNotContain("remediation-chat-retry", html);
        Assert.DoesNotContain("remediation-chat-approve", html);

        await host.ChangeAsync("remediation-chat-input", "What should change first?");
        await host.ClickAsync("remediation-chat-send");

        html = host.Html;
        rendered = WebUtility.HtmlDecode(html);
        Assert.Equal(["What should change first?"], service.SentMessages);
        Assert.Contains("data-testid=\"remediation-chat-message\"", html);
        Assert.Contains("data-author=\"Human\"", html);
        Assert.Contains("What should change first?", rendered);
        Assert.Contains("data-author=\"Agent\"", html);
        Assert.Contains(AgentAnswer, rendered);
        Assert.Contains("<time datetime=", html);

        await host.ClickAsync("remediation-chat-use-guidance");

        Assert.Equal(AgentAnswer, host.Dialog.Guidance);
        Assert.Contains("data-testid=\"remediation-chat-guidance-handoff\"", host.Html);

        await host.ClickAsync("resolve-dialog-confirm");

        var request = Assert.Single(retry);
        Assert.Equal(TaskId, request.Task.Id);
        Assert.Equal(AgentAnswer, request.Guidance);
    }

    [Fact]
    public async Task Dialog_UseGuidance_TruncatesAnOverLongAgentAnswerToTheGuidanceLimit()
    {
        var longAnswer = string.Concat(Enumerable.Repeat("Add the null guard in src/Parser.cs. ", 40));
        Assert.True(longAnswer.Length > ResolveBlockedTaskDialog.MaxGuidanceChars);
        var chat = BuildChat(
            RemediationChatStatus.Active,
            Context("Acceptance criteria: the parser test passes."));
        var service = new FakeRemediationChatService(chat)
        {
            SendResult = RemediationChatResult.Ok(chat with
            {
                Messages =
                [
                    .. chat.Messages,
                    new RemediationChatMessageView(
                        Guid.CreateVersion7(),
                        RemediationChatAuthor.Human,
                        RemediationChatMessageKind.Message,
                        "How do we fix it?",
                        Now,
                        TaskId,
                        RunId),
                    new RemediationChatMessageView(
                        Guid.CreateVersion7(),
                        RemediationChatAuthor.Agent,
                        RemediationChatMessageKind.Message,
                        longAnswer,
                        Now,
                        TaskId,
                        RunId)
                ]
            })
        };
        var retry = new List<TaskResolutionRequest>();
        await using var host = await DialogHost.StartAsync(service, retry);

        await host.ClickAsync("resolve-open-chat");
        await host.ChangeAsync("remediation-chat-input", "How do we fix it?");
        await host.ClickAsync("remediation-chat-send");
        await host.ClickAsync("remediation-chat-use-guidance");

        // The copied answer is capped to the guidance field's own limit, and the handoff says so.
        Assert.Equal(ResolveBlockedTaskDialog.MaxGuidanceChars, host.Dialog.Guidance.Length);
        Assert.Equal(
            longAnswer[..ResolveBlockedTaskDialog.MaxGuidanceChars],
            host.Dialog.Guidance);
        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"remediation-chat-guidance-handoff\"", host.Html);
        Assert.Contains("only the first 1000 characters", rendered);

        // The resolution accepts the capped guidance instead of rejecting it as too long.
        await host.ClickAsync("resolve-dialog-confirm");
        Assert.DoesNotContain("data-testid=\"resolve-guidance-error\"", host.Html);
        var request = Assert.Single(retry);
        Assert.Equal(ResolveBlockedTaskDialog.MaxGuidanceChars, request.Guidance?.Length);
    }

    [Fact]
    public async Task Dialog_WhenTheChatLaneIsWaiting_ShowsTheWaitingStateAndDisablesSend()
    {
        var chat = BuildChat(
            RemediationChatStatus.Waiting,
            Context("Acceptance criteria: the parser test passes."));
        var service = new FakeRemediationChatService(chat);
        await using var host = await DialogHost.StartAsync(service, []);

        await host.ClickAsync("resolve-open-chat");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        Assert.Contains("data-status=\"Waiting\"", html);
        Assert.Contains("data-testid=\"remediation-chat-waiting\"", html);
        Assert.Contains("does not take a builder or reviewer slot", rendered);
        Assert.Contains("data-testid=\"remediation-chat-input\"", html);
        Assert.Contains("disabled", html);
        Assert.Empty(service.SentMessages);
    }

    [Fact]
    public async Task Dialog_WhileTheSendIsInFlight_ShowsWaitingAndDisablesSend()
    {
        var chat = BuildChat(
            RemediationChatStatus.Active,
            Context("Acceptance criteria: the parser test passes."));
        var service = new FakeRemediationChatService(chat)
        {
            SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var host = await DialogHost.StartAsync(service, []);

        await host.ClickAsync("resolve-open-chat");
        await host.ChangeAsync("remediation-chat-input", "What should change first?");

        // Start the real click handler; it remains in flight while the fake agent is gated.
        var send = host.ClickAsync("remediation-chat-send");
        await service.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-status=\"Waiting\"", StringComparison.Ordinal),
            "the waiting chat status");

        var html = host.Html;
        Assert.Contains("data-testid=\"remediation-chat-waiting\"", html);
        Assert.Contains("data-testid=\"remediation-chat-input\"", html);
        Assert.Contains("disabled", html);

        service.SendGate.TrySetResult();
        await send.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("data-status=\"Active\"", host.Html);
    }

    [Fact]
    public async Task Dialog_StopAndNewConversation_KeepTheTaskAndReplaceTheChat()
    {
        var active = BuildChat(
            RemediationChatStatus.Active,
            Context("Acceptance criteria: the parser test passes."));
        var closed = active with
        {
            Status = RemediationChatStatus.Closed,
            ClosedAt = Now,
            Messages =
            [
                .. active.Messages,
                SystemNotice("Conversation stopped by the human. The task was not changed.")
            ]
        };
        var replacement = BuildChat(
            RemediationChatStatus.Active,
            [Context("Acceptance criteria: the parser test passes.")],
            chatId: Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd"));
        var service = new FakeRemediationChatService(active)
        {
            StopResult = RemediationChatResult.Ok(closed),
            NewResult = RemediationChatResult.Ok(replacement)
        };
        await using var host = await DialogHost.StartAsync(service, []);

        await host.ClickAsync("resolve-open-chat");
        var originalId = active.Id;
        Assert.Contains("data-chat-id=\"" + originalId + "\"", host.Html);

        await host.ClickAsync("remediation-chat-stop");

        Assert.Equal(1, service.StopCalls);
        Assert.Contains("data-testid=\"remediation-chat-closed\"", host.Html);
        Assert.Contains("data-testid=\"remediation-chat-message\"", host.Html);
        Assert.Contains("The task was not changed", WebUtility.HtmlDecode(host.Html));
        Assert.Contains("Blocked verify", WebUtility.HtmlDecode(host.Html));

        await host.ClickAsync("remediation-chat-new");

        Assert.Equal(1, service.NewCalls);
        Assert.Contains("data-chat-id=\"" + replacement.Id + "\"", host.Html);
        Assert.DoesNotContain("data-chat-id=\"" + originalId + "\"", host.Html);
        Assert.Contains("Blocked verify", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task Dialog_ForbiddenChat_ReportsTheErrorAndRendersNoConversation()
    {
        var service = new FakeRemediationChatService(
            BuildChat(RemediationChatStatus.Active, Context("secret")))
        {
            Lookup = RemediationChatLookup.Forbidden()
        };
        await using var host = await DialogHost.StartAsync(service, []);

        await host.ClickAsync("resolve-open-chat");

        var html = host.Html;
        Assert.Contains("data-testid=\"resolve-chat-error\"", html);
        Assert.Contains("do not have access to this project", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("data-testid=\"remediation-chat\"", html);
    }

    private static RemediationChatView BuildChat(
        RemediationChatStatus status,
        params RemediationChatMessageView[] messages) =>
        BuildChat(status, messages, Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"));

    private static RemediationChatView BuildChat(
        RemediationChatStatus status,
        IReadOnlyList<RemediationChatMessageView> messages,
        Guid? chatId = null) =>
        new(
            chatId ?? Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"),
            ProjectId,
            TaskId,
            RunId,
            status,
            "ses_chat_1",
            null,
            null,
            Now.AddMinutes(-5),
            Now,
            status == RemediationChatStatus.Closed ? Now : null,
            messages,
            HasRun: true);

    private static RemediationChatMessageView Context(string content) =>
        new(
            Guid.CreateVersion7(),
            RemediationChatAuthor.System,
            RemediationChatMessageKind.Context,
            content,
            Now.AddMinutes(-5),
            TaskId,
            RunId);

    private static RemediationChatMessageView SystemNotice(string content) =>
        new(
            Guid.CreateVersion7(),
            RemediationChatAuthor.System,
            RemediationChatMessageKind.Notice,
            content,
            Now,
            TaskId,
            RunId);

    private static TaskCard BuildTask() =>
        new(
            TaskId,
            "Blocked verify",
            "Programmer",
            WorkItemStatus.Blocked,
            1,
            "Milo",
            "MI",
            "#67e8f9",
            Now.AddMinutes(-30),
            "The task stopped at the verify gate.",
            Now.AddHours(-2),
            LatestRun: null,
            StopReason: TaskStopReason.VerifyFailed,
            StopDetail: "Attempt 3 of 3 ended Failed (VerifyFailed).",
            AgentAttempts: 3,
            MaxAttempts: 3);

    private sealed class FakeRemediationChatService(RemediationChatView chat)
        : IRemediationChatService
    {
        public RemediationChatLookup Lookup { get; set; } =
            RemediationChatLookup.Found(chat);

        public RemediationChatResult SendResult { get; set; } =
            RemediationChatResult.Ok(chat with
            {
                Messages =
                [
                    .. chat.Messages,
                    new RemediationChatMessageView(
                        Guid.CreateVersion7(),
                        RemediationChatAuthor.Human,
                        RemediationChatMessageKind.Message,
                        "What should change first?",
                        Now,
                        TaskId,
                        RunId),
                    new RemediationChatMessageView(
                        Guid.CreateVersion7(),
                        RemediationChatAuthor.Agent,
                        RemediationChatMessageKind.Message,
                        AgentAnswer,
                        Now,
                        TaskId,
                        RunId)
                ]
            });

        public RemediationChatResult StopResult { get; set; } =
            RemediationChatResult.Ok(chat);

        public RemediationChatResult NewResult { get; set; } =
            RemediationChatResult.Ok(chat);

        public List<string> SentMessages { get; } = [];
        public int StopCalls { get; private set; }
        public int NewCalls { get; private set; }
        public TaskCompletionSource? SendGate { get; set; }
        public TaskCompletionSource SendEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RemediationChatLookup> GetOrCreateAsync(
            Guid taskId,
            Guid projectId,
            FailureViewer viewer,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Lookup);

        public Task<RemediationChatResult> StartNewAsync(
            Guid taskId,
            Guid projectId,
            FailureViewer viewer,
            CancellationToken cancellationToken = default)
        {
            NewCalls++;
            return Task.FromResult(NewResult);
        }

        public async Task<RemediationChatResult> SendAsync(
            Guid chatId,
            Guid projectId,
            FailureViewer viewer,
            string message,
            CancellationToken cancellationToken = default)
        {
            SentMessages.Add(message);
            SendEntered.TrySetResult();
            if (SendGate is not null)
            {
                await SendGate.Task.WaitAsync(cancellationToken);
            }

            return SendResult;
        }

        public Task<RemediationChatResult> StopAsync(
            Guid chatId,
            Guid projectId,
            FailureViewer viewer,
            CancellationToken cancellationToken = default)
        {
            StopCalls++;
            return Task.FromResult(StopResult);
        }
    }

    private sealed class DialogHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<ResolveBlockedTaskDialog> _dialog;

        private DialogHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<ResolveBlockedTaskDialog> dialog)
        {
            _provider = provider;
            _renderer = renderer;
            _dialog = dialog;
        }

        public ResolveBlockedTaskDialog Dialog => _dialog.Component;

        public string Html => _renderer.GetHtml(_dialog.ComponentId);

        public static async Task<DialogHost> StartAsync(
            IRemediationChatService service,
            List<TaskResolutionRequest> retries)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(
                new TestWebHostEnvironment());
            services.AddSingleton(service);
            services.AddSingleton<IFailureViewerAccess, LocalAdminFailureViewerAccess>();
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = BuildTask(),
                ["ProjectId"] = ProjectId,
                ["Explanation"] = null,
                ["Busy"] = false,
                ["Error"] = null,
                ["OnResolve"] = EventCallback.Factory.Create<TaskResolutionRequest>(
                    new object(),
                    request => retries.Add(request)),
                ["OnClose"] = EventCallback.Factory.Create(
                    new object(),
                    () => { })
            });

            var dialog = await renderer.RenderAsync<ResolveBlockedTaskDialog>(parameters);
            return new DialogHost(provider, renderer, dialog);
        }

        public Task ChangeAsync(string testId, string value) =>
            _renderer.DispatchEventAsync(
                _dialog.ComponentId,
                "data-testid",
                testId,
                "onchange",
                new ChangeEventArgs { Value = value });

        public async Task ClickAsync(string testId) =>
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var nextRender = _renderer.NextRenderAsync();
                await _renderer.ClickAsync(_dialog.ComponentId, testId);
                await nextRender.WaitAsync(TimeSpan.FromSeconds(5));
            });

        public ValueTask DisposeAsync()
        {
            _provider.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
