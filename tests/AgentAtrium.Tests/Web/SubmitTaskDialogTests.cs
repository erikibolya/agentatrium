using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the member task form and submits it through the same ITaskService the HTTP surface
/// uses. The project is the parent's active project parameter; the form has no project field.
/// </summary>
public sealed class SubmitTaskDialogTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid RoleId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid TaskId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task Form_SubmitsTheActiveProjectAndTheFieldsThroughTheTaskService()
    {
        var service = new RecordingTaskService();
        await using var renderer = CreateRenderer(service);
        Guid? created = null;
        var component = await renderer.RenderAsync<SubmitTaskDialog>(Parameters(
            EventCallback.Factory.Create<Guid>(this, id => created = id)));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"submit-task-modal\"", html);
        Assert.Contains("data-testid=\"submit-task-title\"", html);
        Assert.Contains("data-testid=\"submit-task-description\"", html);
        Assert.Contains("data-testid=\"submit-task-acceptance\"", html);
        Assert.Contains("data-testid=\"submit-task-role\"", html);
        Assert.Contains("data-testid=\"submit-task-priority\"", html);
        Assert.Contains("data-testid=\"submit-task-budget\"", html);
        Assert.DoesNotContain("name=\"projectId\"", html, StringComparison.OrdinalIgnoreCase);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-title",
            "onchange",
            new ChangeEventArgs { Value = "Member task" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-description",
            "onchange",
            new ChangeEventArgs { Value = "A member submits this directly." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-acceptance",
            "onchange",
            new ChangeEventArgs { Value = "The row is queued with the member as creator." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-budget",
            "onchange",
            new ChangeEventArgs { Value = "3.50" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-send",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(1, service.Calls);
        Assert.Equal(ProjectId, service.ProjectId);
        Assert.Equal("Member task", service.Input!.Title);
        Assert.Equal("A member submits this directly.", service.Input.Description);
        Assert.Equal("The row is queued with the member as creator.", service.Input.AcceptanceCriteria);
        Assert.Equal(RoleId, service.Input.RoleId);
        Assert.Equal(2, service.Input.Priority);
        Assert.Equal(3.50m, service.Input.BudgetUsd);
        Assert.False(service.Input.VisualChange);
        Assert.Equal(TaskId, created);
    }

    [Fact]
    public async Task VisualChangeCheckbox_SubmitsTheOptInThroughTheSameTaskService()
    {
        var service = new RecordingTaskService();
        await using var renderer = CreateRenderer(service);
        var component = await renderer.RenderAsync<SubmitTaskDialog>(
            Parameters(EventCallback.Factory.Create<Guid>(this, _ => { })));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"submit-task-visual-change\"", html);
        Assert.Contains("Visual change", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-title",
            "onchange",
            new ChangeEventArgs { Value = "Denser board" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-description",
            "onchange",
            new ChangeEventArgs { Value = "Make the queue rail denser." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-acceptance",
            "onchange",
            new ChangeEventArgs { Value = "A human approves a variant." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "submit-task-visual-change",
            "onchange",
            new ChangeEventArgs { Value = true }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            component.ComponentId,
            "submit-task-send"));

        Assert.Equal(1, service.Calls);
        Assert.True(service.Input!.VisualChange);
        Assert.Equal("Denser board", service.Input.Title);
    }

    private static ComponentTestRenderer CreateRenderer(ITaskService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private static ParameterView Parameters(EventCallback<Guid> onCreated) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(SubmitTaskDialog.ProjectId)] = ProjectId,
            [nameof(SubmitTaskDialog.OnClose)] = EventCallback.Empty,
            [nameof(SubmitTaskDialog.OnCreated)] = onCreated
        });

    private sealed class RecordingTaskService : ITaskService
    {
        public int Calls { get; private set; }
        public Guid ProjectId { get; private set; }
        public TaskCreateInput? Input { get; private set; }

        public Task<TaskFormOptions> GetFormAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskFormOptions(
                [new TaskRoleOption(RoleId, "Programmer", "Milo")]));

        public Task<TaskCreateResult> CreateAsync(
            Guid projectId,
            TaskCreateInput input,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            ProjectId = projectId;
            Input = input;
            return Task.FromResult(TaskCreateResult.Created(TaskId));
        }

        public Task<TaskReadResult?> GetAsync(
            Guid projectId,
            Guid taskId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<TaskReadResult?>(null);

        public Task<TaskPriorityResult> UpdatePriorityAsync(
            Guid projectId,
            Guid taskId,
            int priority,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(TaskPriorityResult.NotFound());
    }
}
