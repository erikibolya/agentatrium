using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The shared project panel renders the durable batch state (policy, pending count/age, waiting
/// reason/next trigger) and the explicit Publish now control. Clicking it invokes the host action
/// with the current project id; the settings page covers the same state and persistence.
/// </summary>
public sealed class PublishPolicyRenderingTests
{
    [Fact]
    public async Task SharedPanel_RendersBatchStateAndPublishNow_AndInvokesTheHostAction()
    {
        var projectId = Guid.Parse("99999999-9999-4999-8999-999999999999");
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var oldest = now.AddMinutes(-17);
        var snapshot = OfficeTestSupport.CreateSnapshot(projectId) with
        {
            ProjectSync = new ProjectSyncReport(
                projectId,
                Guid.Parse("88888888-8888-4888-8888-888888888888"),
                ProjectSyncState.Batching,
                "Rapid batch is waiting: 2/5 unpublished commit(s).",
                now,
                new ProjectCheckoutStatus(
                    ProjectCheckoutState.Ready,
                    "dev",
                    "dev",
                    "1111111111111111111111111111111111111111",
                    "refs/remotes/origin/dev",
                    "2222222222222222222222222222222222222222",
                    2,
                    0,
                    null,
                    oldest)
                {
                },
                Branch: "chore/auto-sync-old",
                CommitSha: "1111111111111111111111111111111111111111",
                PullRequestUrl: "https://example.test/pr/55",
                PublishPolicy: PublishPolicy.Rapid,
                PendingCommitCount: 2,
                OldestPendingCommitAt: oldest,
                WaitingReason: "Rapid batch is waiting: 2/5 unpublished commit(s).",
                NextTriggerAt: oldest.AddMinutes(60))
        };

        Guid? clickedProject = null;
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = projectId,
                ["CanManage"] = true,
                ["OnPublishNow"] = EventCallback.Factory.Create<Guid>(
                    new object(),
                    id =>
                    {
                        clickedProject = id;
                        return Task.CompletedTask;
                    })
            }));

        var html = renderer.GetHtml(component.ComponentId);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"project-sync-batch\"", html);
        Assert.Contains("data-publish-policy=\"Rapid\"", html);
        Assert.Contains("data-testid=\"project-sync-policy\"", rendered);
        Assert.Contains("Publish policy: Rapid", rendered);
        Assert.Contains("data-testid=\"project-sync-pending\"", rendered);
        Assert.Contains("data-pending=\"2\"", html);
        Assert.Contains("2 unpublished", rendered);
        Assert.Contains("oldest 17 min old", rendered);
        Assert.Contains("data-testid=\"project-sync-next\"", rendered);
        Assert.Contains("Rapid batch is waiting: 2/5 unpublished commit(s).", rendered);
        Assert.Contains("data-testid=\"project-sync-publish-now\"", rendered);
        Assert.Contains("Publish now", rendered);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "project-sync-publish-now",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(projectId, clickedProject);
    }

    [Fact]
    public async Task SharedPanel_WithoutHostCallback_DoesNotInventAPublishAction()
    {
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var snapshot = OfficeTestSupport.CreateSnapshot(Guid.NewGuid()) with
        {
            ProjectSync = new ProjectSyncReport(
                Guid.Parse("99999999-9999-4999-8999-999999999999"),
                null,
                ProjectSyncState.Batching,
                "Waiting for batch.",
                now,
                PublishPolicy: PublishPolicy.Rapid,
                PendingCommitCount: 1,
                OldestPendingCommitAt: now.AddMinutes(-3))
        };
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId
            }));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-sync-publish-now\"", html);
        Assert.Contains("data-testid=\"project-sync-pending\"", html);
        Assert.Contains("data-publish-policy=\"Rapid\"", html);
    }
}
