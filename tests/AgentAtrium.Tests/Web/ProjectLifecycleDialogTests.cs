using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Components.Projects;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The shared lifecycle dialog is rendered with a recording service. The assertions read the
/// actual rendered dialog tree: exact copy, required attributes, disabled buttons and the typed
/// refusal payload the service returned.
/// </summary>
public sealed class ProjectLifecycleDialogTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ReplacementId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid ArchivedId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task DeleteDialog_RendersTheDocumentedConsequencesAndStaysDisabledUntilNameAndReplacementMatch()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(4, 3, 2, 1, 2, 2, 1, 3, 4), ReplacementId)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed);
            var html = renderer.GetHtml(component.ComponentId);

            Assert.Contains("data-testid=\"project-delete-dialog\"", html);
            Assert.Contains("role=\"dialog\"", html);
            Assert.Contains("aria-modal=\"true\"", html);
            Assert.Contains("Delete \"Alpha\" permanently?", html);
            Assert.Contains("What will be removed", html);
            Assert.Contains("The project row, its settings, budget and loop state.", html);
            Assert.Contains("2 agents and their desks.", html);
            Assert.Contains("4 tasks, 3 runs, 2 run events and 1 review approvals.", html);
            Assert.Contains("2 worktrees under D:/worktrees/Alpha.", html);
            Assert.Contains("What will be kept", html);
            Assert.Contains("D:/repos/Alpha", html);
            Assert.Contains("data-testid=\"project-delete-name\"", html);
            Assert.Contains("data-testid=\"project-delete-name-hint\"", html);
            Assert.Contains("The project name is case-sensitive.", html);
            Assert.Contains("data-testid=\"project-delete-replacement\"", html);
            Assert.Contains("data-testid=\"project-delete-replacement-option\"", html);
            Assert.Contains("Beta (archived — will be restored)", html);
            Assert.Contains("Gamma (archived — will be restored)", html);
            Assert.Contains("data-archived=\"true\"", html);
            Assert.DoesNotContain("(active)", html);
            Assert.Contains("data-testid=\"project-delete-replacement-empty\"", html);
            Assert.Contains("Leave the atrium empty", html);
            Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
            Assert.Contains("Choose a replacement project, or choose Leave the atrium empty, before deleting.", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);
            Assert.Contains("data-testid=\"project-delete-cancel\"", html);

            await component.Component.SetNameAsync("alpha");
            html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-delete-name-error\"", html);
            Assert.Contains("The project name does not match.", html);
            Assert.Contains("aria-invalid=\"true\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.SetNameAsync("  Alpha  ");
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-name-error\"", html);
            Assert.DoesNotContain("aria-invalid=\"true\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.SelectReplacementAsync(ReplacementId);
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);
            Assert.True(component.Component.CanConfirm);

            await component.Component.ConfirmAsync();

            var call = Assert.Single(service.DeleteCalls);
            Assert.Equal(ProjectId, call.ProjectId);
            Assert.Equal("human", call.Actor);
            Assert.Equal("Alpha", call.Confirmation);
            Assert.Equal(ReplacementId, call.ReplacementProjectId);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Delete, outcome.Action);
            Assert.Equal(ProjectLifecycleError.None, outcome.Error);
            Assert.Equal(ReplacementId, outcome.ReplacementProjectId);
        }
    }

    [Fact]
    public async Task DeleteDialog_RequiresAnExplicitReplacementChoiceWhenTheProjectIsTheLastActiveOne()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(), null)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed);
            await component.Component.SetNameAsync("Alpha");

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.SelectReplacementAsync(null);
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            var call = Assert.Single(service.DeleteCalls);
            Assert.Null(call.ReplacementProjectId);
        }
    }

    [Fact]
    public async Task DeleteDialog_RendersTheActiveRunRefusalFromTheServiceResult()
    {
        const string detail = "Run 019a1b2c is Running for \"Fix login\". Stop the run and wait until it ends before archiving or deleting \"Alpha\".";
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(ProjectLifecycleError.ActiveRun, detail)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed, requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-blockers\"", html);
            Assert.Contains("data-testid=\"project-lifecycle-blocker\"", html);
            Assert.Contains("data-reason=\"active_run\"", html);
            Assert.Contains("Delete is blocked", html);
            Assert.Contains(detail, html);
            Assert.Contains(">Close<", html);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);
            Assert.Empty(completed);
        }
    }

    [Fact]
    public async Task DeleteDialog_EnterInTheNameFieldSendsOnlyWhenTheNameMatches()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(), null)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);

            await component.Component.SetNameAsync("alpha");
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
            Assert.Empty(service.DeleteCalls);
            Assert.Contains("data-testid=\"project-delete-name-error\"", renderer.GetHtml(component.ComponentId));

            await component.Component.SetNameAsync("Alpha");
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
            Assert.Single(service.DeleteCalls);
        }
    }

    [Fact]
    public async Task DeleteDialog_RendersTheFilesystemCleanupFailureAsATypedError()
    {
        const string detail = "Nothing was deleted from the database. Workspace cleanup reported: access denied.";
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(ProjectLifecycleError.CleanupFailed, detail)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-error\"", html);
            Assert.Contains("data-reason=\"cleanup_failed\"", html);
            Assert.Contains(detail, html);
        }
    }

    [Fact]
    public async Task ArchiveDialog_RendersReversibleCopyAndCallsTheServiceWithoutANameField()
    {
        var service = new RecordingLifecycleService
        {
            ArchiveResult = ProjectArchiveResult.Success(Counts(), DateTimeOffset.UtcNow)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var project = ProjectOption();
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(project, ProjectLifecycleDialogAction.Archive, [], requiresReplacement: false, completed));

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-archive-dialog\"", html);
            Assert.Contains("Archive \"Alpha\"?", html);
            Assert.Contains("What will be kept", html);
            Assert.Contains("The loop is stopped and no new work starts while the project is archived.", html);
            Assert.Contains("Keep project active", html);
            Assert.Contains("Archive project", html);
            Assert.DoesNotContain("data-testid=\"project-delete-name\"", html);
            Assert.DoesNotContain("data-testid=\"project-delete-replacement\"", html);
            Assert.Contains("data-testid=\"project-archive-cancel\" autofocus", html);
            Assert.DoesNotContain("data-testid=\"project-archive-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            Assert.Single(service.ArchiveCalls);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Archive, outcome.Action);
            Assert.Contains("archived", outcome.Message);
        }
    }

    [Fact]
    public async Task RestoreDialog_RendersTheRestoreContractAndCallsTheService()
    {
        var service = new RecordingLifecycleService
        {
            RestoreResult = ProjectRestoreResult.Success(DateTimeOffset.UtcNow)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var project = ProjectOption() with { ArchivedAt = DateTimeOffset.UtcNow };
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(project, ProjectLifecycleDialogAction.Restore, [], requiresReplacement: false, completed));

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-restore-dialog\"", html);
            Assert.Contains("Restore \"Alpha\"?", html);
            Assert.Contains("puts it back in the project switcher", html);
            Assert.Contains("Keep project archived", html);
            Assert.Contains("Restore project", html);
            Assert.Contains("data-testid=\"project-restore-cancel\" autofocus", html);

            await component.Component.ConfirmAsync();
            Assert.Single(service.RestoreCalls);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Restore, outcome.Action);
        }
    }

    private static async Task<RenderedComponent<ProjectLifecycleDialog>> RenderDeleteAsync(
        ComponentTestRenderer renderer,
        List<ProjectLifecycleDialogOutcome> completed,
        bool requiresReplacement = true)
    {
        var replacementOptions = new[]
        {
            new ProjectOption(ReplacementId, "Beta", "D:/repos/Beta", "dev", "D:/worktrees/Beta",
                ArchivedAt: DateTimeOffset.UtcNow.AddDays(-2)),
            new ProjectOption(ArchivedId, "Gamma", "D:/repos/Gamma", "dev", "D:/worktrees/Gamma",
                ArchivedAt: DateTimeOffset.UtcNow.AddDays(-1))
        };

        return await renderer.RenderAsync<ProjectLifecycleDialog>(
            Parameters(ProjectOption(), ProjectLifecycleDialogAction.Delete, replacementOptions, requiresReplacement, completed));
    }

    private static ParameterView Parameters(
        ProjectOption project,
        ProjectLifecycleDialogAction action,
        IReadOnlyList<ProjectOption> replacements,
        bool requiresReplacement,
        List<ProjectLifecycleDialogOutcome> completed) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Open"] = true,
            ["Action"] = action,
            ["Project"] = project,
            ["ReplacementOptions"] = replacements,
            ["RequiresReplacement"] = requiresReplacement,
            ["OnCompleted"] = EventCallback.Factory.Create<ProjectLifecycleDialogOutcome>(
                new object(),
                completed.Add)
        });

    private static (ServiceProvider Provider, ComponentTestRenderer Renderer) CreateRenderer(
        RecordingLifecycleService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProjectLifecycleService>(service);
        var provider = services.BuildServiceProvider();
        return (provider, new ComponentTestRenderer(provider));
    }

    private static ProjectOption ProjectOption() => new(
        ProjectId,
        "Alpha",
        "D:/repos/Alpha",
        "dev",
        "D:/worktrees/Alpha",
        25m,
        null,
        Counts(4, 3, 2, 1, 2, 2, 1, 3, 4));

    private static ProjectArtifactCounts Counts(
        int tasks = 0,
        int runs = 0,
        int runEvents = 0,
        int approvals = 0,
        int agents = 0,
        int worktrees = 0,
        int branches = 0,
        int evidence = 0,
        int intake = 0) =>
        new(tasks, runs, runEvents, approvals, agents, worktrees, branches, evidence, intake);

    private sealed class RecordingLifecycleService : IProjectLifecycleService
    {
        public ProjectArchiveResult ArchiveResult { get; set; } =
            ProjectArchiveResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public ProjectRestoreResult RestoreResult { get; set; } =
            ProjectRestoreResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public ProjectDeleteResult DeleteResult { get; set; } =
            ProjectDeleteResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public List<ArchiveCall> ArchiveCalls { get; } = [];

        public List<RestoreCall> RestoreCalls { get; } = [];

        public List<DeleteCall> DeleteCalls { get; } = [];

        public Task<ProjectArchiveResult> ArchiveAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default)
        {
            ArchiveCalls.Add(new ArchiveCall(projectId, actor));
            return Task.FromResult(ArchiveResult);
        }

        public Task<ProjectRestoreResult> RestoreAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default)
        {
            RestoreCalls.Add(new RestoreCall(projectId, actor));
            return Task.FromResult(RestoreResult);
        }

        public Task<ProjectDeleteResult> DeleteAsync(
            Guid projectId,
            string actor,
            string confirmation,
            Guid? replacementProjectId = null,
            ProjectCleanupOptions? cleanupOptions = null,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add(new DeleteCall(projectId, actor, confirmation, replacementProjectId));
            return Task.FromResult(DeleteResult);
        }
    }

    private sealed record ArchiveCall(Guid ProjectId, string Actor);

    private sealed record RestoreCall(Guid ProjectId, string Actor);

    private sealed record DeleteCall(Guid ProjectId, string Actor, string Confirmation, Guid? ReplacementProjectId);
}
