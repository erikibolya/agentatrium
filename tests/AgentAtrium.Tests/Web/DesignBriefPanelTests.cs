using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// DS-17: the brief is an editable draft only; after approval the same task shows a read-only brief
/// and the approve/save controls are gone. The panel talks to the real service contract.
/// </summary>
public sealed class DesignBriefPanelTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TaskId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid StudyId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Actor = Guid.Parse("44444444-4444-4444-8444-444444444444");

    [Fact]
    public async Task Draft_AsAdmin_ShowsAnEditableBriefAndTheApproveAction()
    {
        var service = new RecordingDesignService(DraftStudy());
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<DesignBriefPanel>(Parameters());

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"design-brief-panel\"", html);
        Assert.Contains("data-design-status=\"Draft\"", html);
        Assert.Contains("data-testid=\"design-brief-input\"", html);
        Assert.Contains("data-testid=\"design-brief-save\"", html);
        Assert.Contains("data-testid=\"design-brief-approve\"", html);
        Assert.Contains("Approve brief and generate", html);
        Assert.DoesNotContain("data-testid=\"design-brief-readonly\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "design-brief-input",
            "onchange",
            new ChangeEventArgs { Value = "A tighter queue rail." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            component.ComponentId,
            "design-brief-save"));

        Assert.Equal(1, service.UpdateCalls);
        Assert.Equal("A tighter queue rail.", service.LastBrief);
        Assert.Contains("data-testid=\"design-brief-message\"", renderer.GetHtml(component.ComponentId));
    }

    [Fact]
    public async Task ApprovedBrief_IsReadOnlyAndHasNoEditControls()
    {
        var service = new RecordingDesignService(ApprovedStudy());
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<DesignBriefPanel>(Parameters());

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-design-status=\"BriefApproved\"", html);
        Assert.Contains("data-testid=\"design-brief-readonly\"", html);
        Assert.Contains("data-testid=\"design-brief-readonly-notice\"", html);
        Assert.Contains("A denser board built from the real components.", html);
        Assert.DoesNotContain("data-testid=\"design-brief-input\"", html);
        Assert.DoesNotContain("data-testid=\"design-brief-save\"", html);
        Assert.DoesNotContain("data-testid=\"design-brief-approve\"", html);
    }

    [Fact]
    public async Task ApproveBrief_MovesTheSamePanelToReadOnly()
    {
        var service = new RecordingDesignService(DraftStudy());
        service.ApprovedResult = ApprovedStudy();
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<DesignBriefPanel>(Parameters());

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            component.ComponentId,
            "design-brief-approve"));

        Assert.Equal(1, service.ApproveCalls);
        Assert.Equal(StudyId, service.LastStudyId);

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-design-status=\"BriefApproved\"", html);
        Assert.Contains("data-testid=\"design-brief-readonly\"", html);
        Assert.DoesNotContain("data-testid=\"design-brief-input\"", html);
        Assert.DoesNotContain("data-testid=\"design-brief-approve\"", html);
    }

    private static ComponentTestRenderer CreateRenderer(IDesignService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private static ParameterView Parameters() =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(DesignBriefPanel.ProjectId)] = ProjectId,
            [nameof(DesignBriefPanel.TaskId)] = TaskId,
            [nameof(DesignBriefPanel.CanManage)] = true,
            [nameof(DesignBriefPanel.OnChanged)] = EventCallback.Empty
        });

    private static DesignStudyView DraftStudy() => new(
        StudyId,
        ProjectId,
        TaskId,
        "Compact board study",
        "A denser board built from the real components.",
        DesignStudyStatus.Draft,
        1,
        3,
        3,
        null,
        null,
        null,
        null,
        null,
        "blazor-static",
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow);

    private static DesignStudyView ApprovedStudy() => DraftStudy() with
    {
        Status = DesignStudyStatus.BriefApproved,
        BriefApprovedAt = DateTimeOffset.UtcNow,
        BriefApprovedBy = Actor
    };

    private sealed class RecordingDesignService(DesignStudyView initial) : IDesignService
    {
        private DesignStudyView _study = initial;

        public int UpdateCalls { get; private set; }
        public int ApproveCalls { get; private set; }
        public string? LastBrief { get; private set; }
        public Guid? LastStudyId { get; private set; }
        public DesignStudyView? ApprovedResult { get; set; }

        public Task<DesignStudyView?> GetAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_study);

        public Task<DesignStudyView?> GetByTaskAsync(
            Guid projectId,
            Guid taskId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_study);

        public Task<DesignOperationResult> UpdateBriefAsync(
            Guid projectId,
            Guid studyId,
            string brief,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            LastBrief = brief;
            LastStudyId = studyId;
            _study = _study with { Brief = brief };
            return Task.FromResult(DesignOperationResult.Ok(_study));
        }

        public Task<DesignOperationResult> ApproveBriefAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            ApproveCalls++;
            LastStudyId = studyId;
            _study = ApprovedResult ?? _study;
            return Task.FromResult(DesignOperationResult.Ok(_study));
        }

        public Task<DesignOperationResult> CreateAsync(
            Guid projectId,
            DesignCreateInput input,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> RequestRevisionAsync(
            Guid projectId,
            Guid studyId,
            string? note,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> RejectAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> CancelAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> AddVariantAsync(
            Guid projectId,
            Guid studyId,
            DesignVariantInput input,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> ApproveVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DesignListItem>> ListAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignStudioView?> GetStudioAsync(
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> AddCommentAsync(
            Guid projectId,
            Guid studyId,
            string body,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
